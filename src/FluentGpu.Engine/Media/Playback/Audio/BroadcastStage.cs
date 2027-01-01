using System;
using System.Threading;

namespace FluentGpu.Media;

/// <summary>
/// The FM broadcast processor (spec §7.3, the master bus's optional first node): the program processed the way an FM station's
/// audio processor does it, heard as a receiver plays it back. It sits on the MASTER bus, after the mix and before the terminal
/// limiter and the volume, so a crossfade is ridden as one program, its state carries across gapless joins, and the sound does
/// not change with the volume slider.
/// <para><b>The chain</b> (in place, interleaved f32 in and out, double inside):</para>
/// <list type="number">
/// <item>30 Hz high-pass (2nd-order Butterworth).</item>
/// <item>A gated, rate-limited input AGC: the K-weighted input loudness (ITU-R BS.1770 K-filter, 0.4 s window) is brought to the
/// processor's −14 LUFS reference. Light density moves it at 0.75 dB/s up and 3 dB/s down outside a ±3 dB window (at most +6 dB),
/// heavy at 2 and 6 dB/s outside ±1.5 dB (at most +12 dB); inside the window a quarter of that. It holds while the input is
/// under −44 LUFS, so a fade-out or a pause is not pumped up.</item>
/// <item>Five-band compression: Linkwitz-Riley 4th-order crossovers at 100/400/1600/6400 Hz with all-pass phase compensation
/// (untouched bands sum flat), a channel-linked power detector per band with its own attack and release (slower in the bass), a
/// soft-knee gain computer whose threshold sits at the band's place in a typical master at the reference level (calibrated
/// against this detector), and make-up equal to the gain reduction it aims at. The gate holds the bands' release too.</item>
/// <item>Drive into the peak stages (+4 to +8 dB with density), pre-emphasis (50 µs Europe, 75 µs the Americas and South Korea),
/// then an HF limiter on the part of the emphasized signal above the emphasis corner: highs reach the peak ceiling 14-17 dB
/// sooner than lows, which is the program-dependent treble loss FM is known for.</item>
/// <item>A soft clipper at 2× oversampling (polyphase IIR halfbands, &gt;80 dB image and alias rejection), ceiling −2 dBFS.</item>
/// <item>The receiver's de-emphasis (the exact inverse of the pre-emphasis filter) and the 15 kHz low-pass that protects the
/// 19 kHz stereo pilot (8th-order Chebyshev, 0.5 dB ripple).</item>
/// <item>A loudness trim: the K-weighted loudness of the processed program (1 s window) is matched to the target loudness of
/// <see cref="SetParams"/> at 1 dB/s (3 dB/s more than 3 dB off). It learns only while the AGC holds the input within 3 dB of the
/// reference, so it measures what the processing does to loudness and never levels the song itself. The effect is heard at the level the
/// listener's normalization chose: denser, not louder. The trim only cuts: a target louder than the processed program is reached
/// by up to 6 dB more drive into the clipper (louder is denser, as on air), never by lifting peaks into the terminal limiter.</item>
/// </list>
/// <para><b>Latency 0.</b> Every filter is IIR (the halfbands' group delay is a few samples in the pass band and is not reported),
/// so turning the effect on or off never moves the position clock. On/off is an 80 ms wet/dry crossfade inside the stage; with
/// the effect off and the fade done the stage is a copy, and its wet path restarts from a clean state (the AGC from
/// <see cref="SeedAgcDb"/>) the next time it is turned on, running unheard for 50 ms first so its filters and detectors have
/// settled before the fade-in begins.</para>
/// <para><b>Threading.</b> Only the RT thread touches the stage: the session publishes the parameters as volatile scalars and
/// the RT thread hands them to <see cref="SetParams"/> at each block start. <see cref="SeedAgcDb"/> and <see cref="AgcGainDb"/>
/// are the only cross-thread members (one volatile float each). Alloc-free after construction.</para>
/// </summary>
public sealed class BroadcastStage : IDspStage
{
    // ── fixed design ──────────────────────────────────────────────────────────────────────────────────────────────────
    private const int ControlFrames = 32;                 // the gain computers run every 32 frames (0.67 ms at 48 kHz) and ramp in between
    private const int BandCount = 5;
    private static readonly float[] s_crossoverHz = [100f, 400f, 1600f, 6400f];
    private static readonly float[] s_attackMs = [30f, 20f, 10f, 5f, 3f];
    private static readonly float[] s_releaseMs = [400f, 300f, 200f, 150f, 120f];
    /// <summary>Each band detector's average reading (dB) relative to the program loudness, for a typical master: the voicing the
    /// compressors lean the program toward. Measured with this detector on commercial masters held at <see cref="ReferenceLufs"/>
    /// (its fast attack reads above the band's mean power); the bass sits between a rock and a club master.</summary>
    private static readonly float[] s_bandLevelDb = [-11f, -6.5f, -7f, -7.5f, -17f];
    private const double ReferenceLufs = -14.0;               // the level the AGC holds the input at
    private const double ClipCeiling = 0.7943282347242815;   // −2 dBFS: the LPF's overshoot stays under the terminal limiter's −1.5 dBTP
    private const double ClipKnee = 0.8;                     // the clipper is linear up to 80 % of the ceiling, then bends smoothly into it
    private const double KneeDb = 6.0;
    private const float MixRampMs = 80f;
    private const double PrerollS = 0.05;
    private const double GateLufs = -44.0;
    private const double AgcMinDb = -24.0, AgcMaxDb = 12.0, TrimMinDb = -24.0, BoostMaxDb = 6.0;
    private const double TrimWindowDb = 3.0, TrimFast = 3.0, TrimSlow = 1.0;   // dB, dB/s
    private const double InMeterTauS = 0.4, OutMeterTauS = 1.0, HfReleaseMs = 30.0;
    private const double LowpassHz = 15000.0, LowpassRippleDb = 0.5;
    private const int LowpassOrder = 8;
    private const int HalfbandCoefs = 6;
    private const double HalfbandTransition = 0.07;

