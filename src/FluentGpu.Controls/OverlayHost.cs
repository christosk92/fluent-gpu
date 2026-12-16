using System.Diagnostics;
using FluentGpu.Animation;
using FluentGpu.Dsl;
using FluentGpu.Foundation;
using FluentGpu.Hooks;
using FluentGpu.Pal;
using FluentGpu.Scene;
using FluentGpu.Signals;

namespace FluentGpu.Controls;

/// <summary>A live overlay; call <see cref="Close"/> to dismiss it.</summary>
public sealed class OverlayHandle
{
    internal Action<OverlayCloseCause>? CloseAction;
    public Action? ClosedAction;
    internal Action<OverlayCloseCause>? ClosedWithCauseAction;
    internal Func<bool>? FocusOutsideAction;
    /// <summary>True while keyboard focus sits on a LIVE node outside this overlay and outside every overlay nested
    /// under it (a menu opened from one of its rows): focus has left for another control. False while focus is inside,
    /// or cleared (null/dead — a blur, not a move). A field that keeps focus while its non-trapping popup is open
    /// (AutoSuggestBox, editable ComboBox) closes the popup on this departure — WinUI closes the suggestion list /
    /// dropdown in LostFocus. A press on a popup row focuses the row first, so it never reads as a departure.</summary>
    internal bool IsFocusOutside => FocusOutsideAction?.Invoke() ?? false;
    /// <summary>Close veto. Invoked with the close cause before dismissal; return <c>true</c> to allow the close,
    /// <c>false</c> to veto it (e.g. an Escape that a zoomed viewer consumes internally). See ContentDialog.VetoClosing.</summary>
    public Func<OverlayCloseCause, bool>? ClosingAction;
    public bool IsOpen { get; internal set; }
    public void Close() => Close(OverlayCloseCause.Programmatic);
    internal void Close(OverlayCloseCause cause) { if (IsOpen) CloseAction?.Invoke(cause); }
}

/// <summary>
/// Opens anchored, light-dismissable flyouts (menus, ComboBox/DropDownButton/SplitButton dropdowns, ColorPicker). A
/// control captures its own node via <see cref="BoxEl.OnRealized"/> and passes a thunk for it as the anchor; the host
/// positions the popup relative to the anchor's on-screen rect (flip/nudge into the viewport) and animates it open/closed
/// with the WinUI MenuPopupThemeTransition. Resolve via <c>UseContext(Overlay.Service)</c> inside an <see cref="OverlayHost"/>.
/// </summary>
/// <summary>How a popup dismisses. <see cref="LightDismiss"/> = click-outside + Escape + window deactivation (the
/// default); <see cref="Modal"/> = no light dismiss (ContentDialog — survives window deactivation); <see cref="None"/>
/// = caller-controlled only (ToolTip).</summary>
public enum DismissBehavior : byte { LightDismiss, Modal, None }

/// <summary>Where an overlay close request came from; controls map this to their public close reason.</summary>
public enum OverlayCloseCause : byte { Programmatic, LightDismiss, Escape }

/// <summary>Which presenter chrome + open/close MOTION the overlay host supplies around popup content. Each kind maps
/// 1:1 to the WinUI transition family that owns that surface:
/// <list type="bullet">
/// <item><see cref="Flyout"/> — menus (MenuFlyout/DropDownButton/SplitButton/MenuBar/context): MenuPopupThemeTransition
/// (clip-reveal + content translate 250ms cubic-bezier(0,0,0,1); close = 83ms linear fade) — the default.</item>
/// <item><see cref="Popup"/> — the WinUI <c>Flyout</c>/FlyoutPresenter/controlled Popup (FlyoutBase attaches
/// PopupThemeTransition, FlyoutBase_Partial.cpp:1968–1975): TAS_SHOWPOPUP = an axis-aware ±50 slide (Y for Top/Bottom,
/// X for Left/Right, none for Full — SetTransitionParameters cpp:2028-2051) over 367ms cubic-bezier(.1,.9,.2,1);
/// opacity holds at 0 for 83ms then fades to 1 over 83ms linear. Close = TAS_HIDEPOPUP 83ms linear (no slide).</item>
/// <item><see cref="Dropdown"/> — the ComboBox dropdown: SplitOpen/SplitCloseThemeAnimation (generic.xaml:9047/9056) —
/// clip reveal 250ms with NO content translate and NO open fade; close = 167ms clip collapse + late 83ms fade. With
/// <see cref="PopupOptions.SeamOffsetY"/> set, the band is centred on the SEAM (selected row) and grows/shrinks both
/// ways (WinUI OffsetFromCenter); otherwise it reveals from the anchor edge.</item>
/// <item><see cref="Raw"/> — ToolTip/Slider value tip: FadeIn/FadeOutThemeAnimation (TAS_FADEIN/TAS_FADEOUT, 167ms linear).</item>
/// <item><see cref="Modal"/> — ContentDialog scale/fade; <see cref="TeachingTip"/> — muxc expand/contract scale.</item>
/// <item><see cref="Static"/> — a bare WinUI <c>Popup</c> with no transitions (the AutoSuggestBox SuggestionsPopup,
/// generic.xaml AutoSuggestBox template — no TransitionCollection and AutoSuggestBox_Partial.cpp adds none): instant.</item>
/// </list></summary>
public enum PopupChrome : byte { Flyout, Raw, Modal, TeachingTip, Popup, Dropdown, Static, CommandBar }

/// <summary>The visible card of a frosted popup chrome (the host's <c>FlyoutSurface</c>): fill, frosted layer, ring, corner
/// radius, elevation and presenter padding. The menu chrome (<see cref="PopupChrome.Flyout"/>) takes it from
/// <see cref="MenuFlyout.Style.Plate"/> and the ComboBox dropdown (<see cref="PopupChrome.Dropdown"/>) from
/// <see cref="ComboBox.Style.DropdownPlate"/>, both read through the control style table at render; every other frosted chrome
/// keeps <see cref="Fluent"/>. The defaults are the WinUI MenuFlyoutPresenter / popup card exactly, so a theme that leaves the
/// keys out renders what the host rendered before the plate became a record.</summary>
public sealed record PopupPlate
{
    /// <summary>The resting fill. With an <see cref="Acrylic"/> layer this is its fallback (painted where the layer cannot run:
    /// a secondary swapchain, transparency effects off); with no layer it is the plate's whole, solid body.</summary>
    public ColorF Fill { get; init; } = Tok.AcrylicFlyout.Fallback;
    /// <summary>The frosted layer (WinUI AcrylicInAppFillColorDefault); null = a solid <see cref="Fill"/> plate with no backdrop pass.</summary>
    public AcrylicSpec? Acrylic { get; init; } = Tok.AcrylicFlyout;
    /// <summary>The ring (SurfaceStrokeColorFlyout).</summary>
    public ColorF Border { get; init; } = Tok.StrokeFlyoutDefault;
    /// <summary>The ring's width (1; 0 = no ring).</summary>
    public float BorderWidth { get; init; } = 1f;
    /// <summary>The corner radius (OverlayCornerRadius); the corners that abut a dropdown's anchor are squared from it.</summary>
    public float Radius { get; init; } = Radii.Overlay;
    /// <summary>The elevation (the flyout band); null = no shadow.</summary>
    public ShadowSpec? Shadow { get; init; } = Elevation.Flyout;
    /// <summary>The presenter padding inside the card (MenuFlyoutPresenterThemePadding 0,2,0,2).</summary>
    public Edges4 Padding { get; init; } = new(0, 2, 0, 2);

    /// <summary>The built-in card: the WinUI flyout plate. Reads the live <c>Tok</c> on every call.</summary>
    public static PopupPlate Fluent() => new();

    /// <summary>The built-in card of a generic <see cref="PopupChrome.Popup"/> flyout: <see cref="Fluent"/> with no presenter padding (its content
    /// brings the 16,15,16,17 card). A theme replaces it through <see cref="ControlStyles.PopupPlateStyle"/>.</summary>
    public static PopupPlate FluentPopup() => new() { Padding = default };
}

/// <summary>Optional popup behavior. <see cref="FocusTrap"/> keeps Tab/Shift-Tab inside the overlay subtree (modal-style).</summary>
public readonly record struct PopupOptions(
    bool FocusTrap = false,
    DismissBehavior DismissBehavior = DismissBehavior.LightDismiss,
    PopupChrome Chrome = PopupChrome.Flyout)
{
    private readonly bool _unconstrained;
    private readonly bool _noPinAnchor;

    /// <summary>The anchor-liveness contract (WS3 P6): while this overlay is open its anchor's auto-hide SCOPE is
    /// PINNED — auto-hide logic (a chrome idle-hide, a ToolTipClock-style dismissal) consults
    /// <see cref="IOverlayService.IsAnchorPinned"/> and keeps the scope visible while a descendant of it anchors an
    /// open pinning overlay (a picker flyout opened from a transport button keeps the media chrome up). Default TRUE
    /// for anchored flyouts; stored inverted so <c>default(PopupOptions)</c> stays pinned. Rect-anchored
    /// (pointer-placement) opens carry no anchor node, so pinning is naturally inert for them.</summary>
    public bool PinsAnchor
    {
        get => !_noPinAnchor;
        init => _noPinAnchor = !value;
    }

    /// <summary>Keep the invoker focused when the popup opens while still installing a focus scope. Pointer-opened
    /// context menus use this; the first Tab then enters the scoped menu, whereas keyboard-opened menus focus their
    /// first item immediately. Default false preserves modal/dropdown auto-focus behavior.</summary>
    public bool PreserveFocusOnOpen { get; init; }

    /// <summary>
    /// WinUI <c>Popup.ShouldConstrainToRootBounds</c> (Popup_Partial.cpp:951-970: read-only false for WINDOWED popups;
    /// FlyoutBase_Partial.cpp:3181-3205 <c>SetIsWindowedPopup</c>). Default TRUE = the popup is clamped inside the
    /// window (today's behavior). Set FALSE where WinUI windows its popups (menus, ComboBox tall dropdowns,
    /// CommandBarFlyout): the host then asks the platform for a top-level popup window, places against the MONITOR
    /// work area, and renders the subtree into the popup window's own swapchain. Falls back to constrained placement
    /// when the platform/host cannot create popup windows (WinUI's <c>DoesPlatformSupportWindowedPopup</c> gate).
    /// Stored inverted so <c>default(PopupOptions)</c> stays constrained.
    /// </summary>
    public bool ConstrainToRootBounds
    {
        get => !_unconstrained;
        init => _unconstrained = !value;
    }

    /// <summary>Dropdown (SplitOpen/SplitClose) seam: (selected-row centre Y) − (popup centre Y) in POPUP-LOCAL px —
    /// WinUI <c>SplitOpenThemeAnimation.OffsetFromCenter</c> (the ComboBox carousel centres the reveal on the selected
    /// row; ThemeAnimations.cpp:682 registers ClipTranslateY = OffsetFromCenter immediately). Null (the default) keeps
    /// the anchor-edge reveal. Only meaningful with <see cref="PopupChrome.Dropdown"/>.</summary>
    public float? SeamOffsetY { get; init; }

    /// <summary>The card a frosted chrome draws for THIS popup (null, the default: the chrome's own, <see cref="FlyoutSurface"/>'s plate for it). A
    /// control whose popup is themed apart from the menus and dropdowns hands its style's card here (the AutoSuggestBox's suggestions).</summary>
    public PopupPlate? Plate { get; init; }

    /// <summary>WinUI <c>FlyoutBase.OverlayInputPassThroughElement</c> (FlyoutBase_Partial.cpp:3922-3938): pointer
    /// input over THIS node's rendered bounds bypasses the light-dismiss scrim while the popup is open — the MenuBar
    /// keeps hover-switching titles with a menu down (MenuBarItem.cpp:64-70 sets the bar as the pass-through).
    /// (The full FlyoutShowMode surface — Transient / TransientWithDismissOnPointerMoveAway 80px — remains open;
    /// tracked as engine item 31 in docs/plans/winui-parity-sweep.md.)</summary>
    public Func<NodeHandle>? PassThrough { get; init; }

    /// <summary>Post-placement horizontal nudge in px, MIRRORED when the positioner flips the popup to the anchor's
    /// other side: the cascading-menu 4px overlap onto its owner (CascadingMenuHelper.h:121
    /// <c>m_subMenuOverlapPixels = 4</c>; cpp:678 subMenuPosition.X += subItemWidth − 4 → pass −4 with
    /// <see cref="FlyoutPlacement.RightEdgeAlignedTop"/>).</summary>
    public float AnchorOffsetX { get; init; }

    /// <summary>When the anchor dies (generation-dead, parked, or deactivated KeepAlive page), keep the last placed
    /// rect instead of closing. Default false closes the overlay with its usual fade the frame the anchor dies.</summary>
    public bool FreezeAtLastRect { get; init; }

    /// <summary>DECLARE: this popup sits over content the acrylic compositor cannot sample (a video hole). A frosted
    /// popup (menu, CommandBar or card chrome) then leases an OS popup window for its material even when it fits the
    /// window, because the window's compositor material is the one backdrop that frosts a video
    /// (<c>OverlayHost.WantsMaterialWindow</c>); where no window can be leased it paints the flat plate and never takes the
    /// in-app acrylic path. The LEASE no longer needs the declaration: the host also leases for any frosted popup whose
    /// first measured placement lies over a live video surface (<c>InputHooks.VideoUnder</c>), which is right whether the
    /// popup sits over the video itself or over UI painted on top of the hole (DWM blurs both). What only the declaration
    /// buys is the flat-plate FALLBACK: geometry cannot choose it, because over UI painted on the hole (a Canvas cut to its
    /// panel under an opaque ground) the flat plate's see-through share shows that UI crisp and unblurred, so an inferred
    /// popup whose lease is refused keeps the ordinary in-app acrylic. A media transport's own quality/speed/captions
    /// pickers, which always open over the video they control, still state it once at open time.
    /// <para>No inverted backing field here (unlike <see cref="ConstrainToRootBounds"/>/<see cref="PinsAnchor"/>, whose
    /// storage is inverted only because their DEFAULT is true): this flag defaults FALSE, so a plain auto-property
    /// leaves <c>default(PopupOptions)</c> — and the <c>options.Equals(default)</c> "caller configured nothing" probes
    /// in Popup.cs — behaving exactly as before.</para></summary>
    public bool OpaqueSurface { get; init; }

    private readonly bool _noScrim;

    /// <summary>Modal only: false keeps the input-blocking/focus-trapping scrim but paints it transparent, so the app
    /// can own the dimming (or leave the content behind as a live preview). Default true. Stored inverted so
    /// <c>default(PopupOptions)</c> keeps the scrim.</summary>
    public bool ScrimVisual
    {
        get => !_noScrim;
        init => _noScrim = !value;
    }

    /// <summary>The menu preset — what every <see cref="MenuFlyout"/> opened from a button should pass (DropDownButton,
    /// <c>IconButton.Menu</c>): <see cref="FocusTrap"/> (Tab/Shift-Tab rove the rows), light dismiss
    /// (Escape / click-outside / window deactivation), <see cref="PopupChrome.Flyout"/> (MenuPopupThemeTransition), and
    /// <see cref="ConstrainToRootBounds"/> = false. WinUI menus are WINDOWED popups (FlyoutBase_Partial.cpp:3181-3205
    /// SetIsWindowedPopup): a menu that fits stays in-window, one that would be clipped by a small window escapes into
    /// an OS popup window (<c>OverlayHost.NeedsPopupWindow</c>), and a host without popup-window support falls back to
    /// constrained in-window placement. Derive variants with <c>with</c> (e.g. <c>PopupOptions.Menu with { PassThrough = … }</c>).</summary>
    public static PopupOptions Menu => new(FocusTrap: true, DismissBehavior: DismissBehavior.LightDismiss, Chrome: PopupChrome.Flyout)
    {
        ConstrainToRootBounds = false,
    };
}

public interface IOverlayService
{
    /// <summary>Open <paramref name="content"/> anchored to a node. The defaults (<c>default(PopupOptions)</c>) are a
    /// CONSTRAINED popup — clamped inside the window, so a tall menu in a small window clips. For a menu pass
    /// <see cref="PopupOptions.Menu"/> (the 4-argument overload) so it can escape into a popup window when it does not fit.</summary>
    OverlayHandle Open(Func<NodeHandle> anchor, Func<Element> content, FlyoutPlacement placement = FlyoutPlacement.BottomLeft);
    /// <summary>Open <paramref name="content"/> anchored to a node with explicit <paramref name="options"/>. Menus
    /// (a <see cref="MenuFlyout"/> body) should pass <see cref="PopupOptions.Menu"/>: focus trap, light dismiss and
    /// windowed-when-escaping placement, the WinUI menu contract.</summary>
    OverlayHandle Open(Func<NodeHandle> anchor, Func<Element> content, FlyoutPlacement placement, PopupOptions options);

    /// <summary>Open anchored to an arbitrary window-DIP RECT instead of a scene node — pointer-relative placement
    /// (ToolTip PlacementMode.Mouse, context menus at the right-tap point). <paramref name="owner"/> (optional) is the
    /// logical owner node, used only to resolve the nested-overlay parent chain for cascade close.</summary>
    OverlayHandle OpenAt(Func<RectF> anchorRect, Func<Element> content, FlyoutPlacement placement, PopupOptions options = default, Func<NodeHandle>? owner = null);

    /// <summary>Open at a node-LOCAL point (a right-tap / context-menu point): builds the window-DIP anchor rect from
    /// the <paramref name="owner"/> node's absolute rect + <paramref name="local"/>, minus the positioner's
    /// <c>FlyoutMargin</c> so the presenter top-left lands ON the point (the ToolTip PlacementMode.Mouse precedent).
    /// <paramref name="owner"/> also feeds the nested-overlay parent chain (a context menu ON a flyout cascade-closes
    /// with it).</summary>
    OverlayHandle OpenAtLocal(Func<NodeHandle> owner, Point2 local, Func<Element> content, FlyoutPlacement placement = FlyoutPlacement.BottomEdgeAlignedLeft, PopupOptions options = default);

