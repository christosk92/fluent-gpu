using System;
using System.Collections.Generic;
using FluentGpu.Foundation;
using FluentGpu.Scene;

namespace FluentGpu.Animation;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
//  Shared animation types — the channel vocabulary + dynamics POD used across the engine, controls, and DSL.
//  Extracted from the former AnimEngine.cs when the engine was reworked onto the AnimValue slab (the AnimEngine
//  class is now the slab-based partials AnimScheduler.*.cs, renamed to AnimEngine). These types are unchanged.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>Animatable channels. Transform channels compose into LocalTransform (TransformDirty); Opacity + the presented
/// SizeW/SizeH → PaintDirty. LayoutW/LayoutH are the one deliberate exception to "animation never relays out": a
/// SizeMode.Reflow track writes the interpolated size into LayoutInput each tick and the host re-solves the nearest
/// layout boundary, so neighbours reflow smoothly. RevealExtent is the PRESENTED vertical extent of a SizeMode.FlowReveal
/// node (DIP) — a side-table row read by AnimEngine.PropagateFlowReveals, never composed into NodePaint directly.
/// RevealBand0..3 = the presented height of virtual reveal band slot 0..3 on a viewport node — side-table rows written
/// into ScrollState.Bands. PathMorph is a PathEl.Morph's 0..1 progress (a side-table row on PathSpec.MorphT, UI-owned:
/// never handed to the render compositor, because the recorder re-poses and re-tessellates from it). PathSpace is a
/// PathEl.Space transition's 0..1 progress (PathSpec.SpaceT, the same UI-owned side-table shape).</summary>
public enum AnimChannel : byte { TranslateX, TranslateY, ScaleX, ScaleY, Rotation, Opacity, SizeW, SizeH, StrokeTrimStart, StrokeTrimEnd, ClipL, ClipT, ClipR, ClipB, LayoutW, LayoutH, BlurSigma, BrushFade, HoverFade, PressFade, GlyphWipeSplit, RevealExtent, RevealBand0, RevealBand1, RevealBand2, RevealBand3, PathMorph, PathSpace }

public enum IntegrationMode : byte { Eased, Spring }

/// <summary>How a track combines with other tracks on the same channel (CSS animation-composition).</summary>
public enum CompositeOp : byte { Replace, Add, Accumulate }

/// <summary>A spring (stateful ODE) — no duration; integrates toward Target, carrying velocity across retargets.</summary>
public readonly struct SpringParams : IEquatable<SpringParams>
{
    public readonly float Stiffness, Damping, Mass, RestEps;
    public SpringParams(float stiffness, float damping, float mass = 1f, float restEps = 0.001f)
        => (Stiffness, Damping, Mass, RestEps) = (stiffness, damping, mass, restEps);

    // IEquatable so EqualityComparer<SpringParams>.Default (and any MotionTokenDef diff that nests one) takes the no-box
    // GenericEqualityComparer path instead of boxing + reflection ValueType.Equals. Field-wise, matching ValueType.Equals.
    public bool Equals(SpringParams other)
        => Stiffness == other.Stiffness && Damping == other.Damping && Mass == other.Mass && RestEps == other.RestEps;
    public override bool Equals(object? obj) => obj is SpringParams o && Equals(o);
    public override int GetHashCode() => HashCode.Combine(Stiffness, Damping, Mass, RestEps);

    /// <summary>response = approx settle time (s); dampingRatio 1 = critical (no overshoot), &lt;1 = bouncy.</summary>
    public static SpringParams FromResponse(float responseSec, float dampingRatio = 1f, float mass = 1f)
    {
        float w = (2f * MathF.PI) / MathF.Max(responseSec, 1e-3f);   // natural frequency
        return new SpringParams(w * w * mass, 2f * dampingRatio * w * mass, mass);
    }
    public static SpringParams Default => FromResponse(0.35f, 0.75f);
}

/// <summary>One keyframe: a normalized offset (0..1), its value, and the easing of the segment leading INTO it.</summary>
public readonly record struct Keyframe
{
    public float Offset { get; init; }
    public float Value { get; init; }
    public EasingSpec Easing { get; init; }

    public Keyframe(float offset, float value) : this(offset, value, EasingSpec.Default) { }
    public Keyframe(float offset, float value, Easing easing) : this(offset, value, (EasingSpec)easing) { }
    public Keyframe(float offset, float value, EasingSpec easing)
    {
        Offset = offset;
        Value = value;
        Easing = easing;
    }
}

/// <summary>A value source (scroll offset, playback ms, a custom MotionValue) that can drive a timeline instead of wall-time.
/// A source's owner <see cref="Unregister"/>s it when it unmounts or re-seeds: the closure is released and its index reused,
/// so the table stays as small as the live drivers. (The index-based SignalSource that retires this closure model is a follow-up.)</summary>
public sealed class DrivenClockTable
{
    private readonly List<Func<float>?> _sources = new();
    private readonly Stack<int> _free = new();   // unregistered indices, reused before the list grows

    public int Register(Func<float> source)
    {
        if (_free.TryPop(out int i)) { _sources[i] = source; return i; }
        _sources.Add(source);
        return _sources.Count - 1;
    }

    /// <summary>Drop a registered source; a row still reading the index samples 0 until it is re-driven.</summary>
    public void Unregister(int i)
    {
        if ((uint)i >= (uint)_sources.Count || _sources[i] is null) return;
        _sources[i] = null;
        _free.Push(i);
    }

    public float Sample(int i) => (uint)i < (uint)_sources.Count && _sources[i] is { } s ? s() : 0f;
}