    // State slots per channel in _bq (each a double-precision biquad).
    private const int SHp = 0;                              // 30 Hz high-pass
    private const int SKInPre = SHp + 1;                    // the input's K-weighting (pre, RLB)
    private const int SKInRlb = SKInPre + 1;
    private const int SXover = SKInRlb + 1;                 // 4 splits × (LP, LP, HP, HP)
    private const int SAllpass = SXover + 16;               // band 1: AP f2,f3,f4 · band 2: AP f3,f4 · band 3: AP f4
    private const int SPre = SAllpass + 6;
    private const int SHfSplit = SPre + 1;
    private const int SDe = SHfSplit + 1;
    private const int SLowpass = SDe + 1;                   // LowpassOrder / 2 sections
    private const int SKOutPre = SLowpass + LowpassOrder / 2;
    private const int SKOutRlb = SKOutPre + 1;
    private const int SlotsPerChannel = SKOutRlb + 1;

    private readonly int _channels, _rate;
    private readonly BiquadCoeffs _hp;
    private readonly BiquadCoeffs[] _xLp = new BiquadCoeffs[4], _xHp = new BiquadCoeffs[4], _xAp = new BiquadCoeffs[4];
    private readonly BiquadCoeffs[] _pre = new BiquadCoeffs[2], _de = new BiquadCoeffs[2], _hfLp = new BiquadCoeffs[2];   // [BroadcastEmphasis]
    private readonly BiquadCoeffs[] _lp;
    private readonly int _lpCount;
    private readonly double _lpGain;
    private readonly BiquadCoeffs _kPre, _kRlb;
    private readonly double[] _hbA = new double[HalfbandCoefs / 2], _hbB = new double[HalfbandCoefs / 2];
    private readonly double[] _attackCoef = new double[BandCount];
    private readonly double _inMeterCoef, _outMeterCoef, _hfRelease, _controlDt;
    private readonly float _mixStepPerFrame;
    private readonly int _prerollFrames;

    // ── state ─────────────────────────────────────────────────────────────────────────────────────────────────────────
    private readonly Bq[] _bq;                               // [channel * SlotsPerChannel + slot]
    private readonly Ap1[] _hb;                              // [channel * 12 + k]: up A (3), up B (3), down A (3), down B (3)
    private readonly double[] _bandEnv = new double[BandCount];
    private readonly double[] _bandGain = new double[BandCount], _bandStep = new double[BandCount];
    private readonly double[] _releaseCoef = new double[BandCount], _threshold = new double[BandCount];
    private double _inPow, _outPow, _hfEnv;
    private double _agcDb, _agcGain, _agcStep;
    private double _trimDb, _trim, _trimStep, _boostDb, _boost, _boostStep;
    private double _hfGain, _hfStep;
    private float _mix;                                      // 0 = dry, 1 = wet
    private int _countdown, _preroll;
    private bool _gated, _cold = true;