    void CloseTop();
    void CloseAll();
    bool AnyOpen { get; }

    /// <summary>Anchor-liveness consult (WS3 P6 <see cref="PopupOptions.PinsAnchor"/>): true when some open,
    /// non-closing overlay with <see cref="PopupOptions.PinsAnchor"/> is anchored to <paramref name="scope"/> or to a
    /// node inside its subtree. Auto-hide logic (a chrome idle-hide timer, ToolTipClock-style dismissal) consults this
    /// so a flyout opened from within an auto-hiding scope keeps the scope alive while it is open. Rides
    /// <see cref="PinEpoch"/> for reactivity (a consulting effect subscribes to that + calls this).</summary>
    bool IsAnchorPinned(NodeHandle scope);

    /// <summary>Bumps whenever the set of open pinning anchors changes (open/close of a <see cref="PopupOptions.PinsAnchor"/>
    /// overlay). A consuming effect subscribes to this and re-reads <see cref="IsAnchorPinned"/> — the engine-visible
    /// counter half of the anchor-liveness contract.</summary>
    IReadSignal<int> PinEpoch { get; }
}

/// <summary>Ambient overlay service, provided by the nearest <see cref="OverlayHost"/>.</summary>
public static class Overlay
{
    public static readonly Context<IOverlayService> Service = new(NullOverlayService.Instance);
    public static readonly Context<Signal<OverlayPlacementInfo>?> Placement = new(null);
}
/// <summary>Resolved popup placement in popup-local coordinates, updated by <see cref="OverlayHost"/> after layout.</summary>
public readonly record struct OverlayPlacementInfo(
    float AnchorCenterX,
    float AnchorCenterY,
    float PopupWidth,
    float PopupHeight,
    bool OpensUp);

internal sealed class NullOverlayService : IOverlayService
{
    public static readonly NullOverlayService Instance = new();
    public OverlayHandle Open(Func<NodeHandle> a, Func<Element> c, FlyoutPlacement p) => new();
    public OverlayHandle Open(Func<NodeHandle> a, Func<Element> c, FlyoutPlacement p, PopupOptions o) => new();
    public OverlayHandle OpenAt(Func<RectF> r, Func<Element> c, FlyoutPlacement p, PopupOptions o = default, Func<NodeHandle>? owner = null) => new();
    public OverlayHandle OpenAtLocal(Func<NodeHandle> owner, Point2 local, Func<Element> c, FlyoutPlacement p = FlyoutPlacement.BottomEdgeAlignedLeft, PopupOptions o = default) => new();
    public void CloseTop() { }
    public void CloseAll() { }
    public bool AnyOpen => false;
    public bool IsAnchorPinned(NodeHandle scope) => false;
    private static readonly Signal<int> _noPinEpoch = new(0);
    public IReadSignal<int> PinEpoch => _noPinEpoch;
}

internal sealed class OverlayEntry
{
    public OverlayServiceImpl? Service;   // the service that opened it (a press inside its surface reports back to it)
    public int Id;
    public required Func<NodeHandle> Anchor;
    public Func<RectF>? AnchorRect;   // rect-anchored open (derived/pointer rect, live-followed) — wins over Anchor when set
    public required Func<Element> Content;
    public FlyoutPlacement Placement;
    public required OverlayHandle Handle;
    public NodeHandle WrapperNode;    // measured + translated for placement
    public NodeHandle SurfaceNode;    // presenter surface: the clip-reveal + translate + opacity animate this node
    public NodeHandle PlateNode;      // menu chrome plate (acrylic+stroke+shadow): the WinUI MenuFlyoutPresenterBorder ScaleY stretch animates this node
    public PopupPlate? Plate;         // the caller's card (PopupOptions.Plate), null = the chrome's own
    public PopupPlate? PlateStyle;    // the card the surface last rendered (FlyoutSurface reports it): the backdrop sync + corner squaring read it, never re-resolve per frame
    public float? SeamOffsetY;        // Dropdown SplitOpen/SplitClose seam (PopupOptions.SeamOffsetY)
    public Func<NodeHandle>? PassThrough;   // WinUI OverlayInputPassThroughElement (PopupOptions.PassThrough)
    public float AnchorOffsetX;       // post-placement nudge, mirrored on flip (cascade 4px overlap)
    public float MeasuredW;
    public float MeasuredH;
    public RectF LastAnchorRect;      // anchor rect at last placement — the live-anchor follow re-places on drift
    public RectF LastViewport;        // root viewport at last placement — the follow re-places an in-window popup on a window resize
    public bool OpensUp;
    public CornerJoin CornerJoin;     // which popup corners abut the anchor (corner-squaring for ComboBox/AutoSuggestBox)
    public FlyoutPlacement EffectivePlacement;   // placement that WON after fallback (FlyoutPositioner) — drives the PopupThemeTransition entrance AXIS
    public NodeHandle SavedFocus;     // focus captured at open time → restored when the close STARTS (WinUI timing)
    public bool FocusTrap;
    public bool PreserveFocusOnOpen;
    public bool ScopePushed;          // a dispatcher focus scope is live for this entry (popped at close start)
    public DismissBehavior DismissBehavior;
    public PopupChrome Chrome;
    public bool ConstrainToRootBounds = true;
    public bool PinsAnchor = true;    // WS3 P6 anchor-liveness: pins the anchor's auto-hide scope while open
    public bool FreezeAtLastRect;     // opt-in: dead-anchor holds last rect instead of BeginClose
    public bool OpaqueSurface;        // PopupOptions.OpaqueSurface: DECLARED over a video hole — leases a window for its material; flat plate if it cannot (never set by inference)
    public bool ScrimVisual = true;   // PopupOptions.ScrimVisual: Modal only — false keeps blocking/trap but paints the scrim transparent
    /// <summary>One-way latch: the host declined a popup-window lease for this entry, so stop asking. The refusal is a
    /// property of the HOST (its device/async-render-loop configuration), not of this popup's placement, so it cannot
    /// become a grant later in this entry's life — see the lease site.</summary>
    public bool PopupWindowRefused;
    /// <summary>One-way latch: at its first measured placement this entry stays in-window for its whole life and never
    /// leases a window: it FIT the root bounds (the work-area placement an OS popup window would give it was the very rect
    /// the in-window placement gives it), or it could never escape the window (constrained, or a chrome with no escape
    /// window) and was not over a video. See <see cref="OverlayHost.NeedsPopupWindow"/>.</summary>
    public bool InWindowByFit;
    /// <summary>One-way latch, the other answer to the same first-measure question: this entry leases a popup window
    /// although it FIT the root bounds (or may not leave them at all), for its MATERIAL. A frosted popup over a video can
    /// only be frosted by the compositor: the in-app backdrop pass cannot sample the video plane. "Over a video" is
    /// DECLARED (<see cref="OpaqueSurface"/>), inherited (a cascade of a menu that leased for this reason) or GEOMETRY (a
    /// live video surface under the in-window placement, <c>InputHooks.VideoUnder</c>). Its window is placed with the
    /// IN-WINDOW geometry (the root bounds as its container, never the monitor work area), so it sits exactly where the
    /// in-window popup would, a constrained popup included; only the material changes. See
    /// <see cref="OverlayHost.WantsMaterialWindow"/>.</summary>
    public bool WindowForMaterial;
    public bool WantWindowedLogged;
    public bool OwnerWasLive;         // latch: this entry's owner node has been observed live at least once
    public bool AnchorDeathNotified;  // one-shot: don't re-BeginClose every frame after a vetoed dead-anchor close
    public long CloseStartTicks;      // BeginClose stamp; AfterAnimations force-finalizes past ClosingDeadlineMs
    public int ParentId = -1;         // nested flyout chain: the entry whose subtree contains this entry's anchor
    public int PopupWindowToken = -1; // host popup-window lease for an out-of-bounds popup (-1 = none/in-window)
    public OverlayPhase Phase;
    public bool OpenSeeded;
    /// <summary>Stopwatch stamp of the Open() call — the start of the <c>media.flyout.open</c> first-paint budget probe
    /// (DEBUG / FLUENTGPU_DIAG only; <see cref="FluentGpu.Hosting.RenderBudget.Probe"/> folds away in release).</summary>
    public long OpenRequestTicks;
    public bool CloseSeeded;
    public OverlayCloseCause CloseCause;
    public Signal<OverlayPlacementInfo> PlacementInfo = new(default);
}

internal enum OverlayPhase : byte { Opening, Open, Closing }

internal sealed class OverlayServiceImpl : IOverlayService
{
    // WinUI MenuPopupThemeTransition unload opacity: 83ms linear (MenuPopupThemeTransition_Partial.h:23
    // s_OpacityChangeDuration; LayoutTransition_partial.cpp:530-531 unload keyframes).
    const float OpacityMs = 83f;
    // WinUI ToolTip FadeIn/FadeOutThemeAnimation: the OS-PVL opacity fade (WinTheme.cpp:169/182 TAS_FADEIN/TAS_FADEOUT),
    // 167ms on stock Windows themes — used for PopupChrome.Raw (ToolTip) instead of the menu's 83ms.
    internal const float RawFadeMs = 167f;

    private readonly Signal<int> _version;     // bump → OverlayHost re-renders
    private readonly Signal<int> _pinEpoch = new(0);   // bump → anchor-pin set changed (auto-hide consumers subscribe)
    private int _nextId;
    public readonly List<OverlayEntry> Entries = new(4);

    // Host-wired (via the InputHooks ambient): read/restore the focused node for WinUI flyout focus-restoration.
    public Func<NodeHandle>? GetFocus;
    public Action<NodeHandle>? RestoreFocus;
    public SceneStore? Scene;
    public AnimEngine? Anim;
    public InputHooks? Hooks;   // popup-window + work-area host seams (E4 windowed popups)
    public NodeHandle ScrimNode;
    public RectF ViewportRect;  // last rendered viewport (the live-anchor follow places against it between renders)

    public OverlayServiceImpl(Signal<int> version) => _version = version;

    public bool AnyOpen { get { foreach (var e in Entries) if (e.Phase != OverlayPhase.Closing) return true; return false; } }
    public bool AnyInputBlocking { get { foreach (var e in Entries) if (e.Phase != OverlayPhase.Closing && e.DismissBehavior != DismissBehavior.None) return true; return false; } }
    public bool AnyClosing { get { foreach (var e in Entries) if (e.Phase == OverlayPhase.Closing) return true; return false; } }
    public bool HasAfterAnimationWork() => AnyClosing;
    public bool AnyModal { get { foreach (var e in Entries) if (e.Phase != OverlayPhase.Closing && e.DismissBehavior == DismissBehavior.Modal) return true; return false; } }
    public bool AnyModalVisual { get { foreach (var e in Entries) if (e.DismissBehavior == DismissBehavior.Modal && e.ScrimVisual) return true; return false; } }
    public bool TopCanLightDismiss
    {
        get
        {
            for (int i = Entries.Count - 1; i >= 0; i--)
                if (Entries[i].Phase != OverlayPhase.Closing && Entries[i].DismissBehavior != DismissBehavior.None)
                    return Entries[i].DismissBehavior == DismissBehavior.LightDismiss;
            return false;
        }
    }

    public OverlayHandle Open(Func<NodeHandle> anchor, Func<Element> content, FlyoutPlacement placement = FlyoutPlacement.BottomLeft)
        => Open(anchor, content, placement, default);

    public OverlayHandle Open(Func<NodeHandle> anchor, Func<Element> content, FlyoutPlacement placement, PopupOptions options)
        => OpenCore(anchor, null, content, placement, options);

    public OverlayHandle OpenAt(Func<RectF> anchorRect, Func<Element> content, FlyoutPlacement placement, PopupOptions options = default, Func<NodeHandle>? owner = null)
        => OpenCore(owner ?? (static () => NodeHandle.Null), anchorRect, content, placement, options);

    public OverlayHandle OpenAtLocal(Func<NodeHandle> owner, Point2 local, Func<Element> content,
        FlyoutPlacement placement = FlyoutPlacement.BottomEdgeAlignedLeft, PopupOptions options = default)
        => OpenAt(
            () =>
            {
                var scene = Scene;
                var o = owner();
                RectF abs = scene is not null && !o.IsNull && scene.IsLive(o) ? scene.AbsoluteRect(o) : default;
                // −FlyoutMargin compensates the positioner's below-anchor gap so the presenter top-left lands ON the
                // point (the ToolTip.cs:171 PlacementMode.Mouse precedent). Zero-size rect ⇒ pure point placement.
                return new RectF(abs.X + local.X, abs.Y + local.Y - FlyoutPositioner.FlyoutMargin, 0f, 0f);
            },
            content, placement, options, owner);

    private OverlayHandle OpenCore(Func<NodeHandle> anchor, Func<RectF>? anchorRect, Func<Element> content, FlyoutPlacement placement, PopupOptions options)
    {
        int parentId = ResolveParentId(anchor);
        // Flyouts are one active chain, not an accumulating collection. Opening a new root light-dismiss flyout closes
        // the previous root (and its descendants); opening a nested flyout closes an existing sibling while preserving
        // its ancestor. Modal dialogs and caller-owned transient overlays are independent layers.
        if (options.DismissBehavior == DismissBehavior.LightDismiss)
            CloseCompetingLightDismiss(parentId);
        // A popup that takes the input (a menu, a flyout, a dialog) dismisses the automatic tooltip, open or pending: no input reaches
        // its owner while the popup holds it, so it would otherwise stay over the popup (ToolTipHost.DismissForPopup).
        if (options.DismissBehavior != DismissBehavior.None)
            ToolTipHost.DismissForPopup();

        var handle = new OverlayHandle { IsOpen = true };
        var entry = new OverlayEntry
        {
            Service = this,
            Id = _nextId++, Anchor = anchor, AnchorRect = anchorRect, Content = content, Placement = placement, Handle = handle,
            FocusTrap = options.FocusTrap,
            PreserveFocusOnOpen = options.PreserveFocusOnOpen,
            DismissBehavior = options.DismissBehavior,
            Chrome = options.Chrome,
            Plate = options.Plate,
            ConstrainToRootBounds = options.ConstrainToRootBounds,
            PinsAnchor = options.PinsAnchor,
            FreezeAtLastRect = options.FreezeAtLastRect,
            OpaqueSurface = options.OpaqueSurface,
            ScrimVisual = options.ScrimVisual,
            SeamOffsetY = options.SeamOffsetY,
            PassThrough = options.PassThrough,
            AnchorOffsetX = options.AnchorOffsetX,
            Phase = OverlayPhase.Opening,
            SavedFocus = GetFocus?.Invoke() ?? NodeHandle.Null,   // capture pre-open focus → restore on close
            ParentId = parentId,
            // Start of the media.flyout.open first-paint budget (see the probe at the open-seed site). Const-gated, so
            // the stamp itself is the only cost in a shipping build — and Stopwatch.GetTimestamp is a rdtsc-class read.
            OpenRequestTicks = FluentGpu.Hosting.RenderBudget.CompiledIn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L,
        };
        handle.CloseAction = cause => BeginClose(entry, cause);
        handle.FocusOutsideAction = () => FocusOutside(entry);
        Entries.Add(entry);
        if (entry.PinsAnchor) _pinEpoch.Value = _pinEpoch.Peek() + 1;
        Bump();
        return handle;
    }

    private void CloseCompetingLightDismiss(int parentId)
    {
        for (int i = Entries.Count - 1; i >= 0; i--)
        {
            var e = Entries[i];
            if (e.Phase == OverlayPhase.Closing || e.DismissBehavior != DismissBehavior.LightDismiss) continue;
            if ((parentId < 0 && e.ParentId < 0) || (parentId >= 0 && e.ParentId == parentId))
                BeginClose(e, OverlayCloseCause.Programmatic);
        }
    }

    // ── Anchor-liveness (WS3 P6 PopupOptions.PinsAnchor) ──────────────────────────────────────────────────────────────
    public IReadSignal<int> PinEpoch => _pinEpoch;

    /// <summary>True when an open, non-closing, PinsAnchor overlay is anchored to <paramref name="scope"/> or to a node
    /// inside its subtree (walk the anchor up its parent chain to <paramref name="scope"/>). Zero-alloc; O(entries×depth).</summary>
    public bool IsAnchorPinned(NodeHandle scope)
    {
        if (scope.IsNull || Scene is not { } scene) return false;
        foreach (var e in Entries)
        {
            if (e.Phase == OverlayPhase.Closing || !e.PinsAnchor) continue;
            var a = e.Anchor();
            if (a.IsNull || !scene.IsLive(a)) continue;
            for (var n = a; !n.IsNull; n = scene.Parent(n))
                if (n == scope) return true;
        }
        return false;
    }

    /// <see cref="OverlayHandle.IsFocusOutside"/>: the focused node is live and sits under neither this entry's
    /// wrapper nor the wrapper of any entry nested under it (ParentId chain). Null/dead focus is a cleared focus, not a
    /// departure: BeginClose's restore would otherwise hand it straight back to the field that was just blurred.
    internal bool FocusOutside(OverlayEntry e)
    {
        if (Scene is not { } scene) return false;
        var f = GetFocus?.Invoke() ?? NodeHandle.Null;
        if (f.IsNull || !scene.IsLive(f)) return false;
        foreach (var x in Entries)
            if (!x.WrapperNode.IsNull && NestedUnder(x, e) && IsUnder(scene, x.WrapperNode, f)) return false;
        return true;
    }

    // A parent always opened first (smaller Id), so the ParentId walk cannot cycle.
    private bool NestedUnder(OverlayEntry x, OverlayEntry root)
    {
        for (OverlayEntry? c = x; c is not null; c = EntryById(c.ParentId))
            if (ReferenceEquals(c, root)) return true;
        return false;
    }

    private OverlayEntry? EntryById(int id)
    {
        if (id < 0) return null;
        foreach (var x in Entries) if (x.Id == id) return x;
        return null;
    }

