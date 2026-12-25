using System.Globalization;
using System.Text;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace FrameFlux.AwAUI;

/// <summary>
/// Declarative cross-platform FrameFlux media player component for AwAUI.
/// Usable both from <c>.awaui</c> templates and pure C# component trees, combining
/// <see cref="GpuViewport"/> (zero-copy GPU composition and software fallback) with
/// <see cref="NativeViewHost"/> (optional native surface) and arbitrary composited overlays.
/// </summary>
public sealed class MediaView : Component
{
    private MediaViewController? _ownedController;
    private MediaViewController? _boundController;
    private readonly Ref<Element> _containerRef = new();
    private readonly Ref<Element> _overlayContainerRef = new();
    private bool _viewAttached;
    private bool _hasExplicitSource;
    private bool _hasExplicitPlayerFactory;
    private MediaSource? _source;
    private IMediaPlayerFactory? _playerFactory;

    // ------------------------------------------------------------ Layout & accessibility props

    public string? Id { get; set; }

    public ClassValue Class { get; set; }

    public StyleValue Style { get; set; }

    public float? Width { get; set; }

    public float? Height { get; set; }

    public string? Background { get; set; }

    public Role Role { get; set; }

    public string? AriaLabel { get; set; }

    public int? TabIndex { get; set; }

    public bool SuppressNativeView { get; set; }

    /// <summary>
    /// Optional composited UI overlay rendered above the video surface.
    /// </summary>
    public Node? Overlay { get; set; }

    // ------------------------------------------------------------ Media & controller props

    /// <summary>
    /// Optional external imperative/reactive controller. When omitted, the component creates
    /// and disposes an internal controller automatically.
    /// </summary>
    public MediaViewController? Controller { get; set; }

    public MediaSource? Source
    {
        get => _source;
        set
        {
            _source = value;
            _hasExplicitSource = true;
        }
    }

    public MediaOpenOptions? OpenOptions { get; set; }

    public MediaVideoPresentationMode? PresentationMode { get; set; }

    public IMediaPlayerFactory? PlayerFactory
    {
        get => _playerFactory;
        set
        {
            _playerFactory = value;
            _hasExplicitPlayerFactory = true;
        }
    }

    public bool? AutoPlay { get; set; }

    public bool? KeepPlaybackAlive { get; set; }

    public double? Volume { get; set; }

    public bool? IsMuted { get; set; }

    public double? PlaybackRate { get; set; }

    public bool? IsLooping { get; set; }

    public MediaVideoRotation? VideoRotation { get; set; }

    public bool? IsMirrored { get; set; }

    public MediaVideoStretch? Stretch { get; set; }

    // ------------------------------------------------------------ Event callback props

    public Action<MediaPlaybackStateChangedEventArgs>? OnPlaybackStateChanged { get; set; }

    public Action? OnFirstFramePresented { get; set; }

    public Action? OnPlaybackCompleted { get; set; }

    public Action<MediaPlaybackErrorEventArgs>? OnPlaybackError { get; set; }

    public Action<MediaVideoFrame>? OnFrameReceived { get; set; }

    /// <summary>
    /// Returns the active controller (either externally provided or internally owned).
    /// </summary>
    public MediaViewController EffectiveController => EnsureBoundController();