    // ── parameters (RT-owned; SetParams derives the rest) ─────────────────────────────────────────────────────────────
    private bool _enabled;
    private BroadcastEmphasis _emphasis;
    private float _density = -1f, _targetLufs = float.NaN;
    private double _slope, _makeupDb, _driveDb, _hfThreshold;
    private double _agcUp, _agcDown, _agcWindow, _agcCeiling;   // dB/s, dB/s, dB, dB
    private float _seedAgcDb;                                // Volatile: control writes, RT reads on a cold start
    private float _agcPublished;                             // Volatile: RT writes each control tick, control reads
    // The live meters (Volatile: RT writes each control tick / block end, any thread reads through ReadMeters).
    private readonly float[] _meterBandDb = new float[BandCount];
    private float _meterHfDb, _meterMix;
    private long _meterStampMs;                              // Volatile: when the stage last processed a block (TickCount64)
    /// <summary>Readings older than this (no block processed: paused, stopped, playing elsewhere) read as rest.</summary>
    private const long MeterStaleMs = 250;

    /// <summary>Create the processor for <paramref name="channels"/> interleaved channels at <paramref name="sampleRate"/>. All
    /// coefficients and state are allocated here, once.</summary>
    public BroadcastStage(int channels, int sampleRate)
    {
        _channels = Math.Max(1, channels);
        _rate = Math.Max(8000, sampleRate);
        double fs = _rate;

        _hp = Rbj(fs, 30.0, Math.Sqrt(0.5), Kind.HighPass);
        for (int i = 0; i < 4; i++)
        {
            _xLp[i] = Rbj(fs, s_crossoverHz[i], Math.Sqrt(0.5), Kind.LowPass);
            _xHp[i] = Rbj(fs, s_crossoverHz[i], Math.Sqrt(0.5), Kind.HighPass);
            _xAp[i] = Rbj(fs, s_crossoverHz[i], Math.Sqrt(0.5), Kind.AllPass);
        }
        double poleHz = Math.Min(30000.0, 0.45 * fs);   // the emphasis shelf stops rising here (a real one is cut at 15 kHz anyway)
        for (int e = 0; e < 2; e++)
        {
            double cornerHz = 1.0 / (2.0 * Math.PI * (e == (int)BroadcastEmphasis.Us75 ? 75e-6 : 50e-6));   // 2122 Hz / 3183 Hz
            _pre[e] = Shelf(fs, cornerHz, poleHz, invert: false);
            _de[e] = Shelf(fs, cornerHz, poleHz, invert: true);
            _hfLp[e] = OnePoleLowPass(fs, cornerHz);
        }
        if (LowpassHz < 0.45 * fs)
        {
            _lp = Chebyshev1LowPass(fs, LowpassHz, LowpassOrder, LowpassRippleDb, out _lpGain);
            _lpCount = _lp.Length;
        }
        else { _lp = []; _lpGain = 1.0; }
        (_kPre, _kRlb) = KWeighting(fs);

        Span<double> hb = stackalloc double[HalfbandCoefs];
        HalfbandCoefficients(hb, HalfbandTransition);
        for (int i = 0; i < HalfbandCoefs / 2; i++) { _hbA[i] = hb[2 * i]; _hbB[i] = hb[2 * i + 1]; }

        for (int b = 0; b < BandCount; b++) _attackCoef[b] = OnePole(s_attackMs[b] * 1e-3, fs);
        _inMeterCoef = OnePole(InMeterTauS, fs);
        _outMeterCoef = OnePole(OutMeterTauS, fs);
        _hfRelease = Math.Exp(-1.0 / (HfReleaseMs * 1e-3 * fs));
        _controlDt = ControlFrames / fs;
        _mixStepPerFrame = (float)(1000.0 / (MixRampMs * fs));
        _prerollFrames = (int)(PrerollS * fs);

        _bq = new Bq[_channels * SlotsPerChannel];
        _hb = new Ap1[_channels * 12];
        SetParams(false, 0.5f, -14f, BroadcastEmphasis.Eu50);
    }

    /// <inheritdoc/>
    public int LatencySamples => 0;
    /// <inheritdoc/>
    public bool Bypassed { get; set; }

    /// <summary>The AGC's current gain in dB (control-thread readable): carried into the next session's stage so a skip does not
    /// restart the AGC from 0 dB.</summary>
    public float AgcGainDb => Volatile.Read(ref _agcPublished);

    /// <summary>ANY THREAD, alloc-free: what the processor is doing right now: the leveling gain, each band's compression, the treble
    /// limiter and how much of the program is processed. The fields are read one by one (a reading may mix two control ticks). At
    /// rest (<c>default</c>) once no block has been processed for 250 ms.</summary>
    public BroadcastMeters ReadMeters() => Environment.TickCount64 - Volatile.Read(ref _meterStampMs) > MeterStaleMs ? default : new(
        Volatile.Read(ref _agcPublished),
        Volatile.Read(ref _meterBandDb[0]), Volatile.Read(ref _meterBandDb[1]), Volatile.Read(ref _meterBandDb[2]),
        Volatile.Read(ref _meterBandDb[3]), Volatile.Read(ref _meterBandDb[4]),
        Volatile.Read(ref _meterHfDb), Volatile.Read(ref _meterMix));