    /// <summary>Nested-flyout chain: the parent is the open entry whose wrapper subtree contains this entry's anchor
    /// (a MenuFlyoutSubItem anchored to an item INSIDE another popup). Closing a parent cascade-closes its children.</summary>
    /// <summary>Does an open popup that takes the input (a menu, a flyout, a dialog) stand between the pointer and
    /// <paramref name="node"/>: true unless none is open or the node lives inside the topmost one. A tooltip owner under a
    /// menu neither arms nor opens its bubble (<see cref="ToolTipHost"/>); one inside the menu or the dialog does.</summary>
    internal bool HoldsInputFrom(NodeHandle node)
    {
        for (int i = Entries.Count - 1; i >= 0; i--)
        {
            var e = Entries[i];
            if (e.Phase == OverlayPhase.Closing || e.DismissBehavior == DismissBehavior.None) continue;
            if (Scene is not { } scene || node.IsNull || !scene.IsLive(node) || e.WrapperNode.IsNull) return true;
            for (var n = node; !n.IsNull; n = scene.Parent(n))
                if (n == e.WrapperNode) return false;
            return true;
        }
        return false;
    }

    private int ResolveParentId(Func<NodeHandle> anchor)
    {
        if (Scene is not { } scene) return -1;
        var a = anchor();
        if (a.IsNull || !scene.IsLive(a)) return -1;
        for (var n = a; !n.IsNull; n = scene.Parent(n))
            foreach (var e in Entries)
                if (e.Phase != OverlayPhase.Closing && !e.WrapperNode.IsNull && e.WrapperNode == n)
                    return e.Id;
        return -1;
    }

    public void CloseTop()
        => CloseTop(OverlayCloseCause.Programmatic);

    internal void CloseTop(OverlayCloseCause cause)
    {
        for (int i = Entries.Count - 1; i >= 0; i--)
            if (Entries[i].Phase != OverlayPhase.Closing) { BeginClose(Entries[i], cause); return; }
    }

    /// <summary>A press landed inside <paramref name="e"/>'s own bounds on nothing interactive (FlyoutSurface.OwnPresses):
    /// <paramref name="e"/> stays open. The topmost input-blocking popup ABOVE it, if any, is outside the press: a
    /// light-dismiss one closes (its cascade with it), the scrim's old outside-press rule; a modal one keeps it.</summary>
    internal void PressInside(OverlayEntry e)
    {
        for (int i = Entries.Count - 1; i >= 0; i--)
        {
            var top = Entries[i];
            if (ReferenceEquals(top, e)) return;
            if (top.Phase == OverlayPhase.Closing || top.DismissBehavior == DismissBehavior.None) continue;
            if (top.DismissBehavior == DismissBehavior.LightDismiss) BeginClose(top, OverlayCloseCause.LightDismiss);
            return;
        }
    }

    internal void CloseTopInputBlocking(OverlayCloseCause cause)
    {
        for (int i = Entries.Count - 1; i >= 0; i--)
            if (Entries[i].Phase != OverlayPhase.Closing && Entries[i].DismissBehavior != DismissBehavior.None)
            { BeginClose(Entries[i], cause); return; }
    }

    public void CloseAll()
    {
        foreach (var e in Entries) BeginClose(e, OverlayCloseCause.Programmatic);
    }

    /// <summary>Window lost activation → close every light-dismiss overlay; modal (ContentDialog) and caller-owned
    /// (ToolTip) overlays stay. WinUI: <c>DismissalTriggerFlags::WindowDeactivated</c> is part of the default
    /// light-dismiss trigger set (Popup_Partial.h:38); ContentDialog's modal popup excludes it.</summary>
    public void OnWindowBlur()
    {
        for (int i = Entries.Count - 1; i >= 0; i--)
        {
            var e = Entries[i];
            if (e.Phase != OverlayPhase.Closing && e.DismissBehavior == DismissBehavior.LightDismiss)
                BeginClose(e, OverlayCloseCause.LightDismiss);
        }
    }

    // Start the close: cascade-close child flyouts first, restore focus NOW (WinUI restores the saved focus when
    // Hide() begins — Popup_Partial.h:63-64 SavedFocusState; FlyoutBase returns focus to the invoker synchronously on
    // Hide, not after the close animation), then keep the entry (so it stays on top and fades) and mark it closing;
    // the host seeds the fade-out and AfterAnimations removes it once the animation settles.
    internal void BeginClose(OverlayEntry e, OverlayCloseCause cause)
    {
        if (e.Phase == OverlayPhase.Closing) return;
        if (e.Handle.ClosingAction is { } beforeClose && !beforeClose(cause)) return;

        // Cascade: children close first (their focus restores into THIS popup's content, which then chains to the
        // original invoker when this entry's own restore runs below) — WinUI nested MenuFlyoutSubItem close order.
        for (int i = Entries.Count - 1; i >= 0; i--)
        {
            var c = Entries[i];
            if (c.ParentId == e.Id && c.Phase != OverlayPhase.Closing) BeginClose(c, cause);
        }

        e.CloseCause = cause;
        e.Phase = OverlayPhase.Closing;
        e.CloseStartTicks = Stopwatch.GetTimestamp();
        e.Handle.IsOpen = false;
        if (e.PinsAnchor) _pinEpoch.Value = _pinEpoch.Peek() + 1;   // close START unpins the anchor scope

        // The focus trap lifts when the close STARTS (the WinUI DialogShowing → DialogHidden Tab-cycle teardown:
        // ContentDialog_themeresources.xaml:123 sets BackgroundElement.TabFocusNavigation=Cycle only while showing),
        // so the focus restore below can land OUTSIDE the dying overlay.
        if (e.ScopePushed)
        {
            e.ScopePushed = false;
            Hooks?.PopFocusScope?.Invoke(e.WrapperNode);
        }

        // Per-level focus restore at close START. Restore only when focus still lives inside this overlay's subtree
        // (or points at a dead/null node) — a popup that never took focus must not yank it from elsewhere
        // (CPopup::Close restores its saved focus only while it owns focus).
        if (!e.SavedFocus.IsNull && RestoreFocus is not null && Scene is { } sc)
        {
            var cur = GetFocus?.Invoke() ?? NodeHandle.Null;
            bool inside = cur.IsNull || !sc.IsLive(cur);
            if (!inside && !e.WrapperNode.IsNull)
                for (var n = cur; !n.IsNull; n = sc.Parent(n))
                    if (n == e.WrapperNode) { inside = true; break; }
            if (inside && sc.IsLive(e.SavedFocus)) RestoreFocus(e.SavedFocus);
        }

        // Dismiss-and-reopen seam (context menus): once no non-closing entry remains, the scrim must stop hit-testing
        // SYNCHRONOUSLY so a right-click redispatch (InputHooks.RedispatchContextAt, fired right after CloseTop on the
        // scrim's own OnContextRequested) hit-tests THROUGH the dying scrim to the node beneath in the same gesture.
        // The next OverlayHost render re-derives HitTestVisible from AnyOpen (now false) — this applies that value a
        // beat early; it never contradicts it (the scrim stays present + visible while the last popup fades).
        if (!AnyInputBlocking && Scene is { } scrimScene && !ScrimNode.IsNull && scrimScene.IsLive(ScrimNode))
        {
            scrimScene.Unmark(ScrimNode, NodeFlags.HitTestVisible);
            scrimScene.Mark(ScrimNode, NodeFlags.PaintDirty);
        }

        SeedCloseIfNeeded(e);
        Bump();
    }

    internal void SeedCloseIfNeeded(OverlayEntry e)
    {
        if (e.CloseSeeded) return;
        if (Scene is not { } scene || Anim is not { } anim) return;
        if (e.SurfaceNode.IsNull || !scene.IsLive(e.SurfaceNode)) return;

        e.CloseSeeded = true;
        ref NodePaint surfacePaint = ref scene.Paint(e.SurfaceNode);
        float currentScaleX = surfacePaint.LocalTransform.M11;
        float currentScaleY = surfacePaint.LocalTransform.M22;
        float currentOpacity = surfacePaint.Opacity;

        if (e.Chrome == PopupChrome.TeachingTip && e.MeasuredW > 0f && e.MeasuredH > 0f)
        {
            // WinUI TeachingTip contract: scale 1 → 20/Width over 200ms cubic-bezier(0.7,0,1,0.5)
            // (TeachingTip.cpp:1695–1712 contractAnimation keyframes; TeachingTip.h:235 m_contractAnimationDuration,
            // :306–307 contract control points). The contract storyboard has NO opacity keyframes — the tip shrinks
            // at full opacity, then the popup closes.
            float sx = 20f / e.MeasuredW;
            float sy = 20f / e.MeasuredH;
            var ease = EasingSpec.CubicBezier(0.7f, 0.0f, 1.0f, 0.5f);
            anim.Animate(e.SurfaceNode, AnimChannel.ScaleX, currentScaleX, sx, 200f, ease);
            anim.Animate(e.SurfaceNode, AnimChannel.ScaleY, currentScaleY, sy, 200f, ease);
        }
        else if (e.Chrome == PopupChrome.Modal)
        {
            anim.Animate(e.SurfaceNode, AnimChannel.ScaleX, currentScaleX, 1.05f, 167f, Easing.FluentPopOpen);
            anim.Animate(e.SurfaceNode, AnimChannel.ScaleY, currentScaleY, 1.05f, 167f, Easing.FluentPopOpen);
            anim.Animate(e.SurfaceNode, AnimChannel.Opacity, currentOpacity, 0f, OpacityMs, Easing.Linear);
            if (!ScrimNode.IsNull && scene.IsLive(ScrimNode))
            {
                float scrimOpacity = scene.Paint(ScrimNode).Opacity;
                anim.Animate(ScrimNode, AnimChannel.Opacity, scrimOpacity, 0f, OpacityMs, Easing.Linear);
            }
        }
        else if (e.Chrome == PopupChrome.Dropdown && e.MeasuredH > 0f)
        {
            // WinUI ComboBox dropdown close = SplitCloseThemeAnimation (generic.xaml:9056; ThemeAnimations.cpp:733+):
            // the clip COLLAPSES toward the anchor edge to closedRatio 0.15 of the opened length over
            // s_CloseDuration=167ms cubic-bezier(0,0,0,1) (ThemeAnimations.cpp:741 closedRatio; cpp:746-747 easing;
            // SplitCloseThemeAnimation_Partial.h:16), and opacity fades 1→0 over the LAST 83ms — begin time
            // s_OpacityChangeBeginTime = 167−83 = 84ms (Partial.h:17-18; cpp:826-828 background opacity keyframes).
            float fullH = e.MeasuredH;
            float closedH = fullH * 0.15f;
            float curT = surfacePaint.ClipRect.IsInfinite ? 0f : surfacePaint.ClipRect.Y;
            float curB = surfacePaint.ClipRect.IsInfinite ? fullH : surfacePaint.ClipRect.Bottom;
            if (e.SeamOffsetY is float seam)
            {
                // Seam form (the non-editable ComboBox carousel): the clip band collapses BOTH ways toward the seam
                // (selected-row centre = H/2 + OffsetFromCenter; ClipTranslateY = offset immediately, cpp:823; clip
                // origin {0,0.5}, cpp:740). Final ClipScaleY = closedRatio 0.15 — or the off-edge compensation
                // pixelsOff/H·2 + 0.15 when |offset| > H·(1−0.15)/2 (cpp:798-811) ⇒ half-height
                // max(0.075·H, |offset| − 0.35·H). Content TranslateY stays 0 (no ContentTranslationOffset).
                float c = fullH * 0.5f + seam;
                float halfF = MathF.Max(0.075f * fullH, MathF.Abs(seam) - 0.35f * fullH);
                anim.Animate(e.SurfaceNode, AnimChannel.ClipT, curT, c - halfF, 167f, Easing.FluentPopOpen);
                anim.Animate(e.SurfaceNode, AnimChannel.ClipB, curB, c + halfF, 167f, Easing.FluentPopOpen);
            }
            else if (e.OpensUp)
                anim.Animate(e.SurfaceNode, AnimChannel.ClipT, curT, fullH - closedH, 167f, Easing.FluentPopOpen);
            else
                anim.Animate(e.SurfaceNode, AnimChannel.ClipB, curB, closedH, 167f, Easing.FluentPopOpen);
            anim.Animate(e.SurfaceNode, AnimChannel.Opacity, currentOpacity, 0f, OpacityMs, Easing.Linear, delayMs: 167f - OpacityMs);
        }
        else if (e.Chrome == PopupChrome.Static)
        {
            // A bare WinUI Popup has no close transition (no TransitionCollection on the AutoSuggestBox
            // SuggestionsPopup): hide instantly; AfterAnimations finalizes on the next pass (no live tracks).
            scene.Paint(e.SurfaceNode).Opacity = 0f;
            scene.Mark(e.SurfaceNode, NodeFlags.PaintDirty);
        }
        else
        {
            // Menus: WinUI MenuPopupThemeTransition unload (LayoutTransition_partial.cpp:525-544): an 83ms linear
            // fade; an interrupted load FREEZES the clip/translate at the interrupt offset (constant keyframes,
            // cpp:538-543) rather than snapping open — cancel the load tracks and leave the last composed
            // clip/transform in place. Generic flyouts (PopupChrome.Popup): TAS_HIDEPOPUP = the same 83ms linear
            // fade, no translate (OS PVL: OPACITY start=0 dur=83 linear is the only transform). ToolTip
            // (PopupChrome.Raw): FadeOutThemeAnimation = TAS_FADEOUT, 167ms linear (OS PVL dump; the ToolTip
            // template's Closed state, ToolTip_themeresources.xaml:59-63).
            anim.Cancel(e.SurfaceNode, AnimChannel.SizeH);
            anim.Cancel(e.SurfaceNode, AnimChannel.TranslateY);
            anim.Cancel(e.SurfaceNode, AnimChannel.TranslateX);   // horizontal (Left/Right) PopupThemeTransition entrance — freeze on close mid-open
            anim.Cancel(e.SurfaceNode, AnimChannel.ClipL);
            anim.Cancel(e.SurfaceNode, AnimChannel.ClipT);
            anim.Cancel(e.SurfaceNode, AnimChannel.ClipR);
            anim.Cancel(e.SurfaceNode, AnimChannel.ClipB);
            // The presenter-plate stretch freezes WITH the clip (an interrupted load keeps the LTE's interrupt state):
            // cancel (don't settle) the plate ScaleY so the chrome stays framing the frozen band through the fade.
            if (!e.PlateNode.IsNull && scene.IsLive(e.PlateNode))
                anim.Cancel(e.PlateNode, AnimChannel.ScaleY);
            scene.Mark(e.SurfaceNode, NodeFlags.PaintDirty);
            // Windowed (OS-backed) menus: ALSO fade the composition CHROME (acrylic + shadow) over the same 83ms via the
            // host. The engine SurfaceNode fade below covers the swapchain CONTENT (border + items), and the chrome lives
            // on separate composition visuals, so content + acrylic each fade exactly once (no double-fade). The popup
            // window is torn down at finalize, after the fade settles — so the acrylic fades out instead of vanishing.
            if (e.PopupWindowToken >= 0) Hooks?.AnimatePopupClose?.Invoke(e.PopupWindowToken);
            float fadeMs = e.Chrome == PopupChrome.Raw ? RawFadeMs : OpacityMs;
            anim.Animate(e.SurfaceNode, AnimChannel.Opacity, currentOpacity, 0f, fadeMs, Easing.Linear);
        }
    }

    internal const long ClosingDeadlineMs = 2000;