    protected override Node Build()
    {
        var controller = EnsureBoundController();

        // Subscribe to coordinator visual changes (native mode switch, native handle, rotation/mirror).
        _ = controller.VisualRevision;

        var usesNativeSurface = controller.UsesNativeSurface;
        var usesNativeOverlayHost = controller.UsesNativeOverlayHost;
        var usesInlineNativeOverlay = controller.UsesInlineNativeOverlay;
        var effectiveStretch = Stretch ?? controller.Stretch;
        var rotation = controller.EffectiveRotationDegrees;
        var mirrored = controller.EffectiveIsMirrored;

        var containerStyle = BuildContainerStyle();
        var rootClass = Class.IsEmpty
            ? (ClassValue)"ff-media-view"
            : new ClassValue($"ff-media-view {Class.Text}");

        var children = new NodeList();

        var gpuViewport = new GpuViewport
        {
            Class = "ff-media-view-gpu",
            Style = BuildGpuViewportStyle(effectiveStretch, rotation, mirrored, hidden: usesNativeSurface),
            Sampling = ImageSampling.Linear,
            OnInteropReady = args => controller.HandleGpuInteropReady(args, Root),
            OnViewportResize = controller.HandleViewportResize,
            OnResourcesInvalidated = controller.HandleGpuResourcesInvalidated,
            OnContextLost = controller.HandleGpuContextLost
        };
        children.Add(gpuViewport);

        if (Overlay is { } inlineOverlay && usesInlineNativeOverlay)
        {
            children.Add(new Div
            {
                Ref = _overlayContainerRef,
                Class = "ff-media-view-overlay ff-media-view-overlay-inline",
                Style = "position: absolute; inset: 0; width: 100%; height: 100%; z-index: 0; isolation: isolate; background: transparent; pointer-events: none;",
                Children = [inlineOverlay]
            });
        }

        if (usesNativeSurface)
        {
            var nativeHost = new NativeViewHost
            {
                Class = "ff-media-view-native",
                Style = usesInlineNativeOverlay
                    ? "position: absolute; inset: 0; width: 100%; height: 100%; pointer-events: none;"
                    : "position: absolute; inset: 0; width: 100%; height: 100%;",
                Handle = controller.NativeHandle,
                SuppressNativeView = SuppressNativeView,
                OnHostChanged = (element, host) => controller.HandleNativeHostChanged(element, host, Root),
                OnOverlayOcclusionChanged = controller.HandleNativeOverlayOcclusionChanged
            };
            children.Add(nativeHost);
        }

        if (Overlay is { } overlay && !usesNativeOverlayHost && !usesInlineNativeOverlay)
        {
            children.Add(new Div
            {
                Class = "ff-media-view-overlay",
                Style = "position: absolute; inset: 0; width: 100%; height: 100%;",
                Children = [overlay]
            });
        }

        // Sync declarative props in the commit phase via UseEffect so Build() never writes State<T>.
        UseEffect(() =>
        {
            if (IsMounted)
            {
                SyncDeclarativeProps(EnsureBoundController());
            }

            return null;
        },
        [
            Controller,
            _source,
            _hasExplicitSource,
            OpenOptions,
            PresentationMode,
            _playerFactory,
            _hasExplicitPlayerFactory,
            AutoPlay,
            KeepPlaybackAlive,
            Volume,
            IsMuted,
            PlaybackRate,
            IsLooping,
            VideoRotation,
            IsMirrored,
            Stretch,
            Overlay,
            usesInlineNativeOverlay
        ]);

        return new Div
        {
            Id = Id,
            Class = rootClass,
            Style = containerStyle,
            Role = Role,
            AriaLabel = AriaLabel,
            TabIndex = TabIndex,
            Ref = _containerRef,
            Children = children
        };
    }

    protected override void OnMount()
    {
        _viewAttached = true;
        var controller = EnsureBoundController();
        SyncDeclarativeProps(controller);
        controller.AttachView(Root, _containerRef.Current, _overlayContainerRef.Current, Overlay);
    }

    protected override void OnUnmount()
    {
        _viewAttached = false;
        var bound = _boundController;
        UnbindController();
        bound?.DetachView();

        var owned = _ownedController;
        _ownedController = null;
        if (owned is not null)
        {
            _ = owned.DisposeAsync();
        }
    }

    protected override bool CanAdoptProps(Component other) => other is MediaView;

    protected override bool PropsEqual(Component other)
    {
        if (other is not MediaView o)
        {
            return false;
        }

        return string.Equals(Id, o.Id, StringComparison.Ordinal)
            && Class.Equals(o.Class)
            && Style.Equals(o.Style)
            && Width == o.Width
            && Height == o.Height
            && string.Equals(Background, o.Background, StringComparison.Ordinal)
            && Role == o.Role
            && string.Equals(AriaLabel, o.AriaLabel, StringComparison.Ordinal)
            && TabIndex == o.TabIndex
            && SuppressNativeView == o.SuppressNativeView
            && ReferenceEquals(Overlay, o.Overlay)
            && ReferenceEquals(Controller, o.Controller)
            && _hasExplicitSource == o._hasExplicitSource
            && Equals(_source, o._source)
            && Equals(OpenOptions, o.OpenOptions)
            && PresentationMode == o.PresentationMode
            && _hasExplicitPlayerFactory == o._hasExplicitPlayerFactory
            && ReferenceEquals(_playerFactory, o._playerFactory)
            && AutoPlay == o.AutoPlay
            && KeepPlaybackAlive == o.KeepPlaybackAlive
            && Volume == o.Volume
            && IsMuted == o.IsMuted
            && PlaybackRate == o.PlaybackRate
            && IsLooping == o.IsLooping
            && VideoRotation == o.VideoRotation
            && IsMirrored == o.IsMirrored
            && Stretch == o.Stretch
            && Equals(OnPlaybackStateChanged, o.OnPlaybackStateChanged)
            && Equals(OnFirstFramePresented, o.OnFirstFramePresented)
            && Equals(OnPlaybackCompleted, o.OnPlaybackCompleted)
            && Equals(OnPlaybackError, o.OnPlaybackError)
            && Equals(OnFrameReceived, o.OnFrameReceived);
    }