    /// <summary>CONTROL: the AGC gain the wet path starts from the next time it fades in from off (a new session carries the last one).</summary>
    public void SeedAgcDb(float db) => Volatile.Write(ref _seedAgcDb, (float)Math.Clamp(db, AgcMinDb, AgcMaxDb));

    /// <summary>RT (block start), alloc-free: the processor's parameters. <paramref name="density"/> 0..1 runs from light (2:1, about
    /// 2 dB of band gain reduction, +4 dB of drive into the clipper) to heavy (4:1, about 7 dB, +8 dB of drive); <paramref name="targetLufs"/>
    /// is the loudness the processed program is trimmed to. Only a changed value recomputes anything.</summary>
    public void SetParams(bool enabled, float density, float targetLufs, BroadcastEmphasis emphasis)
    {
        _enabled = enabled;
        _emphasis = emphasis == BroadcastEmphasis.Us75 ? BroadcastEmphasis.Us75 : BroadcastEmphasis.Eu50;
        density = float.IsFinite(density) ? Math.Clamp(density, 0f, 1f) : 0.5f;
        targetLufs = float.IsFinite(targetLufs) ? Math.Clamp(targetLufs, -40f, -5f) : -14f;
        if (density == _density && targetLufs == _targetLufs) return;
        _density = density;
        _targetLufs = targetLufs;

        double d = density;
        double ratio = Lerp(2.0, 4.0, d);
        _slope = 1.0 - 1.0 / ratio;
        double aimGr = Lerp(2.0, 7.0, d);                    // the gain reduction a typical master sees in each band
        _makeupDb = aimGr;
        _driveDb = Lerp(4.0, 8.0, d);
        _agcUp = Lerp(0.75, 2.0, d);
        _agcDown = Lerp(3.0, 6.0, d);
        _agcWindow = Lerp(3.0, 1.5, d);
        _agcCeiling = Lerp(6.0, AgcMaxDb, d);
        for (int b = 0; b < BandCount; b++)
        {
            _threshold[b] = ReferenceLufs + s_bandLevelDb[b] - aimGr / _slope;
            _releaseCoef[b] = OnePole(s_releaseMs[b] * Lerp(1.0, 0.6, d) * 1e-3, _rate);
        }
        _hfThreshold = ClipCeiling * Lerp(0.35, 0.6, d);   // how much emphasized treble may reach the clipper
    }

    /// <summary>Drop the filter state (a device reset): the AGC, the trim and the boost are kept.</summary>
    public void ResetFilters()
    {
        Array.Clear(_bq);
        Array.Clear(_hb);
    }