    /// <summary>Host phase 7.1: remove closing entries whose retained tracks have settled, before recording the frame —
    /// and follow LIVE anchors: an open popup whose anchor node moved, whose own content re-laid it out at a new size, or
    /// (in-window) whose root viewport resized, since its last placement re-places (the WinUI slider thumb tooltip tracks
    /// the scrubbing thumb; an anchored flyout rides a reflow; an upward menu that gains a row stays on its anchor; a
    /// flyout on a top-left anchor is re-clamped when the window narrows). No OverlayHost re-render, no open-animation
    /// reseed; silent (zero writes) while the anchor, the popup size and the window are still.</summary>
    public void AfterAnimations()
    {
        if (Scene is not { } scene || Anim is not { } anim) return;
        // Keep the viewport rect live without re-rendering OverlayHost on resize (the host now reads root bounds, not
        // UseContext(Viewport.Size)): refresh from the laid-out root each frame so anchor-follow placement clamps correctly.
        if (!scene.Root.IsNull) { var rb = scene.Bounds(scene.Root); ViewportRect = new RectF(0f, 0f, rb.W, rb.H); }
        for (int i = Entries.Count - 1; i >= 0; i--)
        {
            var e = Entries[i];
            if (e.Phase != OverlayPhase.Closing) continue;
            bool surfaceSettled = e.CloseSeeded
                && (e.SurfaceNode.IsNull || !scene.IsLive(e.SurfaceNode) || !anim.HasTracks(e.SurfaceNode));
            bool scrimSettled = e.Chrome != PopupChrome.Modal || ScrimNode.IsNull || !scene.IsLive(ScrimNode) || !anim.HasTracks(ScrimNode);
            bool deadline = e.CloseStartTicks != 0
                && (Stopwatch.GetTimestamp() - e.CloseStartTicks) * 1000.0 / Stopwatch.Frequency >= ClosingDeadlineMs;
            if ((surfaceSettled && scrimSettled) || deadline) Finalize(e);
        }

        // Frosted-backdrop reconcile, EVERY frame and every entry (it is idempotent — a no-op write when nothing
        // changed). Per-placement was enough while the only input was the popup-window lease, which cannot change under
        // a still anchor; it is not enough for the video-hole state, which flips under a perfectly still popup whenever
        // playback starts/stops, the video moves between the dock/PiP/fullscreen placements, or the window resizes. A
        // stale answer there is not a wrong pixel, it is a full-window repaint per frame for as long as the menu is up.
        for (int i = 0; i < Entries.Count; i++) OverlayHost.SyncWindowedMenuBackdrop(scene, Entries[i]);

        // Orphaned-owner prune (belt-and-braces for a control that forgets its unmount teardown — ToolTip's was the
        // reported case). An entry whose OWNER node was realized and is now gone from the scene has lost the component
        // that opened it: nothing will ever call Close(), the rect-thunk form is re-placed against a dead node on every
        // OverlayHost render and walks to the origin, and the node-anchored form freezes on stale geometry.
        // Close it the normal animated way so the fade + Finalize path (and any ClosedAction) still run.
        //
        // Null-forever owners (OpenAt's default `() => NodeHandle.Null`) stay exempt — those are point-placed popups
        // with no node to outlive. A NON-null generation-dead handle is prunable even if never observed live (the
        // OwnerWasLive latch used to skip that case, which stranded a tooltip opened in the same flush the owner died).
        // Modal is excluded unconditionally: a ContentDialog is app-modal, not owner-scoped.
        for (int i = Entries.Count - 1; i >= 0; i--)
        {
            var e = Entries[i];
            if (e.Phase == OverlayPhase.Closing) continue;
            if (e.Chrome == PopupChrome.Modal || e.DismissBehavior == DismissBehavior.Modal) continue;
            // A rect thunk has no node owner to prune. Resolve it directly each lifecycle frame so a dynamic target
            // that disappears (returns default) closes from its last placement instead of surviving until a coincidental
            // OverlayHost re-render and then walking to the origin.
            if (e.AnchorRect is not null)
            {
                if (ResolveAnchor(e, scene, out _) == AnchorResolve.Dead && !e.FreezeAtLastRect)
                {
                    BeginClose(e, OverlayCloseCause.Programmatic);
                    continue;
                }
            }
            var owner = e.Anchor();
            if (owner.IsNull) continue;   // point-placed / no owner — never prune
            // Flow.KeepAlive intentionally leaves an inactive page's nodes live while marking the whole subtree Parked.
            // A targeted popup must not survive that transition: its owner is no longer presented even though its handle
            // is generation-valid. Treat parked exactly like orphaned so cached pages cannot leak tips/flyouts over the
            // newly active route.
            if (scene.IsLive(owner) && (scene.Flags(owner) & NodeFlags.Parked) == 0)
            {
                e.OwnerWasLive = true;
                e.AnchorDeathNotified = false;
                continue;
            }
            if (e.FreezeAtLastRect || e.AnchorDeathNotified) continue;
            e.AnchorDeathNotified = true;
            BeginClose(e, OverlayCloseCause.Programmatic);
        }

        for (int i = 0; i < Entries.Count; i++)
        {
            var e = Entries[i];
            // Open, in-tree entries: Modal centers on the viewport, a Closing entry keeps its last placement while it fades.
            // Rect-thunk anchors follow too: the non-editable ComboBox carousel, the pickers, ToolTip, TeachingTip's
            // margin/center forms and OpenAtLocal all derive their rect from a LIVE node on every call, so a resize or reflow
            // that moves the target must re-place them like a node anchor (OverlayHost does not re-render on resize).
            // A constant rect never drifts, so it stays silent.
            if (e.Phase == OverlayPhase.Closing || e.Chrome == PopupChrome.Modal) continue;
            if (e.WrapperNode.IsNull || !scene.IsLive(e.WrapperNode) || e.MeasuredW <= 0f) continue;
            if (e.AnchorRect is not null)
            {
                // A rect entry whose owner died or parked holds its last placement: its thunk degrades to a synthetic
                // near-origin rect (not the origin ghost), and the prune above closes it unless a ClosingAction vetoed.
                var owner = e.Anchor();
                if (!owner.IsNull && (!scene.IsLive(owner) || (scene.Flags(owner) & NodeFlags.Parked) != 0)) continue;
            }
            var resolve = ResolveAnchor(e, scene, out var aRect);
            if (resolve == AnchorResolve.Dead)
            {
                if (!e.FreezeAtLastRect) BeginClose(e, OverlayCloseCause.Programmatic);
                continue;
            }
            if (resolve != AnchorResolve.Live) continue;
            // The popup's OWN laid-out size is the other placement input. Content that re-renders while open (a device
            // roster gaining a row, a suggestion list filtering per keystroke) re-solves the wrapper at a new size without
            // re-rendering this host, and a placement computed for the old height grows an upward popup DOWN over its
            // anchor (or leaves a gap above it when it shrinks). A 0×0 pass is not a measure.
            var wb = scene.Bounds(e.WrapperNode);
            bool resized = wb.W > 0f && wb.H > 0f
                && (MathF.Abs(wb.W - e.MeasuredW) >= 0.5f || MathF.Abs(wb.H - e.MeasuredH) >= 0.5f);
            // The third input is the container. A window restore/narrow/DPI move changes the root bounds under a still
            // anchor and a still popup (a flyout on a top-left toolbar button), and a placement clamped against the old
            // viewport hangs past the new right/bottom edge. A windowed popup places against the monitor work area, not
            // the root, so only an in-window entry compares it.
            bool windowed = e.PopupWindowToken >= 0;
            // A window leased only for its material keeps the in-window geometry: it re-places against the root like an
            // in-window entry.
            bool workAreaPlaced = windowed && !e.WindowForMaterial;
            bool viewportResized = !workAreaPlaced
                && (MathF.Abs(ViewportRect.W - e.LastViewport.W) >= 0.5f || MathF.Abs(ViewportRect.H - e.LastViewport.H) >= 0.5f);
            bool anchorStill = MathF.Abs(aRect.X - e.LastAnchorRect.X) < 0.5f && MathF.Abs(aRect.Y - e.LastAnchorRect.Y) < 0.5f
                && MathF.Abs(aRect.W - e.LastAnchorRect.W) < 0.5f && MathF.Abs(aRect.H - e.LastAnchorRect.H) < 0.5f;
            if (!resized && !viewportResized && anchorStill)
                continue;
            // A popup whose CONTENT grew or shrank under a still anchor and viewport keeps the side it opened on (its effective placement
            // leads the fallback): re-running the requested placement let a flyout that had fallen back to Left jump below its anchor
            // the moment a shorter body fitted there. It still moves when that side no longer fits (the fallback runs from it).
            var request = resized && !viewportResized && anchorStill ? e.EffectivePlacement : e.Placement;

            e.LastAnchorRect = aRect;
            e.LastViewport = ViewportRect;
            if (resized) { e.MeasuredW = wb.W; e.MeasuredH = wb.H; }
            var popupSize = new Size2(e.MeasuredW, e.MeasuredH);
            RectF container = ViewportRect;
            if (workAreaPlaced && Hooks is { GetWorkArea: { } workArea })
                container = workArea(new Point2(aRect.X + aRect.W * 0.5f, aRect.Y + aRect.H * 0.5f));

            var place = OverlayHost.ApplyAnchorOffsetX(
                FlyoutPositioner.Place(in aRect, in popupSize, in container, request, isWindowed: workAreaPlaced),
                e.AnchorOffsetX, in aRect);
            if (windowed)
                Hooks!.SetPopupWindowBounds?.Invoke(e.PopupWindowToken, new RectF(place.X, place.Y, e.MeasuredW, e.MeasuredH), place.OpensUp,
                    OverlayHost.ClosedRatioFor(e), OverlayHost.CardRadiusOf(e));

            e.OpensUp = place.OpensUp;
            e.CornerJoin = place.CornerJoin;
            e.EffectivePlacement = place.Placement;
            e.PlacementInfo.Value = new OverlayPlacementInfo(
                aRect.X + aRect.W * 0.5f - place.X,
                aRect.Y + aRect.H * 0.5f - place.Y,
                e.MeasuredW, e.MeasuredH, place.OpensUp);
            ref NodePaint wp = ref scene.Paint(e.WrapperNode);
            wp.LocalTransform = Affine2D.Translation(place.X, place.Y);
            scene.Mark(e.WrapperNode, NodeFlags.TransformDirty | NodeFlags.PaintDirty);
            if (!e.SurfaceNode.IsNull && scene.IsLive(e.SurfaceNode) && e.Chrome is PopupChrome.Flyout or PopupChrome.Dropdown)
            {
                scene.Paint(e.SurfaceNode).Corners = FlyoutSurface.CornersFor(e);
                scene.Mark(e.SurfaceNode, NodeFlags.PaintDirty);
            }
            OverlayHost.SyncWindowedMenuBackdrop(scene, e);
        }
    }

    /// <summary>KeepAlive exit/park/evict: close (or freeze) overlays whose node-anchor lives under the deactivated
    /// root. Seeds the close animation only — OverlayHost does not re-render synchronously.</summary>
    public void OnSubtreeDeactivated(NodeHandle root)
    {
        if (root.IsNull || Scene is not { } scene) return;
        for (int i = Entries.Count - 1; i >= 0; i--)
        {
            var e = Entries[i];
            if (e.Phase == OverlayPhase.Closing) continue;
            if (e.Chrome == PopupChrome.Modal || e.DismissBehavior == DismissBehavior.Modal) continue;
            var owner = e.Anchor();
            if (owner.IsNull) continue;
            if (!IsUnder(scene, root, owner)) continue;
            if (e.FreezeAtLastRect) continue;
            BeginClose(e, OverlayCloseCause.Programmatic);
        }
    }

    internal enum AnchorResolve : byte { Pending, Live, Dead }

    internal static bool IsOriginGhost(in RectF r) => r.X == 0f && r.Y == 0f && r.W == 0f && r.H == 0f;

    static bool IsUnder(SceneStore scene, NodeHandle root, NodeHandle node)
    {
        for (var n = node; !n.IsNull; n = scene.Parent(n))
            if (n == root) return true;
        return false;
    }

    internal AnchorResolve ResolveAnchor(OverlayEntry e, SceneStore scene, out RectF aRect)
    {
        aRect = default;
        if (e.AnchorRect is { } thunk)
        {
            aRect = thunk();
            return IsOriginGhost(in aRect) ? AnchorResolve.Dead : AnchorResolve.Live;
        }
        var owner = e.Anchor();
        if (owner.IsNull) return AnchorResolve.Pending;
        if (!scene.IsLive(owner)) return AnchorResolve.Dead;
        aRect = scene.AbsoluteRect(owner);
        return AnchorResolve.Live;
    }

    public void Finalize(OverlayEntry e)
    {
        if (Scene is { } scene)
        {
            // Finalization runs after AnimEngine.Tick but before record. The OverlayHost render that removes the logical
            // layer is scheduled for the NEXT frame, so the retained nodes can still be attached for one record pass.
            // Make the whole retained wrapper inert immediately (not just Surface opacity): otherwise a stale child write
            // or late channel composition can visibly "pop" the closed dialog/flyout back for a frame.
            if (!e.WrapperNode.IsNull && scene.IsLive(e.WrapperNode))
                HideSubtreeAndCancel(scene, Anim, e.WrapperNode);
            else if (!e.SurfaceNode.IsNull && scene.IsLive(e.SurfaceNode))
                HideSubtreeAndCancel(scene, Anim, e.SurfaceNode);
        }
        // Release the out-of-bounds popup window (hide + dispose + drop the second swapchain) with the entry.
        if (e.PopupWindowToken >= 0)
        {
            Hooks?.ClosePopupWindow?.Invoke(e.PopupWindowToken);
            e.PopupWindowToken = -1;
        }
        if (!Entries.Remove(e)) return;
        if (Entries.Count == 0 && Scene is { } sc && !ScrimNode.IsNull && sc.IsLive(ScrimNode))
        {
            Anim?.CancelAll(ScrimNode);
            sc.Paint(ScrimNode).Opacity = 0f;
            sc.Unmark(ScrimNode, NodeFlags.Visible | NodeFlags.HitTestVisible);
            sc.Mark(ScrimNode, NodeFlags.PaintDirty);
        }
        e.Handle.ClosedAction?.Invoke();
        e.Handle.ClosedWithCauseAction?.Invoke(e.CloseCause);
        // NOTE: focus restoration happens at close START in BeginClose (WinUI Hide() timing), not here.
        Bump();
    }

    private static void HideSubtreeAndCancel(SceneStore scene, AnimEngine? anim, NodeHandle node)
    {
        if (node.IsNull || !scene.IsLive(node)) return;
        anim?.CancelAll(node);
        scene.Paint(node).Opacity = 0f;
        scene.Unmark(node, NodeFlags.Visible | NodeFlags.HitTestVisible);
        scene.Mark(node, NodeFlags.PaintDirty);
        for (var c = scene.FirstChild(node); !c.IsNull; c = scene.NextSibling(c))
            HideSubtreeAndCancel(scene, anim, c);
    }

    /// <summary>Pre-focus key preview wired into the dispatcher via the InputHooks ambient: Escape closes the top overlay.</summary>
    public bool PreviewKey(int key)
    {
        if (key == Keys.Escape && AnyInputBlocking) { CloseTopInputBlocking(OverlayCloseCause.Escape); return true; }
        return false;
    }

    private void Bump() => _version.Value = _version.Peek() + 1;
}

/// <summary>
/// Wraps the app root and hosts anchored flyouts in a top-level ZStack.
/// The base <see cref="Child"/> is always the first ZStack child (so opening/closing an overlay never remounts it).
/// Open mirrors WinUI MenuPopupThemeTransition (LayoutTransition_partial.cpp:441-506): a 250ms cubic-bezier(0,0,0,1)
/// clip-reveal from the anchor edge whose CONTENT slides in with the reveal (TranslateY ±H·0.5 → 0 against a
/// counter-translated clip); the presenter does NOT fade at load. Close is the 83ms linear unload fade.
/// </summary>
public sealed class OverlayHost : Component
{
    /// <summary>The base app content wrapped by the overlay host (always the first ZStack child, so opening/closing an
    /// overlay never remounts it). Prefer <see cref="Create"/> (the documented factory); the property-init field stays
    /// public because the in-repo headless probes + shells compose the host via <c>new OverlayHost { Child = … }</c>.</summary>
    [MountOnceContent] public Element Child = new BoxEl();

    /// <summary>Whether this host's auto-mounted <see cref="ToastHost"/> claims <see cref="Toast.Default"/>. False for
    /// a secondary top-level window (e.g. a detached pop-out) so its toast lane never steals the process-default from
    /// the primary window — <see cref="Toast.Show"/> would otherwise render into whichever window's host last rendered.</summary>
    public bool IsPrimaryToastHost = true;

    /// <summary>The one canonical factory: wrap <paramref name="child"/> (the app root) in an overlay host that hosts
    /// anchored flyouts / menus / dialogs / toasts in a top-level ZStack. Resolve the service inside via
    /// <c>UseContext(Overlay.Service)</c>.</summary>
    public static Element Create([MountOnceContent] Element child, bool isPrimaryToastHost = true)
        => Embed.Comp(() => new OverlayHost { Child = child, IsPrimaryToastHost = isPrimaryToastHost });

    // WinUI MenuPopupThemeTransition timings: s_OpenDuration=250 / s_OpacityChangeDuration=83
    // (MenuPopupThemeTransition_Partial.h:23-24); ClosedRatio=0.5 for root menus (MenuFlyout_Partial.cpp:253
    // closedRatioConstant; cascaded MenuFlyoutSubItem popups use 0.67, MenuFlyoutSubItem_Partial.cpp:741 — wire that
    // through when sub-menus land in Wave 3).
    const float OpenMs = 250f, OpacityMs = 83f, ClosedRatio = 0.5f;
    // PopupThemeTransition (regular Flyout/FlyoutPresenter/controlled Popup, TAS_SHOWPOPUP), from the stock-Windows
    // uxtheme PVL: translate starts at 0 and settles over 367ms on cubic-bezier(.1,.9,.2,1); opacity holds at zero
    // for 83ms, then reaches one over 83ms linear. TAS_HIDEPOPUP is an 83ms linear opacity-only close.
    const float PopupTranslateMs = 367f, PopupOpacityDelayMs = 83f;

    // WHICH material a popup HWND would carry IF one is leased. This answers "what kind of window", NOT "window or
    // not" — the lease itself is decided by ConstrainToRootBounds AND fit (see the wantWindowed gate and
    // NeedsPopupWindow: only a popup that must leave the window leases one) or by the material rule
    // (WantsMaterialWindow). Menu + CommandBar chrome ask for the transparent composited acrylic host
    // (CompositionBackdrop's rounded host-backdrop group + tint over an opaque FallbackColor, plus its masked drop shadow)
    // for either reason; the generic card (PopupChrome.Popup, WinUI FlyoutPresenter) asks for it only when it leases for
    // its MATERIAL; every other chrome maps to None, which means a popup HWND is never leased for it at all — a
    // material-less popup window gets no CompositionBackdrop, and the engine acrylic compositor inside a popup swapchain
    // would blur that swapchain's own transparent-cleared back buffer.
    private static PopupWindowMaterial WindowMaterialFor(OverlayEntry e)
        => e.Chrome is PopupChrome.Flyout or PopupChrome.CommandBar || (e.Chrome == PopupChrome.Popup && e.WindowForMaterial)
            ? PopupWindowMaterial.TransientAcrylic : PopupWindowMaterial.None;

    /// <summary>May this popup ESCAPE into an OS popup window (open past the window edge, placed against the monitor work
    /// area)? Only when the caller let it leave the root bounds and its chrome is a menu or a CommandBarFlyout: the WinUI
    /// windowed-popup set. A card never escapes (it clamps in-window, as before); it may still lease for its material.</summary>
    private static bool MayEscapeWindow(OverlayEntry e)
        => !e.ConstrainToRootBounds && e.Chrome is PopupChrome.Flyout or PopupChrome.CommandBar;

    /// <summary>Can this popup's frost come from a popup window's material? Its chrome must have a window material for a
    /// material lease (menu, CommandBar, card; the ComboBox dropdown and the AutoSuggestBox list clip-reveal and square
    /// their anchor corners, which the window's rounded acrylic group cannot follow, so they keep the in-app path) and the
    /// card it rendered must be frosted (the test <see cref="SyncWindowedMenuBackdrop"/> uses: a solid plate covers the
    /// window's material anyway, so leasing for it buys nothing).</summary>
    private static bool CarriesWindowMaterial(OverlayEntry e)
        => e.Chrome is PopupChrome.Flyout or PopupChrome.CommandBar or PopupChrome.Popup
           && (e.PlateStyle is not { } plate || plate.Acrylic is not null);   // not rendered yet = the stock card, frosted (no allocation per pass)

