using System.Diagnostics;
using System.Runtime.InteropServices;
using AwAUI;
using AwAUI.Css.Values;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;

namespace FrameFlux.AwAUI;

/// <summary>
/// Hosts <see cref="MediaView.Overlay"/> inside a borderless, transparent, owner-tracked
/// AwAUI <see cref="Window"/> positioned directly over a <see cref="NativeViewHost"/> so
/// composited AwAUI overlays work above native video surfaces on desktop backends that
/// support positioned transparent owned windows (Windows Win32 and Linux X11/XWayland).
/// </summary>
internal sealed class AwAuiNativeOverlayWindowHost : IDisposable
{
    internal const WindowCapabilities RequiredCapabilities =
        WindowCapabilities.MultipleWindows |
        WindowCapabilities.ClientPositioning |
        WindowCapabilities.TransparentBackground |
        WindowCapabilities.WindowOwnership;

    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;
    private const long WsExNoActivate = 0x08000000L;

    private readonly Action<string> _overlayUnavailable;
    private readonly State<Node?> _overlayContentState = new((Node?)null);
    private readonly State<int> _overlayRevisionState = new(0);
    private readonly State<float> _clipOffsetXState = new(0f);
    private readonly State<float> _clipOffsetYState = new(0f);
    private readonly State<float> _fullWidthState = new(0f);
    private readonly State<float> _fullHeightState = new(0f);
    private readonly Ref<Element> _overlayRootRef = new();

    private UIHost? _ownerHost;
    private Window? _ownerWindow;
    private Element? _anchorElement;
    private NativeViewHostElement? _nativeHostElement;
    private Window? _overlayWindow;
    private UIHost? _overlayHost;
    private Node? _latestOverlayContent;
    private bool _ownerSubscribed;
    private bool _isActive;
    private bool _occluded;
    private bool _ownerClosing;
    private bool _closingInternally;
    private bool _syncing;
    private bool _permanentlyUnavailable;
    private string? _permanentUnavailableReason;
    private bool _hasLastGeometry;
    private float _lastX;
    private float _lastY;
    private float _lastWidth;
    private float _lastHeight;
    private bool _lastVisible;
    private bool _hasWin32TransparentState;
    private bool _win32TransparentEnabled;
    private IntPtr _x11Display;
    private bool _disposed;

    internal AwAuiNativeOverlayWindowHost(Action<string> overlayUnavailable)
    {
        _overlayUnavailable = overlayUnavailable;
    }

    internal bool IsActive => _isActive;

    internal static bool CanHostCapabilities(
        WindowCapabilities capabilities,
        bool supportsMultipleWindows,
        bool hasOwnerWindow,
        out string? unavailableReason)
    {
        if (!supportsMultipleWindows)
        {
            unavailableReason = "Native overlay window requires an AwAUI multi-window host";
            return false;
        }

        if (!hasOwnerWindow)
        {
            unavailableReason = "Native overlay window requires a top-level AwAUI Window";
            return false;
        }

        if ((capabilities & WindowCapabilities.MultipleWindows) == 0)
        {
            unavailableReason = "Active AwAUI backend does not support secondary overlay windows";
            return false;
        }

        if ((capabilities & WindowCapabilities.ClientPositioning) == 0)
        {
            unavailableReason = "Active AwAUI window backend does not support client-positioned overlay windows";
            return false;
        }

        if ((capabilities & WindowCapabilities.TransparentBackground) == 0)
        {
            unavailableReason = "Active AwAUI window backend does not support transparent overlay windows";
            return false;
        }

        if ((capabilities & WindowCapabilities.WindowOwnership) == 0)
        {
            unavailableReason = "Active AwAUI window backend does not support owned overlay windows";
            return false;
        }

        unavailableReason = null;
        return true;
    }