    /// <inheritdoc/>
    public int Process(ReadOnlySpan<float> src, Span<float> dst, int frames, in BlockCtx ctx)
    {
        int ch = ctx.Channels;
        int n = frames * ch;
        if (Bypassed || (!_enabled && _mix <= 0f) || ch != _channels)
        {
            _mix = 0f;
            _cold = true;
            Volatile.Write(ref _meterMix, 0f);
            Volatile.Write(ref _meterStampMs, Environment.TickCount64);
            if (!src.Overlaps(dst, out int offset) || offset != 0) src[..n].CopyTo(dst);
            return frames;
        }
        if (_cold) StartWet();

        int e = (int)_emphasis;
        ref readonly BiquadCoeffs pre = ref _pre[e];
        ref readonly BiquadCoeffs de = ref _de[e];
        ref readonly BiquadCoeffs hfLp = ref _hfLp[e];
        float mixStep = _enabled ? _mixStepPerFrame : -_mixStepPerFrame;

        for (int f = 0; f < frames; f++)
        {
            if (_countdown == 0) ControlTick();
            _countdown--;
            _agcGain += _agcStep;
            _hfGain += _hfStep;
            _trim += _trimStep;
            _boost += _boostStep;
            for (int k = 0; k < BandCount; k++) _bandGain[k] += _bandStep[k];
            if (_preroll > 0) _preroll--;
            float mix = _mix = _preroll > 0 ? 0f : Math.Clamp(_mix + mixStep, 0f, 1f);

            int frame = f * ch;
            double inK = 0, outK = 0, hfAbs = 0, drive = _boost;
            double p1 = 0, p2 = 0, p3 = 0, p4 = 0, p5 = 0;
            for (int c = 0; c < ch; c++)
            {
                int s0 = c * SlotsPerChannel;
                float dry = src[frame + c];
                double x = _bq[s0 + SHp].Run(dry, in _hp);
                double kin = _bq[s0 + SKInRlb].Run(_bq[s0 + SKInPre].Run(x, in _kPre), in _kRlb);
                inK += kin * kin;
                x *= _agcGain;

                // Five bands: split, then delay each lower band through the all-passes of the splits above it (a flat sum).
                double b1 = _bq[s0 + SXover + 1].Run(_bq[s0 + SXover].Run(x, in _xLp[0]), in _xLp[0]);
                double r = _bq[s0 + SXover + 3].Run(_bq[s0 + SXover + 2].Run(x, in _xHp[0]), in _xHp[0]);
                double b2 = _bq[s0 + SXover + 5].Run(_bq[s0 + SXover + 4].Run(r, in _xLp[1]), in _xLp[1]);
                r = _bq[s0 + SXover + 7].Run(_bq[s0 + SXover + 6].Run(r, in _xHp[1]), in _xHp[1]);
                double b3 = _bq[s0 + SXover + 9].Run(_bq[s0 + SXover + 8].Run(r, in _xLp[2]), in _xLp[2]);
                r = _bq[s0 + SXover + 11].Run(_bq[s0 + SXover + 10].Run(r, in _xHp[2]), in _xHp[2]);
                double b4 = _bq[s0 + SXover + 13].Run(_bq[s0 + SXover + 12].Run(r, in _xLp[3]), in _xLp[3]);
                double b5 = _bq[s0 + SXover + 15].Run(_bq[s0 + SXover + 14].Run(r, in _xHp[3]), in _xHp[3]);
                b1 = _bq[s0 + SAllpass + 2].Run(_bq[s0 + SAllpass + 1].Run(_bq[s0 + SAllpass].Run(b1, in _xAp[1]), in _xAp[2]), in _xAp[3]);
                b2 = _bq[s0 + SAllpass + 4].Run(_bq[s0 + SAllpass + 3].Run(b2, in _xAp[2]), in _xAp[3]);
                b3 = _bq[s0 + SAllpass + 5].Run(b3, in _xAp[3]);
                p1 = Math.Max(p1, b1 * b1); p2 = Math.Max(p2, b2 * b2); p3 = Math.Max(p3, b3 * b3);
                p4 = Math.Max(p4, b4 * b4); p5 = Math.Max(p5, b5 * b5);
                double y = (b1 * _bandGain[0] + b2 * _bandGain[1] + b3 * _bandGain[2] + b4 * _bandGain[3] + b5 * _bandGain[4]) * drive;

                // Emphasis, and the HF limiter on what the emphasis put above its corner.
                double xe = _bq[s0 + SPre].Run(y, in pre);
                double lo = _bq[s0 + SHfSplit].Run(xe, in hfLp);
                double hi = xe - lo;
                hfAbs = Math.Max(hfAbs, Math.Abs(hi));
                double xl = lo + hi * _hfGain;

                // 2× oversampled soft clip: the two polyphase paths give the two high-rate samples; the decimator folds them back.
                int h0 = c * 12;
                double u0 = SoftClip(_hb[h0 + 2].Run(_hb[h0 + 1].Run(_hb[h0].Run(xl, _hbA[0]), _hbA[1]), _hbA[2]));
                double u1 = SoftClip(_hb[h0 + 5].Run(_hb[h0 + 4].Run(_hb[h0 + 3].Run(xl, _hbB[0]), _hbB[1]), _hbB[2]));
                double d = 0.5 * (_hb[h0 + 8].Run(_hb[h0 + 7].Run(_hb[h0 + 6].Run(u1, _hbA[0]), _hbA[1]), _hbA[2])
                                + _hb[h0 + 11].Run(_hb[h0 + 10].Run(_hb[h0 + 9].Run(u0, _hbB[0]), _hbB[1]), _hbB[2]));

                // The receiver: de-emphasis, then the 15 kHz pilot-protection low-pass.
                double z = _bq[s0 + SDe].Run(d, in de);
                for (int k = 0; k < _lpCount; k++) z = _bq[s0 + SLowpass + k].Run(z, in _lp[k]);
                z *= _lpGain;
                double kout = _bq[s0 + SKOutRlb].Run(_bq[s0 + SKOutPre].Run(z, in _kPre), in _kRlb);
                outK += kout * kout;

                double wet = z * _trim;
                dst[frame + c] = mix >= 1f ? (float)wet : (float)(dry + (wet - dry) * mix);
            }

            // Detectors (linked across channels): band power with each band's ballistics, the HF peak, the two loudness meters.
            Follow(ref _bandEnv[0], p1, 0); Follow(ref _bandEnv[1], p2, 1); Follow(ref _bandEnv[2], p3, 2);
            Follow(ref _bandEnv[3], p4, 3); Follow(ref _bandEnv[4], p5, 4);
            _hfEnv = Math.Max(hfAbs, _hfEnv * _hfRelease);
            if (_hfEnv < 1e-20) _hfEnv = 0;
            _inPow += (inK - _inPow) * _inMeterCoef;
            _outPow += (outK - _outPow) * _outMeterCoef;
            if (_inPow < 1e-25) _inPow = 0;
            if (_outPow < 1e-25) _outPow = 0;
        }

        if (!_enabled && _mix <= 0f) _cold = true;   // fully faded out (or turned off during the pre-roll): the next enable restarts clean
        Volatile.Write(ref _meterMix, _mix);
        Volatile.Write(ref _meterStampMs, Environment.TickCount64);
        return frames;
    }