    /// <summary>The geometry half of "over a video": does a live, visible video surface of this window composite under the
    /// popup's in-window placement (<see cref="InputHooks.VideoUnder"/>)? Asked once per popup, at its first measured
    /// placement. Only while the acrylic policy is on: with transparency effects off the in-app plate is its opaque
    /// fallback over the hole as everywhere else (no veil, no seam), and a window would only bring the frost back.</summary>
    private static bool VideoUnderPlacement(OverlayServiceImpl svc, in PopupPlacementResult inWindow)
        => FluentGpu.Dsl.Materials.AcrylicEnabled
           && svc.Hooks?.VideoUnder is { } videoUnder
           && videoUnder(new RectF(inWindow.X, inWindow.Y, inWindow.MeasuredW, inWindow.MeasuredH));

    /// <summary>The composition open-slide ratio for a windowed popup. Only the MENU chrome unfolds
    /// (MenuPopupThemeTransition: 0.5 root / 0.67 cascaded sub-menu — MenuFlyout_Partial.cpp:253,
    /// MenuFlyoutSubItem_Partial.cpp:741). Every other windowed chrome passes 0 = NO host slide: CommandBarFlyout
    /// drives its own 83ms body fade, and a FlyoutPresenter's entrance is the engine-side PopupThemeTransition — a
    /// host unfold on top of it would double-animate the surface (a card windowed for its material runs only that
    /// transition's fade: see its open seed).</summary>
    internal static float ClosedRatioFor(OverlayEntry e)
        => e.Chrome == PopupChrome.Flyout ? (e.ParentId >= 0 ? 0.67f : 0.5f) : 0f;

    /// <summary>The corner radius (DIP) of the card a windowed popup draws, for the window's composition acrylic and its
    /// masked shadow: the plate the surface rendered (<see cref="OverlayEntry.PlateStyle"/>), OverlayCornerRadius until it
    /// has. A menu plate and a card share it; a theme with square overlays (radius 0) gets a square frost.</summary>
    internal static float CardRadiusOf(OverlayEntry e) => e.PlateStyle?.Radius ?? Radii.Overlay;

    /// <summary>Does a popup that MAY leave the root bounds actually need an OS popup window? Only when the window would
    /// change what the user sees: the work-area placement (<paramref name="windowed"/>) differs from the in-window one
    /// (<paramref name="inWindow"/>) — it opens past the window edge, or the in-window placement had to flip, clamp or
    /// shrink it — or its parent menu is already windowed (an in-window child would draw UNDER the parent's HWND). An
    /// identical rect means the window buys nothing but its cost. Pure; pinned by gate.overlay.window-only-when-escaping.</summary>
    internal static bool NeedsPopupWindow(in PopupPlacementResult windowed, in PopupPlacementResult inWindow, bool parentWindowed)
    {
        const float Eps = 0.5f;
        return parentWindowed
            || MathF.Abs(windowed.X - inWindow.X) > Eps || MathF.Abs(windowed.Y - inWindow.Y) > Eps
            || MathF.Abs(windowed.MeasuredW - inWindow.MeasuredW) > Eps || MathF.Abs(windowed.MeasuredH - inWindow.MeasuredH) > Eps
            || windowed.OpensUp != inWindow.OpensUp;
    }

    /// <summary>Whether <paramref name="e"/>'s parent menu (a cascade) holds a popup-window lease.</summary>
    private static bool ParentIsWindowed(OverlayServiceImpl svc, OverlayEntry e)
    {
        if (e.ParentId < 0) return false;
        foreach (var p in svc.Entries)
            if (p.Id == e.ParentId) return p.PopupWindowToken >= 0;
        return false;
    }

    /// <summary>Whether <paramref name="e"/>'s parent menu holds a popup window leased for its material
    /// (<see cref="OverlayEntry.WindowForMaterial"/>).</summary>
    private static bool ParentIsMaterialWindow(OverlayServiceImpl svc, OverlayEntry e)
    {
        if (e.ParentId < 0) return false;
        foreach (var p in svc.Entries)
            if (p.Id == e.ParentId) return p.PopupWindowToken >= 0 && p.WindowForMaterial;
        return false;
    }

    /// <summary>Does a popup that FITS the window (or may not leave it) still lease an OS popup window? Only for its
    /// material: its frost can come from a window (<see cref="CarriesWindowMaterial"/>) and it is over a video, i.e.
    /// DECLARED over one (<see cref="PopupOptions.OpaqueSurface"/>), cascading from a menu that leased for this reason, or
    /// placed over a live video surface (<see cref="VideoUnderPlacement"/>). Over a video the window's compositor material
    /// is the one backdrop that can frost the picture: DWM blurs what is behind the popup HWND, the owner's video plane
    /// included, while the in-app acrylic is a pass over the UI swap chain, where the video is a hole and the plate draws
    /// only its tint veil (<c>AcrylicRecipe.OverVideo</c>) — a hard seam at the hole's edge, opaque frost outside, sharp
    /// video under 15 % tint inside. Geometry is enough to lease: over UI painted ON the hole (a Canvas cut to its panel
    /// under an opaque ground) DWM frosts that UI just as the in-app acrylic would. It is not enough for the flat
    /// <see cref="FlatAcrylicFill"/> fallback, which stays the declared popup's alone (see
    /// <see cref="SyncWindowedMenuBackdrop"/>). Every other popup stays in-window: the lease costs an HWND and a swap chain
    /// per open, and the engine acrylic is the better material over UI. Evaluated once, at the first measured placement
    /// (the hook is asked last, and only for a frosted chrome); the caller has already checked the host can lease.</summary>
    internal static bool WantsMaterialWindow(OverlayServiceImpl svc, OverlayEntry e, in PopupPlacementResult inWindow)
        => CarriesWindowMaterial(e)
           && (e.OpaqueSurface || ParentIsMaterialWindow(svc, e) || VideoUnderPlacement(svc, in inWindow));

    /// <summary>The smallest rect holding both the work area and the window's root bounds: everything a popup window may
    /// cover (the window can extend past the work area, e.g. a borderless full-screen window over the taskbar strip).</summary>
    private static RectF ReachOf(in RectF workArea, in RectF root)
    {
        float l = MathF.Min(workArea.X, root.X), t = MathF.Min(workArea.Y, root.Y);
        float r = MathF.Max(workArea.Right, root.Right), b = MathF.Max(workArea.Bottom, root.Bottom);
        return new RectF(l, t, r - l, b - t);
    }

    /// <summary>The WinUI acrylic recipe painted as ONE FLAT FILL: the tint COLOR at the coverage the in-app
    /// compositor's luminosity+tint layers apply over the blurred backdrop = 1 − (1−LuminosityOpacity)·(1−TintOpacity)
    /// (the fraction of the result that is NOT see-through backdrop). Light FlyoutLight (Lum .85 / Tint 0) ⇒ #FCFCFC
    /// @ .85 (Explorer near-opaque, kills the bleed-through); dark InAppDefault (Lum .96 / Tint .15) ⇒ #2C2C2C @ ~.97
    /// (a dark, faintly-translucent card). Used wherever the engine acrylic LAYER cannot run but the surface must still
    /// read as the same material: an OS-backed popup (DWM supplies the blur, but its system tint alone is far too weak
    /// — in light theme the app content bleeds straight through the menu), and a plate DECLARED over a video hole
    /// (<see cref="PopupOptions.OpaqueSurface"/>). Its see-through share is unblurred: right only over the video itself,
    /// which no backdrop pass can sample, never over UI.</summary>
    private static ColorF FlatAcrylicFill(in AcrylicSpec a)
    {
        float coverage = 1f - (1f - a.LuminosityOpacity) * (1f - a.TintOpacity);
        return a.Tint with { A = coverage };
    }

    /// <summary>What an OS-BACKED popup plate paints: the presenter's RESIDUAL tint only — the acrylic recipe's tint
    /// color at its own <c>TintOpacity</c> (dark #2C2C2C @ .15; light #FCFCFC @ 0 = fully transparent). This is WinUI's
    /// <c>MenuFlyoutPresenter</c>: a transparent presenter over <c>DesktopAcrylicBackdrop</c>, NOT a plate carrying the
    /// whole material.
    /// <para>It replaces <see cref="FlatAcrylicFill"/> on this path, and that substitution is the bug the flat,
    /// shadowless menus were. A windowed popup renders into its own swapchain, composited OVER the backdrop the WINDOW
    /// carries (CompositionBackdrop's rounded host-backdrop group + tint). Painting the recipe's ~96.6%-opaque coverage
    /// there occludes that backdrop completely: whatever blur the compositor produced, the user saw a flat slab of
    /// #2C2C2C. The material belongs to the WINDOW on this path; the plate owes it only the tint the presenter itself
    /// carries.</para>
    /// <para>The plate can be this transparent because the window always has something opaque behind it:
    /// CompositionBackdrop's opaque FallbackColor sprite sits at the BOTTOM of the acrylic group (under the
    /// host-backdrop brush, so it only shows where that brush renders empty). That sprite is also what the composition
    /// drop shadow is masked by — WinUI's no-transparency fallback is the solid FallbackColor WITH its elevation
    /// shadow, and both hold.</para></summary>
    private static ColorF OsBackedTintFill(in AcrylicSpec a) => a.Tint with { A = a.TintOpacity };

    /// <summary>Which node carries a chrome's acrylic + drop shadow. MENU chrome carries them on its stretch PLATE;
    /// every other frosted chrome is a single-card SURFACE (FlyoutSurface's non-menu branch). Raw / Modal / TeachingTip
    /// are chrome-less (a transparent transform host) and have nothing to reconcile.</summary>
    private static NodeHandle BackdropNodeOf(OverlayEntry e) => e.Chrome switch
    {
        PopupChrome.Flyout => e.PlateNode,
        PopupChrome.Raw or PopupChrome.Modal or PopupChrome.TeachingTip => NodeHandle.Null,
        _ => e.SurfaceNode,
    };

    /// <summary>Reconcile a popup's frosted backdrop to what its placement can actually support. THREE states, one
    /// idempotent write (it only mutates + marks paint-dirty when something actually changed, so it is safe to run
    /// every frame for every entry):
    /// <list type="bullet">
    /// <item><b>OS-backed</b> (a popup HWND was leased) — the WINDOW carries the material, so clear the engine acrylic
    /// AND the engine drop shadow (the window's own chrome owns both: DWM's system backdrop + its rounded-window shadow,
    /// or CompositionBackdrop's acrylic group + masked drop shadow in the fallback regime) and paint only
    /// <see cref="OsBackedTintFill"/> — the presenter's residual tint — over it.</item>
    /// <item><b>Declared over a video hole</b> (<see cref="PopupOptions.OpaqueSurface"/>) — clear the acrylic, keep the
    /// shadow, paint <see cref="FlatAcrylicFill"/>. Only the FALLBACK for such a popup: a declared popup leases a window
    /// for its material even when it fits (<see cref="WantsMaterialWindow"/>) and so is normally OS-backed; it lands here
    /// only where no window can be leased (host refusal, no popup-window platform, headless, a chrome with no window
    /// material).</item>
    /// <item><b>Ordinary in-window</b> — the engine acrylic + drop shadow, with the authored resting fill restored. A
    /// frosted popup placed over a live video surface normally never gets here: it leases a window for its material too
    /// (geometry, <see cref="WantsMaterialWindow"/>). It lands here where that lease is refused or its chrome has none,
    /// and keeps the acrylic: over the hole the plate draws its tint veil over whatever blur the video presenter supplies,
    /// replacing the crisp UI the back buffer holds over the hole (<c>AcrylicRecipe.OverVideo</c>, gpu-renderer.md §7.3);
    /// off the hole it is the ordinary opaque frost of the UI (a Canvas cut to the Now playing panel under its opaque
    /// ground and text). The flat fill is no stand-in for either: its see-through share (15% in light) shows whatever is
    /// under the plate crisp and unblurred, which is why inference never chooses it.</item>
    /// </list></summary>
    internal static void SyncWindowedMenuBackdrop(SceneStore scene, OverlayEntry e)
    {
        var target = BackdropNodeOf(e);
        if (target.IsNull || !scene.IsLive(target)) return;
        // The card the surface rendered (MenuFlyout.Style.Plate / ComboBox.Style.DropdownPlate / the stock card). A plate
        // with no frosted layer is a SOLID card: no acrylic in any state, its own fill everywhere (an opaque fill over an
        // OS-backed window simply covers the window's material), and its shadow only where the stock card has one.
        var plate = e.PlateStyle ?? PopupPlate.Fluent();
        bool osBacked = e.PopupWindowToken >= 0;
        // Only the caller's DECLARATION drops the acrylic for the flat plate (a media transport knows its pickers are
        // over the video). Geometry leases the material window (WantsMaterialWindow) but never picks this fallback: a
        // hole's rect says where the video was punched, not whether it still shows — the Classic/WinUI/Zune Canvas is cut
        // to the panel and painted over by its ground, meta and lyrics, so a plate over that panel "covers the hole" while
        // it sits over UI the acrylic samples fine, and the flat plate would show that UI crisp.
        bool overVideo = !osBacked && e.OpaqueSurface;
        // The WinUI fallback policy (Materials.AcrylicEnabled: transparency off / slow effects / energy saver). The
        // recorder already refuses to emit the layer; clearing the scene-side spec too keeps the host's own view of the
        // surface honest — otherwise every frame would author an acrylic nothing consumes, and the plate would keep the
        // acrylic-on resting fill while the surface is really running its fallback.
        bool policyOff = !FluentGpu.Dsl.Materials.AcrylicEnabled;
        bool wantAcrylic = plate.Acrylic is not null && !osBacked && !overVideo && !policyOff;
        bool wantShadow = !osBacked && plate.Shadow is not null;
        bool hasAcrylic = scene.TryGetAcrylic(target, out _);
        bool hasShadow = scene.TryGetShadow(target, out _);
        bool changed = false;
        if (wantAcrylic != hasAcrylic)
        {
            if (wantAcrylic) scene.SetAcrylic(target, plate.Acrylic!.Value); else scene.ClearAcrylic(target);
            changed = true;
        }
        if (wantShadow != hasShadow)
        {
            if (wantShadow) scene.SetShadow(target, plate.Shadow!.Value); else scene.ClearShadow(target);
            changed = true;
        }
        // The RESTING fill is Tok.AcrylicFlyout.Fallback for EVERY frosted chrome — there is no per-chrome exception,
        // and this runs for every entry every frame, so getting it wrong is not a one-off placement bug but a fill
        // rewritten under the user on every flip. FlyoutSurface authors that same fallback on BOTH shapes it builds
        // (the menu PLATE and the single-card surface — see its two fill comments), for one reason: the plate's visible
        // body is the engine acrylic LAYER, and the layer is not guaranteed to run.
        //   • Where it DOES run, the acrylic composites opaquely inside the plate, so the solid fill underneath is
        //     invisible — it costs a pixel of nothing.
        //   • Where it does NOT run, it is the only thing between the user and floating text: a non-primary swapchain
        //     (the detached video pop-out window) where the D3D12 backend silently drops PushLayer.
        // Restoring Transparent here — as this line used to, on the false premise that the host authored those two
        // chromes transparent-over-acrylic — stripped exactly the fallback FlyoutSurface's comment says must never be
        // stripped, and over a fullscreen video hole produced a menu that was nothing but its 1px ring and its item
        // text. Combined with the frame-to-frame flip of a geometric over-video query (since removed), that was the
        // flyout that alternated solid/invisible.
        // An OS-backed plate is the ONE case where a near-opaque resting fill is wrong rather than merely redundant:
        // its backdrop is the window's, underneath this swapchain, so the fill does not sit on top of a layer that
        // might not run — it sits on top of the material itself and hides it.
        ColorF desiredFill = plate.Acrylic is not { } recipe ? plate.Fill
                           : wantAcrylic ? plate.Fill
                           : osBacked ? OsBackedTintFill(recipe)
                           // Effects off is not the video-hole case: WinUI cross-fades to the FallbackColor itself,
                           // not to an approximation of the recipe's coverage.
                           : policyOff ? plate.Fill
                           : FlatAcrylicFill(recipe);

        ref NodePaint tp = ref scene.Paint(target);
        if (changed || !tp.Fill.Equals(desiredFill))
        {
            tp.Fill = desiredFill;
            scene.Mark(target, NodeFlags.PaintDirty);
        }
    }