    internal bool CanHost(out string? unavailableReason)
    {
        if (_disposed)
        {
            unavailableReason = "Native overlay host is disposed";
            return false;
        }

        if (_permanentlyUnavailable)
        {
            unavailableReason = _permanentUnavailableReason ??
                "Native transparent overlay window is unavailable";
            return false;
        }

        if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
        {
            unavailableReason = "Native overlay window host is only used on desktop backends";
            return false;
        }

        var ownerHost = _ownerHost;
        if (ownerHost is null)
        {
            unavailableReason = "Native overlay window requires an attached desktop UIHost";
            return false;
        }

        var supportsMultiWindow = global::AwAUI.UI.Application.Current?.WindowManager?.SupportsMultipleWindows ?? false;
        var ownerWindow = ownerHost.TopLevel;
        return CanHostCapabilities(
            ownerHost.Window.Capabilities,
            supportsMultiWindow,
            ownerWindow is not null && !ownerWindow.IsClosed,
            out unavailableReason);
    }

    internal void AttachOwner(UIHost? ownerHost, Element? anchorElement)
    {
        if (_disposed)
        {
            return;
        }

        _anchorElement = anchorElement;

        if (!ReferenceEquals(_ownerHost, ownerHost))
        {
            UnsubscribeOwner();
            DestroyOverlayWindow();
            _ownerHost = ownerHost;
            _ownerWindow = ownerHost?.TopLevel;
            _ownerClosing = false;
            _hasLastGeometry = false;
            if (_isActive && _ownerHost is not null)
            {
                SubscribeOwner();
            }
        }
        else if (_ownerWindow is null && ownerHost?.TopLevel is not null)
        {
            _ownerWindow = ownerHost.TopLevel;
        }

        if (_isActive)
        {
            SyncOverlayWindow();
        }
    }

    internal void DetachOwner()
    {
        UnsubscribeOwner();
        DestroyOverlayWindow();
        _ownerHost = null;
        _ownerWindow = null;
        _anchorElement = null;
        _nativeHostElement = null;
        _hasLastGeometry = false;
    }

    internal void SetNativeHostElement(NativeViewHostElement? element)
    {
        if (_disposed)
        {
            return;
        }

        _nativeHostElement = element;
        if (_isActive)
        {
            SyncOverlayWindow();
        }
    }

    internal void SetOccluded(bool occluded)
    {
        if (_disposed || _occluded == occluded)
        {
            return;
        }

        _occluded = occluded;
        if (_isActive)
        {
            SyncOverlayWindow();
        }
    }

    internal void SetOverlayContent(Node? content)
    {
        _latestOverlayContent = content;
        if (_disposed || !_isActive)
        {
            return;
        }

        if (_ownerHost?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Post(() => SetOverlayContent(content));
            return;
        }

        _overlayContentState.Value = content;
        _overlayRevisionState.Value++;
        SyncOverlayWindow();
    }

    internal void Activate(Node? overlayContent)
    {
        if (_disposed)
        {
            return;
        }

        if (_ownerHost?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            _latestOverlayContent = overlayContent;
            dispatcher.Post(() => Activate(_latestOverlayContent));
            return;
        }

        _latestOverlayContent = overlayContent;
        _isActive = true;
        _overlayContentState.Value = overlayContent;
        _overlayRevisionState.Value++;
        SubscribeOwner();
        SyncOverlayWindow();
    }

    internal void Deactivate()
    {
        if (_ownerHost?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            _isActive = false;
            dispatcher.Post(Deactivate);
            return;
        }

        _isActive = false;
        _overlayContentState.Value = null;
        UnsubscribeOwner();
        DestroyOverlayWindow();
        _hasLastGeometry = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _isActive = false;

        var dispatcher = _ownerHost?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            try
            {
                dispatcher.Post(DisposeOnUiThread);
                return;
            }
            catch
            {
            }
        }