    private void Follow(ref double env, double p, int band)
    {
        double coef = p > env ? _attackCoef[band] : (_gated ? 0.0 : _releaseCoef[band]);
        env += (p - env) * coef;
        if (env < 1e-25) env = 0;
    }

    // One control period: the AGC and trim steps, each band's gain and the HF limiter gain, each ramped over the next 32 frames.
    private void ControlTick()
    {
        _countdown = ControlFrames;
        const double inv = 1.0 / ControlFrames;

        double inLufs = -0.691 + 10.0 * Math.Log10(_inPow + 1e-30);
        _gated = inLufs < GateLufs;
        if (!_gated)
        {
            double err = ReferenceLufs - (inLufs + _agcDb);
            double rate = (err > 0 ? _agcUp : _agcDown) * (Math.Abs(err) < _agcWindow ? 0.25 : 1.0);
            double step = rate * _controlDt;
            _agcDb = Math.Clamp(_agcDb + Math.Clamp(err, -step, step), AgcMinDb, _agcCeiling);

            // The output trim the program needs now (the meter reads before the trim, after the boost), learned only at the operating
            // level. A shortfall is made up by boost (drive into the clipper) while the trim rests at 0; the boost is spent before the
            // trim cuts again.
            double outLufs = -0.691 + 10.0 * Math.Log10(_outPow + 1e-30);
            double want = _targetLufs - outLufs;
            if (Math.Abs(err) > TrimWindowDb) { }
            else if (want > 0 || _boostDb > 0)
            {
                double boostErr = Math.Clamp(_boostDb + want, 0.0, BoostMaxDb) - _boostDb;
                _boostDb += Math.Clamp(boostErr, -TrimSlow * _controlDt, TrimSlow * _controlDt);
                _trimDb = Math.Min(0.0, _trimDb + TrimFast * _controlDt);
            }
            else
            {
                double trimErr = Math.Max(want, TrimMinDb) - _trimDb;
                double trimStep = (Math.Abs(trimErr) > TrimWindowDb ? TrimFast : TrimSlow) * _controlDt;
                _trimDb += Math.Clamp(trimErr, -trimStep, trimStep);
            }
        }
        _agcStep = (DbToLinear(_agcDb) - _agcGain) * inv;
        _trimStep = (DbToLinear(_trimDb) - _trim) * inv;
        _boostStep = (DbToLinear(_driveDb + _boostDb) - _boost) * inv;
        Volatile.Write(ref _agcPublished, (float)_agcDb);

        for (int b = 0; b < BandCount; b++)
        {
            double over = 10.0 * Math.Log10(_bandEnv[b] + 1e-30) - _threshold[b];
            double gr;
            if (2.0 * over <= -KneeDb) gr = 0;
            else if (2.0 * over >= KneeDb) gr = -_slope * over;
            else { double t = over + KneeDb * 0.5; gr = -_slope * t * t / (2.0 * KneeDb); }
            _bandStep[b] = (DbToLinear(_makeupDb + gr) - _bandGain[b]) * inv;
            Volatile.Write(ref _meterBandDb[b], (float)gr);
        }

        double hfTarget = _hfEnv > _hfThreshold ? _hfThreshold / _hfEnv : 1.0;
        _hfStep = (hfTarget - _hfGain) * inv;
        Volatile.Write(ref _meterHfDb, (float)(20.0 * Math.Log10(hfTarget)));
    }