    public override Element Render()
    {
        var version = UseSignal(0);
        var svcRef = UseRef<OverlayServiceImpl?>(null);
        svcRef.Value ??= new OverlayServiceImpl(version);
        var svc = svcRef.Value;
        svc.Scene = Context.Scene;
        svc.Anim = Context.Anim;
        int ver = version.Value;   // subscribe → re-render when overlays open/close

        var hooks = UseContext(InputHooks.Current);
        hooks.KeyPreview = svc.PreviewKey;
        hooks.SetAfterAnimations(svc, svc.AfterAnimations);
        hooks.HasAfterAnimationWork = svc.HasAfterAnimationWork;
        hooks.SetSubtreeDeactivatedListener(svc, svc.OnSubtreeDeactivated);
        svc.GetFocus = hooks.GetFocus;          // host-wired focus get/restore → flyout focus-restoration on close
        svc.RestoreFocus = hooks.RestoreFocus;
        svc.Hooks = hooks;                      // popup-window + work-area seams (E4 out-of-bounds popups)
        hooks.WindowBlurred = svc.OnWindowBlur; // window deactivation → light-dismiss overlays close (modal stays)
        // Viewport size read from the laid-out ROOT bounds, NOT UseContext(Viewport.Size): subscribing re-rendered this
        // (app-root) overlay host on EVERY window-resize tick (~12KB/resize → GC stutter felt as a hiccup mid-drag).
        // `version` (a popup opening/closing) is now the only re-render trigger. Open popups still track a live resize:
        // their anchor nodes move with layout and AfterAnimations re-places them every frame against the live root size.
        var rootSz = Context.Scene is { } sc0 && !sc0.Root.IsNull ? sc0.Bounds(sc0.Root) : default;
        var vp = new Size2(rootSz.W, rootSz.H);
        svc.ViewportRect = new RectF(0f, 0f, vp.Width, vp.Height);   // seed; AfterAnimations refreshes it post-layout

        // After layout (Bounds valid): place each popup, then seed its open (clip-unfold + slide) / close (fade) animation.
        UseLayoutEffect(() =>
        {
            var scene = Context.Scene;
            var anim = Context.Anim;
            if (scene is null || anim is null) return;
            var rb = !scene.Root.IsNull ? scene.Bounds(scene.Root) : default;   // live (post-layout) root size
            var vpRect = new RectF(0f, 0f, rb.W, rb.H);

            // WinUI OverlayInputPassThroughElement: register the first open entry's pass-through subtree on the
            // scrim — hover/press over its rendered bounds bypass the light-dismiss layer (the MenuBar keeps
            // hover-switching titles with a menu down, FlyoutBase_Partial.cpp:3922-3938). Cleared when none.
            if (!svc.ScrimNode.IsNull && scene.IsLive(svc.ScrimNode))
            {
                var pass = NodeHandle.Null;
                foreach (var e in svc.Entries)
                    if (e.Phase != OverlayPhase.Closing && e.PassThrough is { } pt) { pass = pt(); break; }
                scene.SetHitTestPassThrough(svc.ScrimNode, pass);
            }

            foreach (var e in svc.Entries)
            {
                if (e.WrapperNode.IsNull || !scene.IsLive(e.WrapperNode)) continue;
                // A CLOSING entry keeps its last placement (and its popup window, when windowed) while it fades —
                // re-placing it could yank it back into the viewport mid-fade.
                if (e.Chrome != PopupChrome.Modal && e.Phase != OverlayPhase.Closing)
                {
                    var resolve = svc.ResolveAnchor(e, scene, out var aRect);
                    if (resolve == OverlayServiceImpl.AnchorResolve.Dead)
                    {
                        if (!e.FreezeAtLastRect) svc.BeginClose(e, OverlayCloseCause.Programmatic);
                    }
                    else if (resolve == OverlayServiceImpl.AnchorResolve.Live)
                    {
                        var pRect = scene.AbsoluteRect(e.WrapperNode);
                        e.MeasuredW = pRect.W;
                        e.MeasuredH = pRect.H;
                        var popupSize = new Size2(pRect.W, pRect.H);

                        // Out-of-bounds (windowed) popups place against the MONITOR work area, in window-DIP space
                        // (WinUI FlyoutBase_Partial.cpp:3382-3392 useMonitorBounds = IsWindowedPopup()); constrained
                        // popups place against the viewport. The work-area seam is host-wired (AppHost → IPlatformApp
                        // GetWorkArea via MonitorFromPoint/GetMonitorInfo).
                        // WINDOW OR NOT. WinUI's stated rule is "MenuFlyouts are always windowed, whereas other
                        // flyouts are windowed if ShouldConstrainToRootBounds is false" (FlyoutBase_Partial.cpp:965-966)
                        // — but the REASON a MenuFlyout is windowed is that it MAY need to escape the window, and
                        // MenuFlyout::ShowAtCore is exactly where ShouldConstrainToRootBounds is forced false
                        // (MenuFlyout_Partial.cpp:145 SetIsWindowedPopup). So the two clauses are one clause, and the
                        // one thing that actually decides is ConstrainToRootBounds. A menu that CANNOT escape has no
                        // reason to pay for an HWND — and paying for it is not free, it is a REGRESSION: a windowed
                        // popup renders into its OWN swapchain, so it loses the engine's in-window acrylic (the proven
                        // one — gate.overlay.inwindow-acrylic-layer-emitted) and gets whatever the window's composition
                        // chrome manages instead. Shipped as "every menu is windowed", that produced the flat opaque
                        // grey audio-device menu (2026-09-20): no acrylic, no blur, no depth.
                        //
                        // So: ESCAPE-windowed IFF the caller declared the popup may leave the root bounds, AND its chrome
                        // is a menu or a CommandBarFlyout (MayEscapeWindow). The chrome clause is a DELIBERATE DEVIATION
                        // from WinUI: a material-less popup HWND gets no CompositionBackdrop (D3D12Device creates one only
                        // for DesktopAcrylic), and the engine's in-app acrylic is a backdrop pass of the PRIMARY window's
                        // composite — a popup swapchain replays its stream directly with no composite behind it, so a
                        // windowed FlyoutPresenter would composite a flat, unfrosted ~0.97-coverage
                        // slab instead of blurred app content (and ConfigurePopupChrome/AnimatePopupOpen/Close would
                        // all be silent no-ops). Such a popup therefore stays IN-WINDOW even when it asked to escape;
                        // only the material rule below leases one for it, with the desktop acrylic (WindowMaterialFor).
                        //
                        // Everything ELSE about a menu is chrome-keyed, not window-keyed, and is unchanged either way:
                        // FlyoutSurface still builds the two-layer plate+items MenuFlyoutPresenter for
                        // PopupChrome.Flyout, ClosedRatioFor still yields the 0.5/0.67 unfold, BackdropNodeOf still
                        // puts the acrylic + shadow on the PLATE, and the corner-join squaring still runs. The only
                        // difference an in-window menu sees is that it now drives the MenuPopupThemeTransition
                        // clip/translate itself (the `e.PopupWindowToken < 0` branch of the open seed) instead of
                        // handing the slide to the composition root — which is the same code path a windowed lease
                        // REFUSAL already took.
                        //
                        // And "may escape" is not "does escape". The permission is the caller's; whether this popup
                        // actually needs the window is GEOMETRY, decided once at its first measured placement
                        // (NeedsPopupWindow): a menu whose work-area placement is the very rect its in-window placement
                        // gives stays in-window for its whole life. The lease is the expensive half — a new HWND,
                        // swapchain and composition tree per open, the render thread parked while they are built, the
                        // window shown only after its first frame lands — and on a desktop-sized window almost every
                        // menu fits. Measured in Wavee (--menu-bench, the real right-click path, 2026-10-03): a leased
                        // track menu reached the screen at a median 21.7 ms vs 8.2 ms in-window and cost the UI thread
                        // 5.6 ms vs 1.0 ms per open; the first lease in a process took 16 ms on its own.
                        // The one exception is the MATERIAL: a frosted popup over a video leases even when it fits, and
                        // even when it may not leave the window at all (WantsMaterialWindow), because only the window's
                        // compositor material can frost the video plane. "Over a video" is the caller's declaration
                        // (PopupOptions.OpaqueSurface) OR geometry: a live video surface under the in-window placement
                        // (InputHooks.VideoUnder), asked once at the first measured placement. Geometry is right whether
                        // the popup sits over the picture itself or over UI painted on top of the hole: DWM frosts both.
                        bool canLease = svc.Hooks is { OpenPopupWindow: not null };
                        bool mayEscape = MayEscapeWindow(e);
                        bool wantWindowed = canLease && !e.InWindowByFit && (mayEscape || e.WindowForMaterial);
                        // A window leased for its MATERIAL (WantsMaterialWindow) keeps the in-window geometry: the root
                        // bounds are its container, so it sits exactly where the in-window popup would.
                        bool workAreaPlaced = wantWindowed && !e.WindowForMaterial;
                        RectF container = vpRect;
                        if (workAreaPlaced && svc.Hooks!.GetWorkArea is { } workArea)
                            container = workArea(new Point2(aRect.X + aRect.W * 0.5f, aRect.Y + aRect.H * 0.5f));

                        var place = ApplyAnchorOffsetX(
                            FlyoutPositioner.Place(in aRect, in popupSize, in container, e.Placement, isWindowed: workAreaPlaced),
                            e.AnchorOffsetX, in aRect);

                        // The first-measure question, asked of a popup that may escape (as before) or that could lease for
                        // its material (a frosted menu/CommandBar/card, constrained or not). Every other popup never
                        // enters: it stays in-window exactly as it always did, and the video hook is never asked.
                        if (canLease && !e.InWindowByFit && !e.WindowForMaterial && e.PopupWindowToken < 0 && !e.PopupWindowRefused
                            && (mayEscape || CarriesWindowMaterial(e)))
                        {
                            var inWindow = ApplyAnchorOffsetX(
                                FlyoutPositioner.Place(in aRect, in popupSize, in vpRect, e.Placement, isWindowed: false),
                                e.AnchorOffsetX, in aRect);
                            // Only a MEASURED popup can be judged: an unmeasured (0×0) one fits anywhere, and latching on
                            // that would keep a menu that does overflow in-window, clamped, for its whole life. Until it
                            // has a size it neither leases nor latches — it places in-window for that pass.
                            bool measured = popupSize.Width > 0f && popupSize.Height > 0f;
                            if (!measured)
                            {
                                wantWindowed = false;
                                place = inWindow;
                                SyncWindowedMenuBackdrop(scene, e);
                            }
                            else if (WantsMaterialWindow(svc, e, in inWindow)
                                     && (!mayEscape || !NeedsPopupWindow(
                                            ApplyAnchorOffsetX(
                                                FlyoutPositioner.Place(in aRect, in popupSize, ReachOf(in container, in vpRect), e.Placement, isWindowed: true),
                                                e.AnchorOffsetX, in aRect),
                                            in inWindow, parentWindowed: false)))
                            {
                                // Over a video (declared, inherited from a cascade, or a live surface under it) and it fits:
                                // lease for the material, placed with the in-window geometry. "Fits" is judged against
                                // everything the popup could reach (work area AND window): a borderless full-screen window
                                // covers the taskbar strip the work area leaves out, and the menu must not shy away from
                                // that strip only because it now has a window. A popup that may not escape (constrained, or
                                // a card) has no other placement to compare: its in-window rect is where the window goes,
                                // so it stays inside the root bounds. An escaping one that does NOT fit takes the escape
                                // lease below instead, whose window carries the same material. Latched like InWindowByFit;
                                // a refused lease below falls back to the in-window placement (the flat plate only when
                                // DECLARED, else the ordinary in-app acrylic: SyncWindowedMenuBackdrop).
                                e.WindowForMaterial = true;
                                wantWindowed = true;
                                place = inWindow;
                            }
                            else if (!mayEscape || !NeedsPopupWindow(in place, in inWindow, ParentIsWindowed(svc, e)))
                            {
                                // Fits, or may not escape at all: in-window for life. A constrained popup never reaches the
                                // escape (work-area) lease.
                                e.InWindowByFit = true;   // latched: decided once, never revisited mid-life
                                wantWindowed = false;
                                place = inWindow;
                                SyncWindowedMenuBackdrop(scene, e);
                            }
                        }

                        if (wantWindowed && e.PopupWindowToken < 0 && !e.PopupWindowRefused && !e.WantWindowedLogged)
                        {
                            e.WantWindowedLogged = true;
                            Diag.Line($"[overlay] wantWindowed chrome={e.Chrome}");
                        }
                        if (wantWindowed)
                        {
                            // Lease a platform popup window for this subtree (host records it into its own DrawList +
                            // swapchain; the subtree is skipped from the main-window record). -1 = the platform/device
                            // can't (WinUI's DoesPlatformSupportWindowedPopup == false) → constrained fallback.
                            //
                            // A refusal LATCHES. This block runs on every placement pass, i.e. every frame the popup is
                            // open, and the refusal is a property of the HOST — AppHost gates PopupWindowsEnabled off
                            // wholesale under the async render loop and when the device has no secondary swapchains —
                            // not of this popup's geometry, so it can never turn into a grant later in this entry's
                            // life. Without the latch every open popup buys one guaranteed-failing host call per frame
                            // for as long as it is up. The latch dies with the entry; a re-open re-asks once.
                            if (e.PopupWindowToken < 0 && !e.PopupWindowRefused)
                            {
                                e.PopupWindowToken = svc.Hooks!.OpenPopupWindow!(e.WrapperNode, WindowMaterialFor(e));
                                if (e.PopupWindowToken < 0) e.PopupWindowRefused = true;
                            }
                            if (e.PopupWindowToken >= 0)
                                // closedRatio drives the composition open-slide: menus 0.5, cascaded sub-menus 0.67
                                // (MenuFlyout_Partial.cpp:253 / MenuFlyoutSubItem_Partial.cpp:741); the CommandBar
                                // chrome passes 0 = NO slide (WinUI CommandBarFlyout opens with its own 83ms body
                                // fade only — OpeningOpacityStoryboard, CommandBarFlyout_themeresources.xaml:655-658), and
                                // so does a card leased for its material (its entrance is the engine-side fade). The
                                // composition acrylic rounds to the card's own radius (CardRadiusOf).
                                svc.Hooks!.SetPopupWindowBounds?.Invoke(e.PopupWindowToken, new RectF(place.X, place.Y, pRect.W, pRect.H), place.OpensUp,
                                    ClosedRatioFor(e), CardRadiusOf(e));
                            else
                                place = ApplyAnchorOffsetX(
                                    FlyoutPositioner.Place(in aRect, in popupSize, in vpRect, e.Placement, isWindowed: false),
                                    e.AnchorOffsetX, in aRect);
                            SyncWindowedMenuBackdrop(scene, e);
                        }

                        e.OpensUp = place.OpensUp;
                        e.CornerJoin = place.CornerJoin;
                        e.EffectivePlacement = place.Placement;
                        e.LastAnchorRect = aRect;   // baseline for the live-anchor follow (AfterAnimations)
                        e.LastViewport = vpRect;    // baseline for the follow's window-resize re-place
                        e.PlacementInfo.Value = new OverlayPlacementInfo(
                            aRect.X + aRect.W * 0.5f - place.X,
                            aRect.Y + aRect.H * 0.5f - place.Y,
                            pRect.W,
                            pRect.H,
                            place.OpensUp);
                        ref NodePaint wp = ref scene.Paint(e.WrapperNode);
                        wp.LocalTransform = Affine2D.Translation(place.X, place.Y);
                        scene.Mark(e.WrapperNode, NodeFlags.TransformDirty | NodeFlags.PaintDirty);
                        // Corner squaring where the popup abuts the anchor (ComboBox/dropdown attachment). The
                        // AutoSuggestBox SuggestionsContainer keeps OverlayCornerRadius on ALL corners
                        // (AutoSuggestBox_themeresources.xaml:283) — Static is excluded.
                        if (!e.SurfaceNode.IsNull && scene.IsLive(e.SurfaceNode)
                            && e.Chrome is PopupChrome.Flyout or PopupChrome.Dropdown)
                        {
                            scene.Paint(e.SurfaceNode).Corners = FlyoutSurface.CornersFor(e);
                            scene.Mark(e.SurfaceNode, NodeFlags.PaintDirty);
                        }
                    }
                }

                // REAL focus trap (PopupOptions.FocusTrap): push a dispatcher focus scope rooted at the popup subtree
                // so Tab/Shift+Tab CYCLE inside it (WinUI ContentDialog DialogShowing sets
                // BackgroundElement.TabFocusNavigation=Cycle, ContentDialog_themeresources.xaml:123), and move focus
                // to the first tab-stop inside (tab order — ContentDialog ranks its DefaultButton first via TabIndex).
                // Pushed once per entry after the subtree realizes; popped when the close starts (BeginClose).
                if (e.FocusTrap && !e.ScopePushed && e.Phase != OverlayPhase.Closing)
                {
                    e.ScopePushed = true;
                    // A Modal trap also scopes accelerators and access keys: the scrim blocks the pointer to the page behind,
                    // and Ctrl+T / Alt+Left / Alt+letter must not reach it either (a light-dismiss menu leaves them window-global).
                    if (e.DismissBehavior == DismissBehavior.Modal) hooks.PushModalFocusScope?.Invoke(e.WrapperNode);
                    else hooks.PushFocusScope?.Invoke(e.WrapperNode);
                    if (!e.PreserveFocusOnOpen)
                    {
                        var firstStop = hooks.FirstFocusableIn?.Invoke(e.WrapperNode) ?? NodeHandle.Null;
                        if (!firstStop.IsNull) hooks.FocusNode?.Invoke(firstStop, false);
                    }
                }

                if (e.SurfaceNode.IsNull || !scene.IsLive(e.SurfaceNode)) continue;
                if (e.Phase == OverlayPhase.Closing) { svc.SeedCloseIfNeeded(e); continue; }

                bool wasOpenSeeded = e.OpenSeeded;

                if (!e.OpenSeeded && e.Chrome == PopupChrome.TeachingTip && e.MeasuredW > 0f && e.MeasuredH > 0f)
                {
                    e.OpenSeeded = true;
                    e.Phase = OverlayPhase.Open;
                    // WinUI TeachingTip expand: scale Min(0.01, 20/Width) → 1 over 300ms cubic-bezier(0.1,0.9,0.2,1)
                    // (TeachingTip.cpp:1660-1664 expandAnimation keyframes; TeachingTip.h:234 m_expandAnimationDuration,
                    // :304-305 expand control points). The expand storyboard has NO opacity keyframes — the tip grows
                    // from a point at full opacity.
                    float sx = MathF.Min(0.01f, 20f / e.MeasuredW);
                    float sy = MathF.Min(0.01f, 20f / e.MeasuredH);
                    var ease = EasingSpec.CubicBezier(0.1f, 0.9f, 0.2f, 1.0f);
                    anim.Animate(e.SurfaceNode, AnimChannel.ScaleX, sx, 1f, 300f, ease);
                    anim.Animate(e.SurfaceNode, AnimChannel.ScaleY, sy, 1f, 300f, ease);
                }
                else if (!e.OpenSeeded && e.Chrome == PopupChrome.Modal)
                {
                    e.OpenSeeded = true;
                    e.Phase = OverlayPhase.Open;
                    if (!svc.ScrimNode.IsNull && scene.IsLive(svc.ScrimNode))
                    {
                        anim.Animate(svc.ScrimNode, AnimChannel.Opacity, 0f, 1f, OpacityMs, Easing.Linear);
                    }
                    anim.Animate(e.SurfaceNode, AnimChannel.ScaleX, 1.05f, 1f, OpenMs, Easing.FluentPopOpen);
                    anim.Animate(e.SurfaceNode, AnimChannel.ScaleY, 1.05f, 1f, OpenMs, Easing.FluentPopOpen);
                    anim.Animate(e.SurfaceNode, AnimChannel.Opacity, 0f, 1f, OpacityMs, Easing.Linear);
                }
                else if (!e.OpenSeeded && e.Chrome == PopupChrome.Raw)
                {
                    e.OpenSeeded = true;
                    e.Phase = OverlayPhase.Open;
                    // WinUI ToolTip: FadeInThemeAnimation only (the template's Opened state,
                    // ToolTip_themeresources.xaml:64-68) = TAS_FADEIN (WinTheme.cpp:165-169). OS PVL ground truth
                    // (uxtheme "Animations" dump, stock Windows 11): OPACITY 0→1, start=0, dur=167ms, linear.
                    // No clip reveal, no translate, no scale.
                    anim.Animate(e.SurfaceNode, AnimChannel.Opacity, 0f, 1f, OverlayServiceImpl.RawFadeMs, Easing.Linear);
                }
                else if (!e.OpenSeeded && e.Chrome == PopupChrome.Static)
                {
                    // A bare WinUI Popup (AutoSuggestBox SuggestionsPopup): no open transition — appears instantly.
                    e.OpenSeeded = true;
                    e.Phase = OverlayPhase.Open;
                }
                else if (!e.OpenSeeded && e.Chrome == PopupChrome.CommandBar)
                {
                    // WinUI CommandBarFlyout: the flyout kills the default popup transition
                    // (AreOpenCloseAnimationsEnabled(false), CommandBarFlyout.cpp:43-44) and the BODY plays its own
                    // OpeningOpacityStoryboard — LayoutRoot+OverflowPopup Opacity 0→1 over 83ms
                    // (CommandBarFlyout_themeresources.xaml:655-658; kind probe CommandBarFlyoutCommandBar.cpp:208-224).
                    // No slide, no clip reveal on open. The host seeds nothing; the composition chrome gets
                    // closedRatio 0 (no open slide) and the CommandBarFlyoutBody drives the 83ms fade itself.
                    e.OpenSeeded = true;
                    e.Phase = OverlayPhase.Open;
                }
                else if (!e.OpenSeeded && e.Chrome == PopupChrome.Popup && e.MeasuredH > 0f)
                {
                    e.OpenSeeded = true;
                    e.Phase = OverlayPhase.Open;
                    // WinUI Flyout/FlyoutPresenter/controlled Popup open = PopupThemeTransition
                    // (FlyoutBase_Partial.cpp:1968-1975) = TAS_SHOWPOPUP. The slide MAGNITUDE is
                    // FlyoutBase::g_entranceThemeOffset = 50px (cpp:68); its AXIS + SIGN come from the EFFECTIVE placement
                    // major side (SetTransitionParameters, cpp:2028-2051): Top +50 / Bottom −50 on Y, Left +50 / Right −50
                    // on X, Full = 0,0 (fade only, no slide). Stock-Windows TAS_SHOWPOPUP then settles translation over
                    // 367ms cubic-bezier(.1,.9,.2,1), while opacity holds at 0 for 83ms and fades to 1 over 83ms linear.
                    // A card leased for its material (WindowForMaterial) fades only: its frost is the WINDOW's composition
                    // acrylic, which stays put (closedRatio 0), and the window is cut to the card plus its shadow margins,
                    // so a 50px content slide would wipe in against a still frost, clipped at the window edge. CommandBar
                    // precedent: the frost appears in place, the body fades.
                    scene.Paint(e.SurfaceNode).Opacity = 0f;
                    scene.Mark(e.SurfaceNode, NodeFlags.PaintDirty);
                    if (e.PopupWindowToken < 0 && PopupEntranceSlide(e.EffectivePlacement, e.OpensUp) is { } slide)
                        anim.Animate(e.SurfaceNode, slide.Channel, slide.From, 0f, PopupTranslateMs, Easing.FluentDecelerate);
                    anim.Animate(e.SurfaceNode, AnimChannel.Opacity, 0f, 1f, OpacityMs, Easing.Linear, delayMs: PopupOpacityDelayMs);
                }
                else if (!e.OpenSeeded && e.Chrome == PopupChrome.Dropdown && e.MeasuredH > 0f)
                {
                    e.OpenSeeded = true;
                    e.Phase = OverlayPhase.Open;
                    // WinUI ComboBox dropdown open = SplitOpenThemeAnimation (generic.xaml:9047-9051): the clip
                    // grows from closedRatio 0.50 of the opened length (ThemeAnimations.cpp:599 closedRatio;
                    // cpp:680-681 ClipScaleY keyframes) over s_OpenDuration=250ms cubic-bezier(0,0,0,1)
                    // (SplitOpenThemeAnimation_Partial.h:16-17; cpp:602-603 easing). The popup itself does NOT fade
                    // (opacity pinned to 1, cpp:684) and the CONTENT does not translate — the ComboBox template sets
                    // only OffsetFromCenter/OpenedLength, so ContentTranslationOffset stays 0 (cpp:692-711 would
                    // animate TranslateY ±0 → 0). The visible window expands from the anchor-joined edge.
                    float fullH = e.MeasuredH;
                    float closedH = fullH * 0.50f;
                    if (e.SeamOffsetY is float seam)
                    {
                        // Seam form (the non-editable ComboBox carousel): the band is CENTRED ON THE SEAM (clip origin
                        // {0,0.5}, cpp:601; ClipTranslateY = OffsetFromCenter immediately, cpp:682) and grows BOTH
                        // ways. Initial ClipScaleY = closedRatio 0.50 — or the off-edge compensation
                        // pixelsOff/H·2 + 0.5 when |offset| > H·(1−0.5)/2 (cpp:655-668) ⇒ initial half-height
                        // max(0.25·H, |offset|); final ClipScaleY = (0.5 + |offset/H|)·2 (cpp:674) ⇒ final
                        // half-height H/2 + |offset| (the unclamped band always covers [0,H] at rest — the engine's
                        // node-local clip intersects the box, so over-shoot edges are free). Content TranslateY
                        // stays 0 and there is still no fade.
                        float c = fullH * 0.5f + seam;
                        float half0 = MathF.Max(0.25f * fullH, MathF.Abs(seam));
                        float halfF = fullH * 0.5f + MathF.Abs(seam);
                        anim.Animate(e.SurfaceNode, AnimChannel.ClipT, c - half0, c - halfF, OpenMs, Easing.FluentPopOpen);
                        anim.Animate(e.SurfaceNode, AnimChannel.ClipB, c + half0, c + halfF, OpenMs, Easing.FluentPopOpen);
                    }
                    else if (e.OpensUp)
                        anim.Animate(e.SurfaceNode, AnimChannel.ClipT, fullH - closedH, 0f, OpenMs, Easing.FluentPopOpen);
                    else
                        anim.Animate(e.SurfaceNode, AnimChannel.ClipB, closedH, fullH, OpenMs, Easing.FluentPopOpen);
                }
                else if (!e.OpenSeeded && e.MeasuredH > 0f)
                {
                    e.OpenSeeded = true;
                    e.Phase = OverlayPhase.Open;
                    float fullH = e.MeasuredH;
                    // Root menus unfold from 50% (MenuFlyout_Partial.cpp:253 closedRatioConstant 0.5); CASCADED
                    // MenuFlyoutSubItem popups (a parent entry in the chain) unfold from 67%
                    // (MenuFlyoutSubItem_Partial.cpp:741 closedRatioConstant 0.67).
                    float closedRatio = e.ParentId >= 0 ? 0.67f : ClosedRatio;
                    float slide = fullH * closedRatio;

                    // WINDOWED (OS-backed desktop-acrylic) popups: the whole presenter — acrylic + content + border —
                    // slides as ONE composition animation root (CompositionBackdrop.AnimateOpen — WinUI's windowed-popup
                    // model, popup-system-backdrop.md), and the popup HWND clips the overflow. So the engine must NOT also
                    // clip/translate the SurfaceNode here, or the content double-animates against the composition slide.
                    // IN-WINDOW popups have no composition root, so they DO drive the engine clip/translate (WinUI
                    // MenuPopupThemeTransition load, LayoutTransition_partial.cpp:441-506: a content TranslateY
                    // initialTranslateY = openedLength × ClosedRatio signed by direction → 0, plus a counter-translated
                    // node-local clip edge, over s_OpenDuration=250ms cubic-bezier(0,0,0,1), no presenter opacity fade).
                    if (e.PopupWindowToken < 0)
                    {
                        if (e.OpensUp)
                        {
                            // placement Top -> AnimationDirection_Bottom: TranslateY=+slide, ClipTranslateY=-slide → 0.
                            anim.Animate(e.SurfaceNode, AnimChannel.TranslateY, slide, 0f, OpenMs, Easing.FluentPopOpen);
                            anim.Animate(e.SurfaceNode, AnimChannel.ClipB, fullH - slide, fullH, OpenMs, Easing.FluentPopOpen);
                        }
                        else
                        {
                            // placement Bottom -> AnimationDirection_Top: TranslateY=-slide, ClipTranslateY=+slide → 0.
                            anim.Animate(e.SurfaceNode, AnimChannel.TranslateY, -slide, 0f, OpenMs, Easing.FluentPopOpen);
                            anim.Animate(e.SurfaceNode, AnimChannel.ClipT, slide, 0f, OpenMs, Easing.FluentPopOpen);
                        }
                    }

                    // Presenter-plate stretch — the second half of MenuPopupThemeTransition's load storyboard
                    // (LayoutTransition_partial.cpp:497-503): "MenuFlyoutPresenterBorder" animates ScaleY (1 − ClosedRatio)
                    // → 1 over s_OpenDuration=250ms cubic-bezier(0,0,0,1), pivoted at CenterY = openedLength for
                    // AnimationDirection_Top (the BOTTOM edge for a DOWNWARD-opening menu), top (CenterY 0) for upward.
                    // This runs for BOTH paths: the plate is engine-drawn into the popup swapchain, so for a windowed
                    // popup its ScaleY rides the same composition slide — the border ring stretches in like WinUI.
                    if (!e.PlateNode.IsNull && scene.IsLive(e.PlateNode))
                    {
                        ref NodePaint platePaint = ref scene.Paint(e.PlateNode);
                        platePaint.OriginY = e.OpensUp ? 0f : 1f;
                        scene.Mark(e.PlateNode, NodeFlags.TransformDirty | NodeFlags.PaintDirty);
                        anim.Animate(e.PlateNode, AnimChannel.ScaleY, 1f - closedRatio, 1f, OpenMs, Easing.FluentPopOpen);
                    }
                }

                // media.flyout.open — FIRST PAINT budget. The open seed fires on the first frame the popup has a real
                // measure, inside the layout effect that runs immediately before this frame is recorded and presented,
                // so it is the closest UI-thread proxy for "the user sees the menu". 100 ms is Nielsen's limit for an
                // interaction that still feels instantaneous; past it a menu reads as laggy no matter how smooth its
                // unfold then is. Compile-fenced by RenderBudget.CompiledIn (DEBUG / FLUENTGPU_DIAG) and runtime-gated
                // by the tripwire's own switch — nothing here survives into a shipping AOT build.
                if (!wasOpenSeeded && e.OpenSeeded)
                    FluentGpu.Hosting.RenderBudget.Probe("media.flyout.open", e.OpenRequestTicks, 100.0);
            }
        }, DepKey.From(HashCode.Combine(ver, vp.Width, vp.Height)));

        // Keep the layer structure index-stable so the reconciler never rebuilds a popup mid-animation: Child is always
        // index 0; while any entry exists the scrim sits at index 1 (its interactivity toggles with AnyOpen, but it stays
        // present during a close fade); popups follow; the close driver is appended last (so it never shifts a popup).
        var layers = new List<Element> { Child };
        if (svc.Entries.Count > 0)
        {
            bool modal = svc.AnyModal;
            bool modalVisual = svc.AnyModalVisual;
            bool lightDismiss = svc.TopCanLightDismiss;
            ColorF scrimFill = modalVisual ? Tok.FillSmoke : ColorF.Transparent;
            layers.Add(new BoxEl
            {
                Grow = 1,
                MinWidth = 0f,
                MinHeight = 0f,
                Fill = scrimFill,
                HoverFill = scrimFill,
                PressedFill = scrimFill,
                Opacity = 1f,
                OnRealized = h => svc.ScrimNode = h,
                HitTestVisible = svc.AnyInputBlocking,
                TabStop = false,   // WinUI: the light-dismiss layer is never a tab stop (focus restore depends on it)
                // Outside-press dismiss lives ENTIRELY on this scrim node (a Controls/OverlayHost concern reached through the
                // dispatcher's hit-test → click/press delegates — there is no in-dispatcher overlay registry; input-a11y §4).
                // The full-bleed scrim is the topmost hit-test target while a popup is open, so the press lands on IT, never
                // the content beneath. WinUI closes on the POINTER DOWN, not the click: ShouldEventCloseFlyout returns true
                // solely for XCP_POINTERDOWN (PointerInputProcessor.cpp:1028-1033) — so a light-dismiss scrim closes the top
                // overlay in OnPointerDown (mouse press and touch down both route here), and the eventual release/click is
                // consumed by the no-op OnClick (no click-through — WinUI CPopupRoot::OnPointerPressed sets
                // Handled = didCloseAPopup, popup.cpp:5206). A modal scrim's OnPointerDown is a no-op that simply eats the
                // press (modal blocks the gesture). Right-button presses never reach OnPointerDown (the dispatcher tracks
                // them for context only), so the outside-right-click path below stays release-timed.
                OnClick = svc.AnyInputBlocking ? () => { } : null,
                OnPointerDown = svc.AnyInputBlocking
                    ? (lightDismiss ? _ => svc.CloseTopInputBlocking(OverlayCloseCause.LightDismiss) : _ => { })
                    : null,
                // A full-bleed scrim is not a Scrollable ancestor of the list it covers. Containing-scroller fallback
                // would otherwise wheel the page under an open menu. Consume the wheel here (WinUI: the light-dismiss
                // layer eats PointerWheelChanged without dismissing). Modal eats it the same way.
                OnPointerWheel = svc.AnyInputBlocking ? static e => e.Handled = true : null,
                // That handler only runs for a wheel that lands ON the scrim. Over the open popup itself the hit chain is
                // plate → surface → overlay stack (the scrim is a sibling, never an ancestor), and a touchpad pan never
                // asks element handlers at all. Both then fell to InputDispatcher's containing-scroller scan, which still
                // found the page list laid out beneath in Child and scrolled it under the menu. Opaque to that scan, the
                // scrim discards everything behind it; a scroller INSIDE a popup is a later sibling and is still found.
                // See Element.BlocksBackgroundScroll.
                BlocksBackgroundScroll = svc.AnyInputBlocking,
                // Right-click on the light-dismiss scrim = WinUI outside-right-click: close the top overlay AND re-fire
                // the context request at the same point so the node underneath opens its own menu in ONE gesture. The
                // scrim is full-bleed at origin, so args.Position (scrim-local) IS the window-DIP point. CloseTop first
                // (BeginClose synchronously unmarks the scrim's HitTestVisible when no non-closing entry remains) so
                // RedispatchContextAt hit-tests THROUGH the dying scrim. A modal scrim has no context handler (it eats
                // the press via OnPointerDown). Empty area under the point ⇒ dismiss only (no ContextBit found there).
                OnContextRequested = lightDismiss
                    ? args => { svc.CloseTopInputBlocking(OverlayCloseCause.LightDismiss); hooks.RedispatchContextAt?.Invoke(args.Position); }
                    : null,
            });
            foreach (var e in svc.Entries)
                layers.Add(Positioned(e) with { Key = "overlay:" + e.Id });
        }

        // The overlay stack FILLS the window via Grow + the parent's cross-stretch cascade. Do NOT pin Width/Height to a
        // vp literal here: this ZStack's size is mirrored up to the scene root (MirrorParticipation, Reconciler.cs:385-393)
        // at MOUNT, through the app shell (WaveeShell) which builds its frame ONCE and never re-renders on resize. A pinned
        // vp literal is therefore captured at the launch size and goes STALE on every later resize — FlexLayout.Run(root,
        // window) then reads the stale root li.Height (FlexLayout.cs:39-40) and lays the whole app out at the PRE-resize
        // size (player bar off-screen, sidebar/content clipped). Leaving the size indefinite (NaN) keeps the root tracking
        // the live window each frame. A tall popup still overflows freely, but only because both stacks also SHRINK: a
        // ZStack measures to its tallest layer, and the transparent provider anchors above it (Overlay.Service, the app's
        // theme providers) lay their one child out as a flex line whose base is that measure. With the default Shrink 0
        // an open popup taller than the window (a menu that escapes a small window into a popup HWND: the mini player's)
        // grew the whole stack, the app's content with it, to the popup's height: everything laid out against the window's
        // foot (a card's seek and transport rows) went off-screen while the menu was open. Shrink 1 hands the window's size
        // back down (no min: the stack is never smaller than the window, only never larger). Reproduced + guarded by the
        // real-Win32 resize harness; do not re-add the pin.
        // Toast lane (WS3 P6): auto-mount one top-Z, hit-test-transparent toast lane above the popup stack, always
        // present (index-stable, so opening/closing a popup never remounts it) and registering itself as the
        // process-default for the static Toast API. Dormant (an inert full-bleed pass-through) when no toasts are live.
        var inner = Ui.ZStack(layers.ToArray()) with { Grow = 1, Shrink = 1 };
        bool isPrimary = IsPrimaryToastHost;
        return Ctx.Provide(Overlay.Service, (IOverlayService)svc,
            Ui.ZStack(inner, Embed.Comp(() => new ToastHost { RegisterAsDefault = isPrimary })) with { Grow = 1, Shrink = 1 });
    }