    protected override void AdoptProps(Component other)
    {
        var o = (MediaView)other;
        Id = o.Id;
        Class = o.Class;
        Style = o.Style;
        Width = o.Width;
        Height = o.Height;
        Background = o.Background;
        Role = o.Role;
        AriaLabel = o.AriaLabel;
        TabIndex = o.TabIndex;
        SuppressNativeView = o.SuppressNativeView;
        Overlay = o.Overlay;
        Controller = o.Controller;
        _source = o._source;
        _hasExplicitSource = o._hasExplicitSource;
        OpenOptions = o.OpenOptions;
        PresentationMode = o.PresentationMode;
        _playerFactory = o._playerFactory;
        _hasExplicitPlayerFactory = o._hasExplicitPlayerFactory;
        AutoPlay = o.AutoPlay;
        KeepPlaybackAlive = o.KeepPlaybackAlive;
        Volume = o.Volume;
        IsMuted = o.IsMuted;
        PlaybackRate = o.PlaybackRate;
        IsLooping = o.IsLooping;
        VideoRotation = o.VideoRotation;
        IsMirrored = o.IsMirrored;
        Stretch = o.Stretch;
        OnPlaybackStateChanged = o.OnPlaybackStateChanged;
        OnFirstFramePresented = o.OnFirstFramePresented;
        OnPlaybackCompleted = o.OnPlaybackCompleted;
        OnPlaybackError = o.OnPlaybackError;
        OnFrameReceived = o.OnFrameReceived;
    }

    protected override void CollectDiagnosticProps(IList<ComponentDiagnosticEntry> entries)
    {
        var controller = _boundController;
        entries.Add(new ComponentDiagnosticEntry(nameof(Source), nameof(MediaSource), (_source ?? controller?.Source)?.ToString() ?? "null"));
        entries.Add(new ComponentDiagnosticEntry(nameof(PresentationMode), nameof(MediaVideoPresentationMode), (PresentationMode ?? controller?.PresentationMode ?? MediaVideoPresentationMode.Automatic).ToString()));
        entries.Add(new ComponentDiagnosticEntry(nameof(Stretch), nameof(MediaVideoStretch), (Stretch ?? controller?.Stretch ?? MediaVideoStretch.Uniform).ToString()));
        if (controller is not null)
        {
            entries.Add(new ComponentDiagnosticEntry("State", nameof(MediaPlaybackState), controller.State.ToString()));
            entries.Add(new ComponentDiagnosticEntry("EffectivePresentationMode", nameof(MediaVideoPresentationMode), controller.EffectivePresentationMode?.ToString() ?? "null"));
            entries.Add(new ComponentDiagnosticEntry("PresentationDiagnostics", nameof(String), controller.PresentationDiagnostics));
        }
    }

    private MediaViewController EnsureBoundController()
    {
        var desired = Controller;
        if (desired is null)
        {
            _ownedController ??= new MediaViewController();
            desired = _ownedController;
        }
        else if (_ownedController is not null && !ReferenceEquals(_ownedController, desired))
        {
            var oldOwned = _ownedController;
            _ownedController = null;
            if (ReferenceEquals(_boundController, oldOwned))
            {
                UnbindController();
                oldOwned.DetachView();
            }

            _ = oldOwned.DisposeAsync();
        }

        if (!ReferenceEquals(_boundController, desired))
        {
            var previous = _boundController;
            UnbindController();
            previous?.DetachView();

            _boundController = desired;
            BindControllerEvents(desired);
            if (_viewAttached)
            {
                SyncDeclarativeProps(desired);
                desired.AttachView(Root, _containerRef.Current, _overlayContainerRef.Current, Overlay);
            }
        }

        return desired;
    }

    private void SyncDeclarativeProps(MediaViewController controller)
    {
        controller.ApplyDeclarativeProps(
            source: _source,
            hasSource: _hasExplicitSource,
            openOptions: OpenOptions,
            presentationMode: PresentationMode,
            playerFactory: _playerFactory,
            hasPlayerFactory: _hasExplicitPlayerFactory,
            autoPlay: AutoPlay,
            keepPlaybackAlive: KeepPlaybackAlive,
            volume: Volume,
            isMuted: IsMuted,
            playbackRate: PlaybackRate,
            isLooping: IsLooping,
            videoRotation: VideoRotation,
            isMirrored: IsMirrored,
            stretch: Stretch,
            overlay: Overlay,
            root: Root,
            anchorElement: _containerRef.Current,
            overlayElement: _overlayContainerRef.Current);
    }