    // The wet path from a clean state: filters silent, detectors at rest, the meters assumed on target (no lurch), the gains at
    // their resting values so the first period does not ramp in from zero.
    private void StartWet()
    {
        _cold = false;
        ResetFilters();
        Array.Clear(_bandEnv);
        _agcDb = Math.Clamp(Volatile.Read(ref _seedAgcDb), AgcMinDb, AgcMaxDb);
        _agcGain = DbToLinear(_agcDb);
        _agcStep = 0;
        // The trim's first guess: the processed program sits near the reference plus the drive.
        _trimDb = Math.Clamp(Math.Min(0.0, _targetLufs - (ReferenceLufs + _driveDb)), TrimMinDb, 0.0);
        _trim = DbToLinear(_trimDb);
        _trimStep = 0;
        _boostDb = Math.Clamp(_targetLufs - (ReferenceLufs + _driveDb), 0.0, BoostMaxDb);
        _boost = DbToLinear(_driveDb + _boostDb);
        _boostStep = 0;
        _inPow = Math.Pow(10.0, (ReferenceLufs - _agcDb + 0.691) / 10.0);
        _outPow = Math.Pow(10.0, (_targetLufs - _trimDb + 0.691) / 10.0);
        _gated = false;
        _hfEnv = 0;
        _hfGain = 1.0; _hfStep = 0;
        double makeup = DbToLinear(_makeupDb);
        for (int b = 0; b < BandCount; b++) { _bandGain[b] = makeup; _bandStep[b] = 0; }
        _countdown = 0;
        _preroll = _prerollFrames;
    }

    private static double SoftClip(double x)
    {
        double a = Math.Abs(x);
        const double knee = ClipCeiling * ClipKnee, span = ClipCeiling - knee;
        if (a <= knee) return x;
        double y = knee + span * Math.Tanh((a - knee) / span);   // C1 at the knee, never past the ceiling
        return x < 0 ? -y : y;
    }

    // ── design (construction only) ────────────────────────────────────────────────────────────────────────────────────

    private enum Kind : byte { LowPass, HighPass, AllPass }

    private static BiquadCoeffs Rbj(double fs, double f0, double q, Kind kind)
    {
        double w = 2.0 * Math.PI * f0 / fs, cw = Math.Cos(w), alpha = Math.Sin(w) / (2.0 * q);
        double b0, b1, b2;
        switch (kind)
        {
            case Kind.LowPass: b0 = (1 - cw) / 2; b1 = 1 - cw; b2 = (1 - cw) / 2; break;
            case Kind.HighPass: b0 = (1 + cw) / 2; b1 = -(1 + cw); b2 = (1 + cw) / 2; break;
            default: b0 = 1 - alpha; b1 = -2 * cw; b2 = 1 + alpha; break;
        }
        double a0 = 1 + alpha;
        return new BiquadCoeffs(b0 / a0, b1 / a0, b2 / a0, -2 * cw / a0, (1 - alpha) / a0);
    }

    // (1 + s/wz) / (1 + s/wp) by the bilinear transform, both corners prewarped; invert = its exact reciprocal.
    private static BiquadCoeffs Shelf(double fs, double zeroHz, double poleHz, bool invert)
    {
        double c = 2.0 * fs;
        double wz = c * Math.Tan(Math.PI * zeroHz / fs), wp = c * Math.Tan(Math.PI * poleHz / fs);
        double n0 = 1 + c / wz, n1 = 1 - c / wz, d0 = 1 + c / wp, d1 = 1 - c / wp;
        if (invert) (n0, n1, d0, d1) = (d0, d1, n0, n1);
        return new BiquadCoeffs(n0 / d0, n1 / d0, 0, d1 / d0, 0);
    }

    private static BiquadCoeffs OnePoleLowPass(double fs, double cornerHz)
    {
        double c = 2.0 * fs, w = c * Math.Tan(Math.PI * cornerHz / fs);
        double d0 = 1 + c / w, d1 = 1 - c / w;
        return new BiquadCoeffs(1 / d0, 1 / d0, 0, d1 / d0, 0);
    }

    // Chebyshev type I: the analog prototype's pole pairs, scaled to the prewarped cutoff, each bilinear-transformed to a
    // unity-DC section; the overall gain 1/sqrt(1+eps^2) makes the ripple run between −ripple and 0 dB (it never boosts).
    private static BiquadCoeffs[] Chebyshev1LowPass(double fs, double cutoffHz, int order, double rippleDb, out double gain)
    {
        double eps = Math.Sqrt(Math.Pow(10.0, rippleDb / 10.0) - 1.0);
        double a = Math.Asinh(1.0 / eps) / order;
        double c = 2.0 * fs, w = c * Math.Tan(Math.PI * cutoffHz / fs);
        var sections = new BiquadCoeffs[order / 2];
        for (int k = 1; k <= order / 2; k++)
        {
            double theta = (2 * k - 1) * Math.PI / (2.0 * order);
            double re = -Math.Sinh(a) * Math.Sin(theta), im = Math.Cosh(a) * Math.Cos(theta);
            double a1 = -2.0 * re * w, a0 = (re * re + im * im) * w * w;
            double d0 = c * c + a1 * c + a0, d1 = 2 * a0 - 2 * c * c, d2 = c * c - a1 * c + a0;
            sections[k - 1] = new BiquadCoeffs(a0 / d0, 2 * a0 / d0, a0 / d0, d1 / d0, d2 / d0);
        }
        gain = 1.0 / Math.Sqrt(1.0 + eps * eps);
        return sections;
    }