    /// <summary>Cascading-menu overlap (CascadingMenuHelper.cpp:678 — sub-menu lands at owner edge − 4): nudge the
    /// placed popup on X, MIRRORED when the positioner flipped it to the anchor's LEFT side so the overlap still
    /// points back onto the owner.</summary>
    internal static PopupPlacementResult ApplyAnchorOffsetX(PopupPlacementResult place, float offsetX, in RectF anchor)
    {
        if (offsetX == 0f) return place;
        bool leftOfAnchor = place.X + place.MeasuredW <= anchor.X + 0.5f;
        return place with { X = place.X + (leftOfAnchor ? -offsetX : offsetX) };
    }

    /// <summary>The PopupThemeTransition entrance slide (channel + start offset) for the EFFECTIVE placement, mirroring
    /// WinUI <c>FlyoutBase::SetTransitionParameters</c> (FlyoutBase_Partial.cpp:2028-2051) applied to
    /// <c>g_entranceThemeOffset = 50</c> (cpp:68): Top → +50 / Bottom → −50 on <see cref="AnimChannel.TranslateY"/>
    /// (sign via <paramref name="opensUp"/>), Left → +50 / Right → −50 on <see cref="AnimChannel.TranslateX"/>, and
    /// <see cref="FlyoutPlacement.Full"/> → <c>null</c> (FromH=FromV=0 ⇒ fade only, no slide).</summary>
    internal static (AnimChannel Channel, float From)? PopupEntranceSlide(FlyoutPlacement effective, bool opensUp)
        => effective switch
        {
            FlyoutPlacement.Left or FlyoutPlacement.LeftEdgeAlignedTop or FlyoutPlacement.LeftEdgeAlignedBottom
                => (AnimChannel.TranslateX, 50f),
            FlyoutPlacement.Right or FlyoutPlacement.RightEdgeAlignedTop or FlyoutPlacement.RightEdgeAlignedBottom
                => (AnimChannel.TranslateX, -50f),
            FlyoutPlacement.Full => null,
            _ => (AnimChannel.TranslateY, opensUp ? 50f : -50f),
        };