        DisposeOnUiThread();
    }

    private void DisposeOnUiThread()
    {
        UnsubscribeOwner();
        DestroyOverlayWindow();
        CloseX11Display();
        _ownerHost = null;
        _ownerWindow = null;
        _anchorElement = null;
        _nativeHostElement = null;
    }

    private void SubscribeOwner()
    {
        if (_ownerSubscribed || _ownerHost is null)
        {
            return;
        }

        _ownerHost.WindowPositionChanged += OnOwnerPositionChanged;
        _ownerHost.WindowStateChanged += OnOwnerWindowStateChanged;
        _ownerHost.WindowActivated += OnOwnerWindowActivated;
        _ownerHost.ContentScaleChanged += OnOwnerContentScaleChanged;
        _ownerHost.FrameCompleted += OnOwnerFrameCompleted;
        _ownerHost.Closed += OnOwnerHostClosed;
        _ownerHost.Root.Input.PreviewPointerDown += OnOwnerPreviewPointerDown;
        _ownerHost.Root.Input.PreviewPointerUp += OnOwnerPreviewPointerUp;
        if (_ownerWindow is not null)
        {
            _ownerWindow.ClosingRequested += OnOwnerClosingRequested;
            _ownerWindow.Closed += OnOwnerWindowClosed;
        }

        _ownerSubscribed = true;
    }

    private void UnsubscribeOwner()
    {
        if (!_ownerSubscribed)
        {
            return;
        }

        _ownerSubscribed = false;
        if (_ownerHost is not null)
        {
            _ownerHost.WindowPositionChanged -= OnOwnerPositionChanged;
            _ownerHost.WindowStateChanged -= OnOwnerWindowStateChanged;
            _ownerHost.WindowActivated -= OnOwnerWindowActivated;
            _ownerHost.ContentScaleChanged -= OnOwnerContentScaleChanged;
            _ownerHost.FrameCompleted -= OnOwnerFrameCompleted;
            _ownerHost.Closed -= OnOwnerHostClosed;
            _ownerHost.Root.Input.PreviewPointerDown -= OnOwnerPreviewPointerDown;
            _ownerHost.Root.Input.PreviewPointerUp -= OnOwnerPreviewPointerUp;
        }

        if (_ownerWindow is not null)
        {
            _ownerWindow.ClosingRequested -= OnOwnerClosingRequested;
            _ownerWindow.Closed -= OnOwnerWindowClosed;
        }
    }

    private void OnOwnerPositionChanged(Point _)
    {
        SyncOverlayWindow();
        EnsureX11OverlayAboveOwner();
    }

    private void OnOwnerWindowStateChanged(WindowState _) => SyncOverlayWindow();

    private void OnOwnerPreviewPointerDown(PointerEvent _) => EnsureX11OverlayAboveOwner();

    private void OnOwnerPreviewPointerUp(PointerEvent _)
    {
        if (OperatingSystem.IsLinux() && _ownerHost?.Dispatcher is { } dispatcher)
        {
            dispatcher.Post(EnsureX11OverlayAboveOwner);
        }
    }

    private void OnOwnerWindowActivated(bool isActive)
    {
        if (_disposed || !_isActive || _overlayWindow is null || _overlayWindow.IsClosed || _ownerWindow is null)
        {
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            var desiredTopmost = _ownerWindow.Topmost || isActive;
            if (_overlayWindow.Topmost != desiredTopmost)
            {
                _overlayWindow.Topmost = desiredTopmost;
            }

            if (isActive)
            {
                EnsureX11OverlayAboveOwner();
            }
        }

        SyncOverlayWindow();
    }

    private void OnOwnerContentScaleChanged(double scale)
    {
        if (_overlayHost is not null && scale > 0d && double.IsFinite(scale))
        {
            _overlayHost.SetContentScale(scale);
        }

        SyncOverlayWindow();
    }

    private void OnOwnerFrameCompleted(UIHost _) => SyncOverlayWindow();

    private void OnOwnerClosingRequested(WindowClosingEventArgs _)
    {
        _ownerClosing = true;
        DestroyOverlayWindow();
    }

    private void OnOwnerWindowClosed(Window _)
    {
        _ownerClosing = true;
        DestroyOverlayWindow();
    }

    private void OnOwnerHostClosed(UIHost _)
    {
        _ownerClosing = true;
        DestroyOverlayWindow();
    }

    private void OnOverlayWindowClosed(Window _)
    {
        if (_closingInternally)
        {
            return;
        }

        DetachOverlayHostEvents();
        _overlayWindow = null;
        _overlayHost = null;
        _hasLastGeometry = false;
        _hasWin32TransparentState = false;
    }

    private void OnOverlayLayoutCompleted(UIRoot _) => UpdateOverlayInputRegion();

    private void SyncOverlayWindow()
    {
        if (_disposed || !_isActive || _syncing || _permanentlyUnavailable)
        {
            return;
        }

        if (_ownerHost?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Post(SyncOverlayWindow);
            return;
        }

        _syncing = true;
        try
        {
            if (!TryComputeOverlayGeometry(
                    out var x,
                    out var y,
                    out var width,
                    out var height,
                    out var clipOffsetX,
                    out var clipOffsetY,
                    out var fullWidth,
                    out var fullHeight))
            {
                HideOverlayWindow();
                return;
            }

            if (MathF.Abs(_clipOffsetXState.Value - clipOffsetX) > 0.25f)
            {
                _clipOffsetXState.Value = clipOffsetX;
            }

            if (MathF.Abs(_clipOffsetYState.Value - clipOffsetY) > 0.25f)
            {
                _clipOffsetYState.Value = clipOffsetY;
            }

            if (MathF.Abs(_fullWidthState.Value - fullWidth) > 0.25f)
            {
                _fullWidthState.Value = fullWidth;
            }

            if (MathF.Abs(_fullHeightState.Value - fullHeight) > 0.25f)
            {
                _fullHeightState.Value = fullHeight;
            }

            if (_overlayWindow is null)
            {
                if (!TryCreateAndShowOverlayWindow(x, y, width, height))
                {
                    return;
                }

                _lastX = x;
                _lastY = y;
                _lastWidth = width;
                _lastHeight = height;
                _lastVisible = true;
                _hasLastGeometry = true;
                return;
            }

            if (_overlayWindow.IsClosed)
            {
                DetachOverlayHostEvents();
                _overlayWindow = null;
                _overlayHost = null;
                _hasLastGeometry = false;
                if (!TryCreateAndShowOverlayWindow(x, y, width, height))
                {
                    return;
                }

                _lastX = x;
                _lastY = y;
                _lastWidth = width;
                _lastHeight = height;
                _lastVisible = true;
                _hasLastGeometry = true;
                return;
            }

            var positionChanged = !_hasLastGeometry ||
                MathF.Abs(_lastX - x) > 0.4f ||
                MathF.Abs(_lastY - y) > 0.4f;
            var sizeChanged = !_hasLastGeometry ||
                MathF.Abs(_lastWidth - width) > 0.4f ||
                MathF.Abs(_lastHeight - height) > 0.4f;
            var needsShow = !_lastVisible || !_overlayWindow.IsVisible;

            if (_ownerHost is not null && _ownerWindow is not null)
            {
                var desiredTopmost = ResolveDesiredOverlayTopmost(_ownerHost, _ownerWindow);
                if (_overlayWindow.Topmost != desiredTopmost)
                {
                    _overlayWindow.Topmost = desiredTopmost;
                }
            }

            if (sizeChanged)
            {
                _overlayWindow.Resize(new Size(width, height));
            }

            if (positionChanged)
            {
                _overlayWindow.Position = new Point(x, y);
            }

            if (needsShow)
            {
                _overlayWindow.Show();
                if (positionChanged || !_hasLastGeometry)
                {
                    _overlayWindow.Position = new Point(x, y);
                }
            }

            _lastX = x;
            _lastY = y;
            _lastWidth = width;
            _lastHeight = height;
            _lastVisible = true;
            _hasLastGeometry = true;
        }
        catch (Exception exception)
        {
            ReportOverlayUnavailable($"Native overlay window synchronization failed: {exception.Message}", exception);
        }
        finally
        {
            _syncing = false;
        }
    }

    private bool TryCreateAndShowOverlayWindow(float x, float y, float width, float height)
    {
        var ownerHost = _ownerHost;
        var ownerWindow = _ownerWindow ?? ownerHost?.TopLevel;
        if (ownerHost is null || ownerWindow is null || ownerWindow.IsClosed)
        {
            return false;
        }

        if (!CanHost(out var reason))
        {
            ReportOverlayUnavailable(reason ?? "Native transparent overlay window is unavailable", exception: null);
            return false;
        }

        _ownerWindow = ownerWindow;

        var options = new WindowOptions
        {
            Title = "FrameFlux Native Overlay",
            Size = new Size(MathF.Max(1f, width), MathF.Max(1f, height)),
            Position = new Point(x, y),
            Decorations = WindowDecorations.None,
            TransparentBackground = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            CanActivate = false,
            Resizable = false,
            Topmost = ResolveDesiredOverlayTopmost(ownerHost, ownerWindow),
            CornerPreference = WindowCornerPreference.None,
            StartupLocation = WindowStartupLocation.Manual,
            InputRegion = WindowInputRegion.Empty
        };

        var overlayWindow = new Window(options)
        {
            Content = new OverlayHostComponent(
                _overlayContentState,
                _overlayRevisionState,
                _clipOffsetXState,
                _clipOffsetYState,
                _fullWidthState,
                _fullHeightState,
                _overlayRootRef)
        };

        foreach (var style in ownerWindow.Styles)
        {
            overlayWindow.Styles.Add(style);
        }

        overlayWindow.Closed += OnOverlayWindowClosed;
        overlayWindow.Show(ownerWindow);

        _overlayWindow = overlayWindow;
        _overlayHost = overlayWindow.Host;
        _hasWin32TransparentState = false;

        if (_overlayHost is not null)
        {
            _overlayHost.ClearColor = Color.Transparent;
            _overlayHost.AddStyleSheet(
                ":root, :root[data-aw-fluent], html, body { background: transparent !important; background-color: transparent !important; }",
                "frameflux-native-overlay");
            if (_overlayHost.Root.RootElement is { } overlayRootElement)
            {
                overlayRootElement.SetStyleOverride("background", "transparent");
                overlayRootElement.SetStyleOverride("background-color", "transparent");
            }

            if (ownerHost.ContentScale > 0d && double.IsFinite(ownerHost.ContentScale))
            {
                _overlayHost.SetContentScale(ownerHost.ContentScale);
            }

            if (ownerHost.RootFontScale > 0d && double.IsFinite(ownerHost.RootFontScale))
            {
                _overlayHost.SetRootFontScale(ownerHost.RootFontScale);
            }

            MirrorOwnerRootAttributes(ownerHost.Root, _overlayHost.Root);
            _overlayHost.Root.LayoutCompleted += OnOverlayLayoutCompleted;
        }

        // Re-assert position after Show() because some desktop window managers ignore
        // initial startup positions on freshly mapped transient windows.
        overlayWindow.Position = new Point(x, y);
        var desiredTopmost = ResolveDesiredOverlayTopmost(ownerHost, ownerWindow);
        if (overlayWindow.Topmost != desiredTopmost)
        {
            overlayWindow.Topmost = desiredTopmost;
        }

        ApplyWin32OverlayStyles(overlayWindow, clickThrough: true);
        UpdateOverlayInputRegion();
        EnsureX11OverlayAboveOwner();
        return true;
    }

    private static bool ResolveDesiredOverlayTopmost(UIHost ownerHost, Window ownerWindow) =>
        ownerWindow.Topmost || (OperatingSystem.IsLinux() && ownerHost.Window.IsActive);

    private void EnsureX11OverlayAboveOwner()
    {
        if (!OperatingSystem.IsLinux() ||
            _disposed ||
            !_isActive ||
            _occluded ||
            _ownerClosing ||
            _overlayWindow is null ||
            _overlayWindow.IsClosed ||
            !_overlayWindow.IsVisible ||
            _ownerHost is null ||
            _ownerWindow is null ||
            _ownerWindow.IsClosed ||
            !_ownerWindow.IsVisible ||
            _ownerHost.Window.WindowState == WindowState.Minimized)
        {
            return;
        }

        var overlayHandle = _overlayWindow.TryGetPlatformHandle();
        if (overlayHandle is not { IsValid: true } oh ||
            !string.Equals(oh.HandleDescriptor, "XID", StringComparison.OrdinalIgnoreCase) ||
            oh.Handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (_x11Display == IntPtr.Zero)
            {
                _x11Display = XOpenDisplay(IntPtr.Zero);
            }

            if (_x11Display == IntPtr.Zero)
            {
                return;
            }

            // On WSLg/XWayland (msrdc RAIL), clicking the owner window raises its host HWND
            // above transient sibling HWNDs while X11 still considers the overlay on top, so a
            // bare XRaiseWindow is ignored by Weston XWM. A Lower+Raise pair forces a genuine
            // stacking change and emits a fresh Z-order update placing the overlay back on top.
            XLowerWindow(_x11Display, oh.Handle);
            XSync(_x11Display, false);
            XRaiseWindow(_x11Display, oh.Handle);
            XFlush(_x11Display);
        }
        catch
        {
        }
    }

    private void CloseX11Display()
    {
        if (!OperatingSystem.IsLinux() || _x11Display == IntPtr.Zero)
        {
            return;
        }

        var display = _x11Display;
        _x11Display = IntPtr.Zero;
        try
        {
            XCloseDisplay(display);
        }
        catch
        {
        }
    }

    private void HideOverlayWindow()
    {
        if (_overlayWindow is not null && !_overlayWindow.IsClosed && _overlayWindow.IsVisible)
        {
            try
            {
                _overlayWindow.Hide();
            }
            catch
            {
            }
        }

        _lastVisible = false;
    }

    private void DestroyOverlayWindow()
    {
        var window = _overlayWindow;
        if (window is null)
        {
            return;
        }

        DetachOverlayHostEvents();
        _overlayWindow = null;
        _overlayHost = null;
        _lastVisible = false;
        _hasLastGeometry = false;
        _hasWin32TransparentState = false;

        window.Closed -= OnOverlayWindowClosed;
        if (!window.IsClosed)
        {
            _closingInternally = true;
            try
            {
                window.Close();
            }
            catch
            {
            }
            finally
            {
                _closingInternally = false;
            }
        }
    }

    private void DetachOverlayHostEvents()
    {
        if (_overlayHost is not null)
        {
            _overlayHost.Root.LayoutCompleted -= OnOverlayLayoutCompleted;
        }
    }

    private bool TryComputeOverlayGeometry(
        out float x,
        out float y,
        out float width,
        out float height,
        out float clipOffsetX,
        out float clipOffsetY,
        out float fullWidth,
        out float fullHeight)
    {
        x = y = width = height = clipOffsetX = clipOffsetY = fullWidth = fullHeight = 0f;

        var ownerHost = _ownerHost;
        var ownerWindow = _ownerWindow ?? ownerHost?.TopLevel;
        if (ownerHost is null ||
            ownerWindow is null ||
            _ownerClosing ||
            _occluded ||
            _latestOverlayContent is null ||
            ownerWindow.IsClosed ||
            !ownerWindow.IsVisible ||
            ownerHost.Window.WindowState == WindowState.Minimized)
        {
            return false;
        }

        Rect boundsRect;
        Rect visibleRect;
        if (_nativeHostElement?.LastSubmittedLayout is { } nativeLayout)
        {
            if (!nativeLayout.IsVisible || nativeLayout.Bounds.IsEmpty || nativeLayout.ClipRect.IsEmpty)
            {
                return false;
            }

            boundsRect = nativeLayout.Bounds;
            visibleRect = IntersectRect(nativeLayout.Bounds, nativeLayout.ClipRect);
        }
        else if (_anchorElement is { IsAttached: true, IsVisible: true } anchor)
        {
            var rawBounds = anchor.BoundingRect;
            if (rawBounds.IsEmpty || rawBounds.Width <= 0f || rawBounds.Height <= 0f)
            {
                return false;
            }

            boundsRect = ownerHost.ContentToWindow(rawBounds);
            var rawClip = anchor.GetClippingRect();
            visibleRect = rawClip.IsEmpty
                ? boundsRect
                : IntersectRect(boundsRect, ownerHost.ContentToWindow(rawClip));
        }
        else
        {
            return false;
        }

        if (visibleRect.IsEmpty || visibleRect.Width < 1f || visibleRect.Height < 1f)
        {
            return false;
        }

        var clientOrigin = ResolveOwnerClientOrigin(ownerHost);
        x = clientOrigin.X + visibleRect.X;
        y = clientOrigin.Y + visibleRect.Y;
        width = visibleRect.Width;
        height = visibleRect.Height;
        clipOffsetX = boundsRect.X - visibleRect.X;
        clipOffsetY = boundsRect.Y - visibleRect.Y;
        fullWidth = boundsRect.Width;
        fullHeight = boundsRect.Height;
        return float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(width) && float.IsFinite(height);
    }

    private static Point ResolveOwnerClientOrigin(UIHost ownerHost)
    {
        if (OperatingSystem.IsWindows())
        {
            var handle = ownerHost.Window.TryGetPlatformHandle();
            if (handle is { IsValid: true } h && h.Handle != IntPtr.Zero)
            {
                var pt = new Win32Point { X = 0, Y = 0 };
                if (ClientToScreen(h.Handle, ref pt))
                {
                    var scale = ownerHost.Window.RenderScale;
                    if (!double.IsFinite(scale) || scale <= 0d)
                    {
                        scale = 1d;
                    }

                    return new Point((float)(pt.X / scale), (float)(pt.Y / scale));
                }
            }
        }

        return ownerHost.Window.Position;
    }

    private void UpdateOverlayInputRegion()
    {
        var window = _overlayWindow;
        var host = _overlayHost;
        if (_disposed || window is null || window.IsClosed || host is null)
        {
            return;
        }

        var rects = new List<Rect>();
        var root = _overlayRootRef.Current;
        if (root is not null)
        {
            CollectInteractiveRects(root, host, rects);
        }

        if ((window.Capabilities & WindowCapabilities.InputRegion) != 0)
        {
            window.InputRegion = rects.Count == 0
                ? WindowInputRegion.Empty
                : new WindowInputRegion(CollectionsMarshal.AsSpan(rects));
        }

        if (OperatingSystem.IsWindows())
        {
            ApplyWin32OverlayStyles(window, clickThrough: rects.Count == 0);
        }
    }

    private static void CollectInteractiveRects(Element container, UIHost host, List<Rect> rects)
    {
        var children = container.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (!child.IsVisible)
            {
                continue;
            }

            if (child.ComputedStyle is not { } style ||
                style.Display == CssDisplay.None ||
                style.Visibility != CssVisibility.Visible)
            {
                continue;
            }

            if (style.PointerEvents != CssPointerEvents.None)
            {
                var bounds = child.BoundingRect;
                if (!bounds.IsEmpty && bounds.Width > 0f && bounds.Height > 0f)
                {
                    rects.Add(host.ContentToWindow(bounds));
                    continue;
                }
            }

            CollectInteractiveRects(child, host, rects);
        }
    }

    private void ApplyWin32OverlayStyles(Window overlayWindow, bool clickThrough)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (_hasWin32TransparentState && _win32TransparentEnabled == clickThrough)
        {
            return;
        }

        var handle = overlayWindow.TryGetPlatformHandle();
        if (handle is not { IsValid: true } h || h.Handle == IntPtr.Zero)
        {
            return;
        }

        var exStyle = GetWindowLongPtr(h.Handle, GwlExStyle).ToInt64();
        var updated = (exStyle | WsExToolWindow | WsExNoActivate) & ~WsExAppWindow;
        updated = clickThrough
            ? updated | WsExTransparent
            : updated & ~WsExTransparent;
        if (updated != exStyle)
        {
            SetWindowLongPtr(h.Handle, GwlExStyle, new IntPtr(updated));
        }

        _hasWin32TransparentState = true;
        _win32TransparentEnabled = clickThrough;
    }

    private static void MirrorOwnerRootAttributes(UIRoot ownerRoot, UIRoot overlayRoot)
    {
        var ownerEl = ownerRoot.RootElement;
        var overlayEl = overlayRoot.RootElement;
        if (ownerEl is null || overlayEl is null)
        {
            return;
        }

        foreach (var attr in ownerEl.Attributes)
        {
            if (attr.Key.StartsWith("data-", StringComparison.OrdinalIgnoreCase))
            {
                overlayEl.SetAttributeOverride(attr.Key, attr.Value);
            }
        }
    }

    private void ReportOverlayUnavailable(string reason, Exception? exception)
    {
        if (exception is not null)
        {
            Trace.TraceWarning("FrameFlux AwAUI native overlay window unavailable: {0}", exception);
        }
        else
        {
            Trace.TraceWarning("FrameFlux AwAUI native overlay window unavailable: {0}", reason);
        }

        _permanentlyUnavailable = true;
        _permanentUnavailableReason = reason;
        _isActive = false;
        UnsubscribeOwner();
        DestroyOverlayWindow();
        _overlayUnavailable(reason);
    }

    private static Rect IntersectRect(Rect a, Rect b)
    {
        var left = MathF.Max(a.X, b.X);
        var top = MathF.Max(a.Y, b.Y);
        var right = MathF.Min(a.X + a.Width, b.X + b.Width);
        var bottom = MathF.Min(a.Y + a.Height, b.Y + b.Height);
        var w = right - left;
        var h = bottom - top;
        return w > 0f && h > 0f ? new Rect(left, top, w, h) : default;
    }

    private sealed class OverlayHostComponent(
        State<Node?> overlayContent,
        State<int> revision,
        State<float> clipOffsetX,
        State<float> clipOffsetY,
        State<float> fullWidth,
        State<float> fullHeight,
        Ref<Element> rootRef) : Component
    {
        protected override Node Build()
        {
            _ = revision.Value;
            var content = overlayContent.Value;
            var offsetX = clipOffsetX.Value;
            var offsetY = clipOffsetY.Value;
            var width = fullWidth.Value;
            var height = fullHeight.Value;

            var innerStyle = width > 0f && height > 0f
                ? string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"position: absolute; left: {offsetX:0.####}px; top: {offsetY:0.####}px; width: {width:0.####}px; height: {height:0.####}px; background: transparent; pointer-events: none;")
                : "position: absolute; inset: 0; width: 100%; height: 100%; background: transparent; pointer-events: none;";

            var innerChildren = new NodeList();
            if (content is not null)
            {
                innerChildren.Add(content);
            }

            return new Div
            {
                Class = "ff-media-view-native-overlay-clip",
                Style = "position: relative; width: 100%; height: 100%; overflow: hidden; background: transparent; pointer-events: none;",
                Children =
                [
                    new Div
                    {
                        Ref = rootRef,
                        Class = "ff-media-view-native-overlay-root",
                        Style = innerStyle,
                        Children = innerChildren
                    }
                ]
            };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref Win32Point lpPoint);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

    [DllImport("libX11.so.6")]
    private static extern IntPtr XOpenDisplay(IntPtr displayName);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern int XLowerWindow(IntPtr display, IntPtr window);

    [DllImport("libX11.so.6")]
    private static extern int XRaiseWindow(IntPtr display, IntPtr window);

    [DllImport("libX11.so.6")]
    private static extern int XFlush(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);
}