    // ITU-R BS.1770 K-weighting at any rate: the high-shelf "pre" filter and the RLB high-pass (the libebur128 derivation;
    // at 48 kHz it reproduces the standard's coefficients).
    private static (BiquadCoeffs Pre, BiquadCoeffs Rlb) KWeighting(double fs)
    {
        double f0 = 1681.974450955533, g = 3.999843853973347, q = 0.7071752369554196;
        double k = Math.Tan(Math.PI * f0 / fs), vh = Math.Pow(10.0, g / 20.0), vb = Math.Pow(vh, 0.4996667741545416);
        double a0 = 1 + k / q + k * k;
        var pre = new BiquadCoeffs((vh + vb * k / q + k * k) / a0, 2 * (k * k - vh) / a0, (vh - vb * k / q + k * k) / a0,
            2 * (k * k - 1) / a0, (1 - k / q + k * k) / a0);
        f0 = 38.13547087602444; q = 0.5003270373238773;
        k = Math.Tan(Math.PI * f0 / fs);
        double d = 1 + k / q + k * k;
        var rlb = new BiquadCoeffs(1, -2, 1, 2 * (k * k - 1) / d, (1 - k / q + k * k) / d);
        return (pre, rlb);
    }

    // The coefficients of a polyphase IIR halfband (two paths of first-order all-passes in z^-1 at the low rate), designed for
    // `transition` (fraction of the high rate) by the elliptic method of Laurent de Soras' HIIR. Six coefficients at 0.07 reject
    // images and aliases by more than 80 dB.
    private static void HalfbandCoefficients(Span<double> coefs, double transition)
    {
        double k = Math.Tan((1 - transition * 2) * Math.PI / 4);
        k *= k;
        double kksqrt = Math.Pow(1 - k * k, 0.25);
        double e = 0.5 * (1 - kksqrt) / (1 + kksqrt);
        double e2 = e * e, e4 = e2 * e2;
        double q = e * (1 + e4 * (2 + e4 * (15 + 150 * e4)));
        int order = coefs.Length * 2 + 1;
        for (int index = 0; index < coefs.Length; index++)
        {
            int c = index + 1;
            double num = 0, den = 0, term;
            int i = 0, sign = 1;
            do
            {
                term = Math.Pow(q, i * (i + 1)) * Math.Sin((i * 2 + 1) * c * Math.PI / order) * sign;
                num += term; sign = -sign; i++;
            } while (Math.Abs(term) > 1e-100);
            num *= Math.Pow(q, 0.25);
            i = 1; sign = -1;
            do
            {
                term = Math.Pow(q, i * i) * Math.Cos(i * 2 * c * Math.PI / order) * sign;
                den += term; sign = -sign; i++;
            } while (Math.Abs(term) > 1e-100);
            den += 0.5;
            double ww = num / den, wwsq = ww * ww;
            double x = Math.Sqrt((1 - wwsq * k) * (1 - wwsq / k)) / (1 + wwsq);
            coefs[index] = (1 - x) / (1 + x);
        }
    }

    private static double OnePole(double tauSeconds, double fs) => 1.0 - Math.Exp(-1.0 / Math.Max(1.0, tauSeconds * fs));
    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    private static double DbToLinear(double db) => Math.Pow(10.0, db / 20.0);

    /// <summary>A double-in, double-out Direct Form I biquad state (the stage never rounds to float between its filters).</summary>
    private struct Bq
    {
        private double _x1, _x2, _y1, _y2;
        public double Run(double x, in BiquadCoeffs c)
        {
            double y = c.B0 * x + c.B1 * _x1 + c.B2 * _x2 - c.A1 * _y1 - c.A2 * _y2;
            if (Math.Abs(y) < 1e-25) y = 0.0;   // .NET sets no FTZ/DAZ: never store a subnormal (E-2)
            _x2 = _x1; _x1 = x;
            _y2 = _y1; _y1 = y;
            return y;
        }
    }

    /// <summary>A first-order all-pass <c>(c + z^-1) / (1 + c·z^-1)</c>: one cell of a polyphase halfband path.</summary>
    private struct Ap1
    {
        private double _x1, _y1;
        public double Run(double x, double c)
        {
            double y = c * x + _x1 - c * _y1;
            if (Math.Abs(y) < 1e-25) y = 0.0;
            _x1 = x; _y1 = y;
            return y;
        }
    }
}