    static BoxEl Positioned(OverlayEntry e) => e.Chrome == PopupChrome.Modal ? PositionedModal(e) : PositionedAnchored(e);

    // An input-blocking entry's surface owns the presses inside its bounds (FlyoutSurface.OnPressInside); a caller-owned
    // one (ToolTip, DismissBehavior.None) owns none. The service is the entry's own (OverlayEntry.Service).
    static Action<Point2>? PressInsideFor(OverlayEntry e)
        => e.DismissBehavior == DismissBehavior.None || e.Service is not { } svc ? null : _ => svc.PressInside(e);

    // BOTH positioning hosts are full-bleed layers above the scrim and the page: they must gate their SUBTREE with
    // HitTestVisible (a closing popup goes inert) but must never take a hit THEMSELVES (HitTestPassThrough = self
    // yields, children keep). A handler-less full-bleed wrapper is invisible to the interaction-gated Hit walk, but
    // HitTestAny (the wheel's scroll-target resolve) is background-gated — without the pass-through, ANY open
    // popup/tooltip made the wrapper the window-wide deepest hit, whose ancestor chain has no scroller: wheel
    // scrolling died everywhere while a mere tooltip was showing, and outside-input probing above the scrim landed
    // on the wrapper instead of the surface beneath. A tooltip must NEVER block input (its bubble is already
    // hit-test-invisible); this keeps the promise at the host layer too.
    static BoxEl PositionedModal(OverlayEntry e) => new BoxEl
    {
        Width = float.NaN,
        Height = float.NaN,
        Grow = 1,
        HitTestVisible = e.Phase != OverlayPhase.Closing,
        HitTestPassThrough = true,
        Direction = 1,
        AlignItems = FlexAlign.Center,
        Justify = FlexJustify.Center,
        OnRealized = h => e.WrapperNode = h,
        Children =
        [
            Embed.Comp(() => new FlyoutSurface
            {
                Body = e.Content,
                Chrome = e.Chrome,
                Plate = e.Plate,
                OnPressInside = PressInsideFor(e),
                OnSurface = h => e.SurfaceNode = h,
                OnPlateStyle = p => e.PlateStyle = p,
            }),
        ],
    };

    // A full-bleed positioning host so the popup lays out at its own (0,0); the layout effect translates the wrapper.
    static BoxEl PositionedAnchored(OverlayEntry e) => new BoxEl
    {
        Grow = 1,
        HitTestVisible = e.Phase != OverlayPhase.Closing,
        HitTestPassThrough = true,
        Direction = 1,
        AlignItems = FlexAlign.Start,
        Justify = FlexJustify.Start,
        Children =
        [
            new BoxEl
            {
                Direction = 1,
                AlignSelf = FlexAlign.Start,
                OnRealized = h => e.WrapperNode = h,
                // The translated positioning box sits exactly over the popup rect; it too must yield self (its
                // CONTENT — the FlyoutSurface plate — is the real hit surface) so a hit-test-invisible tooltip
                // bubble lets wheel/clicks fall through to the page beneath it.
                HitTestPassThrough = true,
                Children =
                [
                    Embed.Comp(() => new FlyoutSurface
                    {
                        Body = () => Ctx.Provide(Overlay.Placement, e.PlacementInfo, e.Content()),
                        Chrome = e.Chrome,
                        Plate = e.Plate,
                        OnPressInside = PressInsideFor(e),
                        OnSurface = h => e.SurfaceNode = h,
                        OnPlateStyle = p => e.PlateStyle = p,
                        OnPlate = h => e.PlateNode = h,
                    }),
                ],
            },
        ],
    };
}

/// <summary>WinUI MenuFlyoutPresenter surface. MENU chrome (<see cref="PopupChrome.Flyout"/>) is a two-layer split —
/// a transparent ZStack SURFACE that owns the open/close channels (translate + the authored rounded clip + the close
/// fade) over a stretch PLATE (acrylic + 1px flyout stroke + elevation shadow = the WinUI MenuFlyoutPresenterBorder
/// the open ScaleY-stretches) and an items layer. Non-menu chromes stay a single frosted card whose ClipToBounds
/// clips the content to both the rounded corners and the revealing window.</summary>
internal sealed class FlyoutSurface : Component
{
    public Func<Element> Body = static () => new BoxEl();
    public PopupChrome Chrome = PopupChrome.Flyout;
    /// <summary>The caller's card (<see cref="PopupOptions.Plate"/>); null = <see cref="PlateFor"/> the chrome.</summary>
    public PopupPlate? Plate;
    public Action<NodeHandle>? OnSurface;
    /// <summary>Menu chrome only: the stretch PLATE (acrylic + 1px flyout stroke + elevation shadow) — the engine's
    /// WinUI <c>MenuFlyoutPresenterBorder</c>, whose ScaleY the host animates during the open unfold.</summary>
    public Action<NodeHandle>? OnPlate;
    /// <summary>Reports the <see cref="PopupPlate"/> this render built the card from (frosted chromes only), so the host's
    /// per-frame backdrop sync and its corner squaring read the same card without resolving the style table every frame.</summary>
    public Action<PopupPlate>? OnPlateStyle;
    /// <summary>Set for an input-blocking entry (light-dismiss or modal): a press that lands inside this popup's bounds and
    /// that nothing inside it takes. See <see cref="OwnPresses"/>.</summary>
    public Action<Point2>? OnPressInside;

    /// <summary>WinUI light dismiss is a question of BOUNDS: the light-dismiss layer only receives a press the popup's
    /// visual tree did not hit-test, and a presenter with a background hit-tests across its whole card
    /// (CPopupRoot::OnPointerPressed closes only for a press the popup did not take). The engine's click walk is
    /// INTERACTION-gated instead (InputDispatcher.Hit: a handler-less box is no hit target), so a press on a popup's
    /// padding, a section header, a gap between rows, a caption or a disabled row found nothing inside the popup and fell
    /// through to the full-bleed light-dismiss scrim beneath it, which closed the flyout. The surface therefore takes the
    /// press itself wherever no row inside it does (a pointer handler makes it a hit target; it is never auto-tinted, see
    /// SceneRecorder.AutoTints) and never moves focus off the row the keyboard is on (AllowFocusOnInteraction = false).
    /// The popup stays; a popup opened ABOVE it (its cascade, a dropdown opened from it) is outside that press and light
    /// dismisses exactly as the scrim used to (<see cref="OverlayServiceImpl.PressInside"/>). A caller-owned entry (a
    /// ToolTip, DismissBehavior.None) keeps the pass-through: it never swallows input meant for the page beneath it.</summary>
    BoxEl OwnPresses(BoxEl surface) => OnPressInside is { } pressInside
        ? surface with { HitTestPassThrough = false, OnPointerDown = pressInside, AllowFocusOnInteraction = false }
        : surface;

    /// <summary>The corners of a card of radius <paramref name="radius"/> whose <paramref name="join"/> edge abuts its anchor.</summary>
    public static CornerRadius4 CornersFor(CornerJoin join, float radius) => join switch
    {
        CornerJoin.Top => new CornerRadius4(0f, 0f, radius, radius),
        CornerJoin.Bottom => new CornerRadius4(radius, radius, 0f, 0f),
        _ => CornerRadius4.All(radius),
    };

    /// <summary>The corners for an entry's last rendered card (OverlayCornerRadius until its surface has rendered once).</summary>
    internal static CornerRadius4 CornersFor(OverlayEntry e) => CornersFor(e.CornerJoin, e.PlateStyle?.Radius ?? Radii.Overlay);

    /// <summary>The card a frosted <paramref name="chrome"/> draws, resolved now (at render): the menu plate from
    /// <see cref="MenuFlyout.Style.Plate"/>, the dropdown plate from <see cref="ComboBox.Style.DropdownPlate"/>, a generic
    /// <see cref="PopupChrome.Popup"/> flyout's from <see cref="ControlStyles.PopupPlateStyle"/> (no presenter padding: its content brings the
    /// 16,15,16,17 card), the stock card otherwise.</summary>
    internal static PopupPlate PlateFor(PopupChrome chrome) => chrome switch
    {
        PopupChrome.Flyout => MenuFlyout.DefaultStyle.Plate,
        PopupChrome.Dropdown => ComboBox.DefaultStyle.DropdownPlate,
        PopupChrome.Popup => ControlStyles.Resolve(ControlStyles.PopupPlateStyle, PopupPlate.FluentPopup),
        _ => PopupPlate.Fluent(),
    };

    public override Element Render()
    {
        if (Chrome == PopupChrome.Raw || Chrome == PopupChrome.Modal || Chrome == PopupChrome.TeachingTip)
        {
            bool modal = Chrome == PopupChrome.Modal;
            return OwnPresses(new BoxEl
            {
                Direction = 1,
                AlignSelf = modal ? FlexAlign.Center : FlexAlign.Start,
                AlignItems = modal ? FlexAlign.Center : FlexAlign.Stretch,
                Fill = ColorF.Transparent,
                ClipToBounds = true,
                TransformOriginX = 0.5f,
                TransformOriginY = 0.5f,
                OnRealized = h => OnSurface?.Invoke(h),
                // A chrome-less surface is just a transform/clip host — the BODY decides what hit-tests. Without
                // this, HitTestAny (wheel scroll-target resolve) treated this transparent box as the deepest hit
                // over the popup rect, so a hit-test-invisible tooltip bubble still swallowed wheel under it.
                // Menu/Flyout chrome (below) keeps its opaque plate as a real hit surface — WinUI parity.
                HitTestPassThrough = true,
                // Modal only (a ContentDialog card): this surface is a Z-STACK SIBLING of the page it visually
                // covers, not an ancestor, so the page's own scroller is invisible to it — without this, wheeling
                // over the dialog's plain (non-scrollable) message text fell through to InputDispatcher's blind
                // containing-scroller scan and scrolled the page underneath. See Element.BlocksBackgroundScroll.
                // A dialog WITH scrollable Content is unaffected — that inner scroller is a descendant, found first.
                BlocksBackgroundScroll = modal,
                Children = [Body()],
            });
        }

        // The frosted popup card. Every WinUI transient surface carries the ONE default acrylic recipe
        // (Tok.AcrylicFlyout — AcrylicInAppFillColorDefaultBrush / the DesktopAcrylic default backdrop,
        // AcrylicBrush_themeresources.xaml; see Tokens.cs for the per-theme values):
        //   MenuFlyoutPresenter — transparent background + SystemBackdrop = AcrylicBackgroundFillColorDefaultBackdrop
        //     (MenuFlyout_themeresources.xaml:40/202 background + :264+271 backdrop), padding 0,2,0,2
        //     (MenuFlyoutPresenterThemePadding).
        //   ComboBox PopupBorder — Background = ComboBoxDropDownBackground = AcrylicInAppFillColorDefaultBrush
        //     (ComboBox_themeresources.xaml:63 dark / :273 light), border SystemControlTransientBorderBrush,
        //     PopupBorder padding 0 (ComboBoxDropdownBorderPadding, generic.xaml:126) — the 0,4 content inset is
        //     2px here + 2px in the ComboBox column (see ComboBox.cs).
        //   AutoSuggestBox SuggestionsContainer — Background = AcrylicBackgroundFillColorDefaultBrush
        //     (AutoSuggestBox_themeresources.xaml:5 dark / :17 light), Padding = AutoSuggestListMargin 0,2,0,2
        //     (generic.xaml:119), CornerRadius = OverlayCornerRadius on ALL corners (:283).
        //   FlyoutPresenter — Background = FlyoutPresenterBackground = AcrylicInAppFillColorDefaultBrush
        //     (FlyoutPresenter_themeresources.xaml:5 dark / :15 light); NO presenter padding here — the
        //     FlyoutContentPadding 16,15,16,17 card is supplied by the flyout content (GenericFlyout.cs).

        if (Chrome == PopupChrome.Flyout)
        {
            // MENU presenter (WinUI MenuFlyoutPresenter, generic.xaml:23796-23812): the root Grid carries the
            // background and translates+clips WITH the items, while a CHILDLESS sibling ring
            // ("MenuFlyoutPresenterBorder", generic.xaml:23810) is the part MenuPopupThemeTransition stretches
            // (ScaleY (1−ClosedRatio)→1, LayoutTransition_partial.cpp:497-503). Engine mapping: the SURFACE is a
            // transparent ZStack that owns the open/close channels (TranslateY + the authored rounded ClipRect +
            // the close fade; Corners = the rounded-clip radius — no ClipToBounds at rest, so the shadow halo
            // survives), and the PLATE under the items carries the visible chrome (acrylic + 1px flyout stroke +
            // elevation shadow) and receives the plate ScaleY — the frosted card, ring AND shadow always frame
            // exactly the revealed band. This also keeps the un-scissored acrylic composite and the pre-clip shadow
            // (SceneRecorder draws shadows BEFORE the node's own clip) INSIDE the reveal: the old single-card
            // surface painted both over the anchor for the first 250ms of the unfold (the SplitButton/DropDownButton
            // "menu overlaps the button" mid-open artifact).
            var menuPlate = Plate ?? PlateFor(Chrome);
            OnPlateStyle?.Invoke(menuPlate);
            return OwnPresses(new BoxEl
            {
                ZStack = true,
                AlignSelf = FlexAlign.Start,
                Fill = ColorF.Transparent,
                Corners = CornerRadius4.All(menuPlate.Radius),
                OnRealized = h => OnSurface?.Invoke(h),
                Children =
                [
                    new BoxEl   // the plate — fills the stack (ZStack child without explicit size)
                    {
                        // Fill is the acrylic's FALLBACK, not Transparent. The plate's visible body is the engine
                        // acrylic LAYER, and a layer is a DrawOp.PushLayer that the D3D12 backend honours only on the
                        // device's PRIMARY swapchain (the retained-tile composite; a secondary target replays its
                        // stream directly and paints an acrylic's fallback flat). Any
                        // host that is NOT the first window — a detached child window, e.g. the video pop-out — is
                        // therefore secondary, its PushLayer is silently skipped, and a Transparent-filled plate
                        // rendered as nothing but its 1px border, its shadow and the item text: a menu of floating
                        // text over whatever was behind it. The fallback keeps the surface solid wherever the layer
                        // path does not run, and is invisible where it does (the acrylic composite is opaque inside
                        // the plate). Same pairing as ScrollBar's track — see ScrollBar.cs.
                        // The card itself is the theme's (MenuFlyout.Style.Plate; the stock plate is the WinUI recipe).
                        Fill = menuPlate.Fill,
                        Acrylic = menuPlate.Acrylic,
                        BorderColor = menuPlate.Border,
                        BorderWidth = menuPlate.BorderWidth,
                        Corners = CornerRadius4.All(menuPlate.Radius),
                        Shadow = menuPlate.Shadow,
                        OnRealized = h => OnPlate?.Invoke(h),
                    },
                    new BoxEl   // the items layer — sizes the stack; rides the surface translate
                    {
                        Direction = 1,
                        Padding = menuPlate.Padding,   // MenuFlyoutPresenterThemePadding 0,2,0,2 by default
                        Children = [Body()],
                    },
                ],
            });
        }

        // The stock card pads 0,2,0,2 for every frosted chrome but the generic Popup flyout (see PlateFor).
        var plate = Plate ?? PlateFor(Chrome);
        OnPlateStyle?.Invoke(plate);
        return OwnPresses(new BoxEl
    {
        Direction = 1,
        AlignSelf = FlexAlign.Start,
        // See the plate above: a PushLayer acrylic is dropped on a non-primary swapchain, so a Transparent fill
        // leaves this card as border + shadow + text in any detached child window. The fallback is the surface.
        Fill = plate.Fill,
        Acrylic = plate.Acrylic,
        BorderColor = plate.Border,
        BorderWidth = plate.BorderWidth,
        Corners = CornerRadius4.All(plate.Radius),
        Shadow = plate.Shadow,
        ClipToBounds = true,
        Padding = plate.Padding,

        OnRealized = h => OnSurface?.Invoke(h),
        Children = [Body()],
    });
    }
}