    private void BindControllerEvents(MediaViewController controller)
    {
        controller.PlaybackStateChanged += HandlePlaybackStateChanged;
        controller.FirstFramePresented += HandleFirstFramePresented;
        controller.PlaybackCompleted += HandlePlaybackCompleted;
        controller.PlaybackError += HandlePlaybackError;
        controller.FrameReceived += HandleFrameReceived;
    }

    private void UnbindController()
    {
        var c = _boundController;
        if (c is null)
        {
            return;
        }

        _boundController = null;
        c.PlaybackStateChanged -= HandlePlaybackStateChanged;
        c.FirstFramePresented -= HandleFirstFramePresented;
        c.PlaybackCompleted -= HandlePlaybackCompleted;
        c.PlaybackError -= HandlePlaybackError;
        c.FrameReceived -= HandleFrameReceived;
    }

    private void HandlePlaybackStateChanged(object? sender, MediaPlaybackStateChangedEventArgs args) =>
        OnPlaybackStateChanged?.Invoke(args);

    private void HandleFirstFramePresented(object? sender, EventArgs args) =>
        OnFirstFramePresented?.Invoke();

    private void HandlePlaybackCompleted(object? sender, EventArgs args) =>
        OnPlaybackCompleted?.Invoke();

    private void HandlePlaybackError(object? sender, MediaPlaybackErrorEventArgs args) =>
        OnPlaybackError?.Invoke(args);

    private void HandleFrameReceived(object? sender, MediaVideoFrame frame) =>
        OnFrameReceived?.Invoke(frame);

    private StyleValue BuildContainerStyle()
    {
        var sb = new StringBuilder(128);
        sb.Append("position: relative; overflow: hidden; display: flex; align-items: center; justify-content: center;");
        if (!string.IsNullOrWhiteSpace(Background))
        {
            sb.Append(" background: ").Append(Background).Append(';');
        }

        if (Width is float w && float.IsFinite(w) && w >= 0f)
        {
            sb.Append(" width: ").Append(w.ToString("0.####", CultureInfo.InvariantCulture)).Append("px;");
        }

        if (Height is float h && float.IsFinite(h) && h >= 0f)
        {
            sb.Append(" height: ").Append(h.ToString("0.####", CultureInfo.InvariantCulture)).Append("px;");
        }

        var userStyle = Style.Text;
        if (!string.IsNullOrWhiteSpace(userStyle))
        {
            sb.Append(' ').Append(userStyle);
        }

        return new StyleValue(sb.ToString());
    }

    private StyleValue BuildGpuViewportStyle(
        MediaVideoStretch stretch,
        int rotationDegrees,
        bool mirrored,
        bool hidden)
    {
        var sb = new StringBuilder(160);
        if (hidden)
        {
            sb.Append("display: none;");
            return new StyleValue(sb.ToString());
        }

        sb.Append("object-fit: ").Append(stretch.ToCssObjectFit()).Append("; object-position: center; ");

        var swapAxes = rotationDegrees is 90 or 270;
        if (swapAxes && TryGetContainerLogicalSize(out var containerW, out var containerH))
        {
            sb.Append("width: ").Append(containerH.ToString("0.####", CultureInfo.InvariantCulture)).Append("px; ");
            sb.Append("height: ").Append(containerW.ToString("0.####", CultureInfo.InvariantCulture)).Append("px; ");
            sb.Append("flex-shrink: 0; ");
        }
        else
        {
            sb.Append("width: 100%; height: 100%; ");
        }

        if (rotationDegrees != 0 || mirrored)
        {
            sb.Append("transform-origin: center center; transform:");
            if (rotationDegrees != 0)
            {
                sb.Append(" rotate(").Append(rotationDegrees.ToString(CultureInfo.InvariantCulture)).Append("deg)");
            }

            if (mirrored)
            {
                sb.Append(" scaleX(-1)");
            }

            sb.Append(';');
        }

        return new StyleValue(sb.ToString());
    }

    private bool TryGetContainerLogicalSize(out float width, out float height)
    {
        var element = _containerRef.Current;
        if (element is not null)
        {
            var rect = element.BoundingRect;
            if (!rect.IsEmpty && rect.Width > 0f && rect.Height > 0f)
            {
                width = rect.Width;
                height = rect.Height;
                return true;
            }
        }

        width = 0f;
        height = 0f;
        return false;
    }
}
