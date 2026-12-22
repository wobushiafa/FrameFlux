using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace FrameFlux.Avalonia;

internal sealed class NativeOverlayWindowHost : IDisposable
{
    private const uint WmMove = 0x0003;
    private const uint WmSize = 0x0005;
    private const uint WmWindowPosChanged = 0x0047;
    private const uint WmNcHitTest = 0x0084;
    private const uint WmExitSizeMove = 0x0232;
    private const int HtTransparent = -1;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExAppWindow = 0x00040000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;

    private readonly Control _anchor;
    private readonly Action<string> _transparencyUnavailable;
    private readonly List<Visual> _watchedAncestors = [];
    private Window? _owner;
    private Window? _overlayWindow;
    private Canvas? _viewportClipCanvas;
    private Grid? _overlayContainer;
    private Control? _overlay;
    private bool _anchorSubscribed;
    private bool _ownerWin32HookAttached;
    private bool _overlayWin32HookAttached;
    private bool _isActive;
    private bool _windowShown;
    private bool _windowOpened;
    private bool _closingInternally;
    private bool _ownerClosing;
    private bool _syncing;
    private bool _permanentlyUnavailable;
    private string? _permanentUnavailableReason;
    private PixelRect _lastScreenRect;
    private bool _hasLastScreenRect;
    private Size _lastAnchorSize;
    private Vector _lastClipOffset;
    private bool _disposed;

    internal NativeOverlayWindowHost(
        Control anchor,
        Action<string> transparencyUnavailable)
    {
        _anchor = anchor;
        _transparencyUnavailable = transparencyUnavailable;
    }

    internal bool IsActive => _isActive;

    internal bool CanHost(out string? unavailableReason)
    {
        if (_disposed)
        {
            unavailableReason = "Overlay host is disposed.";
            return false;
        }

        if (_permanentlyUnavailable)
        {
            unavailableReason = _permanentUnavailableReason ??
                "Native transparent overlay window is unavailable.";
            return false;
        }

        if (OperatingSystem.IsAndroid() ||
            OperatingSystem.IsIOS() ||
            OperatingSystem.IsBrowser())
        {
            unavailableReason = "Platform does not support floating transparent overlay windows.";
            return false;
        }

        if (OperatingSystem.IsLinux() &&
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            unavailableReason = "Wayland/XWayland does not support client-side overlay window positioning.";
            return false;
        }

        var owner = TopLevel.GetTopLevel(_anchor) as Window;
        if (owner is null)
        {
            unavailableReason = "MediaView is not attached to a top-level Window.";
            return false;
        }

        if (OperatingSystem.IsLinux())
        {
            var handle = owner.TryGetPlatformHandle();
            if (handle is not null &&
                !string.Equals(handle.HandleDescriptor, "XID", StringComparison.Ordinal))
            {
                unavailableReason = "Linux native overlay requires an X11 window.";
                return false;
            }
        }

        unavailableReason = null;
        return true;
    }

    internal void Activate(Control overlay)
    {
        if (_disposed)
        {
            return;
        }

        _isActive = true;
        EnsureOverlayWindow();
        if (!ReferenceEquals(_overlay, overlay))
        {
            if (_overlay is not null)
            {
                _overlayContainer!.Children.Remove(_overlay);
                FlushTopLevelLayout(_overlayWindow);
            }

            _overlay = overlay;
            _overlayContainer!.Children.Add(overlay);
        }

        SubscribeAnchor();
        AttachOwner(TopLevel.GetTopLevel(_anchor) as Window);
        SyncInheritedProperties();
        SyncOverlayWindow();
    }

    internal void Deactivate()
    {
        _isActive = false;
        if (_overlay is not null && _overlayContainer is not null)
        {
            _overlayContainer.Children.Remove(_overlay);
            FlushTopLevelLayout(_overlayWindow);
        }

        _overlay = null;
        DetachOwner();
        UnsubscribeAnchor();
        DestroyOverlayWindow();
        _hasLastScreenRect = false;
    }

    internal void OnAttachedToVisualTree()
    {
        if (!_isActive || _disposed)
        {
            return;
        }

        if (_anchorSubscribed)
        {
            SubscribeAncestors();
        }

        var owner = TopLevel.GetTopLevel(_anchor) as Window;
        AttachOwner(owner);
        if (owner is null)
        {
            HideOverlayWindow();
            return;
        }

        SyncInheritedProperties();
        SyncOverlayWindow();
    }

    internal void OnDetachedFromVisualTree()
    {
        UnsubscribeAncestors();
        HideOverlayWindow();
        DetachOwner();
        _hasLastScreenRect = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Deactivate();
        DestroyOverlayWindow();
    }

    private void EnsureOverlayWindow()
    {
        if (_overlayWindow is not null)
        {
            return;
        }

        _overlayContainer = new Grid
        {
            Background = null,
            ClipToBounds = true
        };
        _viewportClipCanvas = new Canvas
        {
            Background = null,
            ClipToBounds = true
        };
        _viewportClipCanvas.Children.Add(_overlayContainer);

        var window = new Window
        {
            WindowDecorations = WindowDecorations.None,
            ExtendClientAreaToDecorationsHint = false,
            Background = Brushes.Transparent,
            TransparencyBackgroundFallback = Brushes.Transparent,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            ShowInTaskbar = false,
            ShowActivated = false,
            CanResize = false,
            CanMinimize = false,
            CanMaximize = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            SizeToContent = SizeToContent.Manual,
            Content = _viewportClipCanvas
        };

        window.Opened += OnOverlayWindowOpened;
        window.Closing += OnOverlayWindowClosing;
        window.Closed += OnOverlayWindowClosed;
        window.PropertyChanged += OnOverlayWindowPropertyChanged;

        if (OperatingSystem.IsWindows())
        {
            Win32Properties.SetWindowCornerPreference(
                window,
                Win32Properties.WindowCornerPreference.DoNotRound);
            Win32Properties.AddWindowStylesCallback(window, AdjustOverlayWindowStyles);
            Win32Properties.AddWndProcHookCallback(window, OverlayWndProc);
            _overlayWin32HookAttached = true;
        }

        _overlayWindow = window;
        _windowShown = false;
        _windowOpened = false;
    }

    private void DestroyOverlayWindow()
    {
        var window = _overlayWindow;
        if (window is null)
        {
            return;
        }

        _overlayWindow = null;
        if (_overlay is not null && _overlayContainer is not null)
        {
            _overlayContainer.Children.Remove(_overlay);
            FlushTopLevelLayout(window);
        }

        window.Opened -= OnOverlayWindowOpened;
        window.Closing -= OnOverlayWindowClosing;
        window.Closed -= OnOverlayWindowClosed;
        window.PropertyChanged -= OnOverlayWindowPropertyChanged;

        if (_overlayWin32HookAttached && OperatingSystem.IsWindows())
        {
            Win32Properties.RemoveWindowStylesCallback(window, AdjustOverlayWindowStyles);
            Win32Properties.RemoveWndProcHookCallback(window, OverlayWndProc);
            _overlayWin32HookAttached = false;
        }

        window.Content = null;
        _viewportClipCanvas = null;
        _overlayContainer = null;
        _windowShown = false;
        _windowOpened = false;
        _hasLastScreenRect = false;

        try
        {
            _closingInternally = true;
            window.Close();
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Avalonia native overlay window close failed: {0}", exception.Message);
        }
        finally
        {
            _closingInternally = false;
        }
    }

    private void SubscribeAnchor()
    {
        if (_anchorSubscribed)
        {
            return;
        }

        _anchorSubscribed = true;
        _anchor.LayoutUpdated += OnSyncTrigger;
        _anchor.EffectiveViewportChanged += OnSyncTrigger;
        _anchor.PropertyChanged += OnAnchorPropertyChanged;
        SubscribeAncestors();
    }

    private void UnsubscribeAnchor()
    {
        if (!_anchorSubscribed)
        {
            return;
        }

        _anchorSubscribed = false;
        _anchor.LayoutUpdated -= OnSyncTrigger;
        _anchor.EffectiveViewportChanged -= OnSyncTrigger;
        _anchor.PropertyChanged -= OnAnchorPropertyChanged;
        UnsubscribeAncestors();
    }

    private void SubscribeAncestors()
    {
        UnsubscribeAncestors();
        var current = _anchor.GetVisualParent();
        while (current is not null)
        {
            current.PropertyChanged += OnAncestorPropertyChanged;
            _watchedAncestors.Add(current);
            if (current is Window)
            {
                break;
            }

            current = current.GetVisualParent();
        }
    }

    private void UnsubscribeAncestors()
    {
        foreach (var ancestor in _watchedAncestors)
        {
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        }

        _watchedAncestors.Clear();
    }

    private void AttachOwner(Window? owner)
    {
        if (ReferenceEquals(_owner, owner))
        {
            return;
        }

        var hadDifferentOwner = _owner is not null;
        DetachOwner();
        if (hadDifferentOwner && _overlayWindow is not null)
        {
            // Owner window changed; recreate overlay window so OS ownership binds to the new owner.
            var existingOverlay = _overlay;
            DestroyOverlayWindow();
            if (_isActive && existingOverlay is not null)
            {
                EnsureOverlayWindow();
                _overlay = existingOverlay;
                _overlayContainer!.Children.Add(existingOverlay);
            }
        }

        _owner = owner;
        _ownerClosing = false;
        if (owner is null)
        {
            return;
        }

        owner.Opened += OnSyncTrigger;
        owner.Closing += OnOwnerClosing;
        owner.Closed += OnOwnerClosed;
        owner.PositionChanged += OnOwnerPositionChanged;
        owner.Resized += OnSyncTrigger;
        owner.ScalingChanged += OnSyncTrigger;
        owner.PropertyChanged += OnOwnerPropertyChanged;

        if (OperatingSystem.IsWindows())
        {
            Win32Properties.AddWndProcHookCallback(owner, OwnerWndProc);
            _ownerWin32HookAttached = true;
        }
    }

    private void DetachOwner()
    {
        var owner = _owner;
        if (owner is null)
        {
            return;
        }

        _owner = null;
        owner.Opened -= OnSyncTrigger;
        owner.Closing -= OnOwnerClosing;
        owner.Closed -= OnOwnerClosed;
        owner.PositionChanged -= OnOwnerPositionChanged;
        owner.Resized -= OnSyncTrigger;
        owner.ScalingChanged -= OnSyncTrigger;
        owner.PropertyChanged -= OnOwnerPropertyChanged;

        if (_ownerWin32HookAttached && OperatingSystem.IsWindows())
        {
            Win32Properties.RemoveWndProcHookCallback(owner, OwnerWndProc);
            _ownerWin32HookAttached = false;
        }
    }

    private void SyncInheritedProperties()
    {
        if (_overlayWindow is null)
        {
            return;
        }

        _overlayWindow.DataContext = _anchor.DataContext;
        _overlayWindow.FlowDirection = _anchor.FlowDirection;
        if (_owner is not null)
        {
            _overlayWindow.RequestedThemeVariant = _owner.ActualThemeVariant;
            _overlayWindow.Topmost = _owner.Topmost;
        }
    }

    private void SyncOverlayWindow(bool preferDirectWin32Move = false)
    {
        if (_disposed || !_isActive || _syncing || _permanentlyUnavailable)
        {
            return;
        }

        _syncing = true;
        try
        {
            var currentOwner = TopLevel.GetTopLevel(_anchor) as Window;
            if (!ReferenceEquals(_owner, currentOwner))
            {
                AttachOwner(currentOwner);
                SyncInheritedProperties();
            }

            if (_owner is null ||
                _overlay is null ||
                _overlayWindow is null ||
                _overlayContainer is null ||
                _ownerClosing ||
                !_owner.IsVisible ||
                _owner.WindowState == WindowState.Minimized ||
                !_anchor.IsEffectivelyVisible)
            {
                HideOverlayWindow();
                return;
            }

            if (!TryComputeVisibleBounds(
                    _anchor,
                    _owner,
                    out var visibleRectInOwner,
                    out var fullAnchorSize,
                    out var clipOffset))
            {
                HideOverlayWindow();
                return;
            }

            var topLeftScreen = _owner.PointToScreen(visibleRectInOwner.TopLeft);
            var bottomRightScreen = _owner.PointToScreen(visibleRectInOwner.BottomRight);
            var pixelWidth = Math.Max(1, bottomRightScreen.X - topLeftScreen.X);
            var pixelHeight = Math.Max(1, bottomRightScreen.Y - topLeftScreen.Y);
            var screenRect = new PixelRect(topLeftScreen.X, topLeftScreen.Y, pixelWidth, pixelHeight);

            if (!_hasLastScreenRect ||
                _lastAnchorSize != fullAnchorSize ||
                _lastClipOffset != clipOffset)
            {
                _overlayContainer.Width = fullAnchorSize.Width;
                _overlayContainer.Height = fullAnchorSize.Height;
                Canvas.SetLeft(_overlayContainer, -clipOffset.X);
                Canvas.SetTop(_overlayContainer, -clipOffset.Y);
                _lastAnchorSize = fullAnchorSize;
                _lastClipOffset = clipOffset;
            }

            if (!_windowShown)
            {
                _overlayWindow.Width = visibleRectInOwner.Width;
                _overlayWindow.Height = visibleRectInOwner.Height;
                _overlayWindow.Position = topLeftScreen;
                try
                {
                    _overlayWindow.Show(_owner);
                    _windowShown = true;
                    _overlayWindow.Position = topLeftScreen;
                    FlushTopLevelLayout(_overlayWindow);
                    _lastScreenRect = screenRect;
                    _hasLastScreenRect = true;
                    VerifyTransparencyIfOpened();
                }
                catch (Exception exception)
                {
                    MarkTransparencyUnavailable(
                        $"Unable to show native overlay window: {exception.Message}");
                }
                return;
            }

            if (!_overlayWindow.IsVisible)
            {
                _overlayWindow.Width = visibleRectInOwner.Width;
                _overlayWindow.Height = visibleRectInOwner.Height;
                _overlayWindow.Position = topLeftScreen;
                _overlayWindow.Show(_owner);
                _overlayWindow.Position = topLeftScreen;
                _lastScreenRect = screenRect;
                _hasLastScreenRect = true;
                VerifyTransparencyIfOpened();
                return;
            }

            if (_hasLastScreenRect && _lastScreenRect == screenRect)
            {
                return;
            }

            var sizeChanged = !_hasLastScreenRect ||
                _lastScreenRect.Width != screenRect.Width ||
                _lastScreenRect.Height != screenRect.Height;

            if (!sizeChanged &&
                preferDirectWin32Move &&
                OperatingSystem.IsWindows() &&
                _overlayWindow.TryGetPlatformHandle() is { Handle: var hwnd } &&
                hwnd != IntPtr.Zero)
            {
                _ = SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    screenRect.X,
                    screenRect.Y,
                    0,
                    0,
                    SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
                _overlayWindow.Position = topLeftScreen;
            }
            else
            {
                if (sizeChanged)
                {
                    _overlayWindow.Width = visibleRectInOwner.Width;
                    _overlayWindow.Height = visibleRectInOwner.Height;
                }

                _overlayWindow.Position = topLeftScreen;
            }

            _lastScreenRect = screenRect;
            _hasLastScreenRect = true;
        }
        finally
        {
            _syncing = false;
        }
    }

    internal static void FlushTopLevelLayout(TopLevel? topLevel)
    {
        if (topLevel is null)
        {
            return;
        }

        try
        {
            topLevel.UpdateLayout();
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("Avalonia overlay layout flush failed: {0}", exception.Message);
        }
    }

    private void HideOverlayWindow()
    {
        if (_overlayWindow is not null && _overlayWindow.IsVisible)
        {
            _overlayWindow.Hide();
        }

        _hasLastScreenRect = false;
    }

    private void VerifyTransparencyIfOpened()
    {
        if (!_windowOpened || _overlayWindow is null || _permanentlyUnavailable)
        {
            return;
        }

        if (_overlayWindow.ActualTransparencyLevel != WindowTransparencyLevel.Transparent)
        {
            MarkTransparencyUnavailable(
                $"Native overlay window transparency unavailable (actual level: {_overlayWindow.ActualTransparencyLevel}).");
        }
    }

    private void MarkTransparencyUnavailable(string reason)
    {
        if (_permanentlyUnavailable)
        {
            return;
        }

        _permanentlyUnavailable = true;
        _permanentUnavailableReason = reason;
        Trace.TraceWarning("FrameFlux Avalonia native overlay disabled: {0}", reason);
        Deactivate();
        DestroyOverlayWindow();
        _transparencyUnavailable(reason);
    }

    private void OnOverlayWindowOpened(object? sender, EventArgs e)
    {
        _windowOpened = true;
        VerifyTransparencyIfOpened();
    }

    private void OnOverlayWindowPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TopLevel.ActualTransparencyLevelProperty)
        {
            VerifyTransparencyIfOpened();
        }
    }

    private void OnOverlayWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closingInternally || _ownerClosing || _disposed)
        {
            return;
        }

        // Prevent Alt+F4 while focused on an overlay control from silently killing only the overlay window.
        e.Cancel = true;
        _owner?.Close();
    }

    private void OnOverlayWindowClosed(object? sender, EventArgs e)
    {
        if (_overlay is not null && _overlayContainer is not null)
        {
            _overlayContainer.Children.Remove(_overlay);
        }

        _windowShown = false;
        _windowOpened = false;
        _hasLastScreenRect = false;
    }

    private void OnOwnerClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!e.Cancel)
        {
            _ownerClosing = true;
            HideOverlayWindow();
        }
    }

    private void OnOwnerClosed(object? sender, EventArgs e)
    {
        _ownerClosing = true;
        HideOverlayWindow();
        DetachOwner();
    }

    private void OnOwnerPositionChanged(object? sender, PixelPointEventArgs e) =>
        SyncOverlayWindow(preferDirectWin32Move: true);

    private void OnSyncTrigger(object? sender, EventArgs e) =>
        SyncOverlayWindow();

    private void OnAnchorPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == StyledElement.DataContextProperty ||
            e.Property == Visual.FlowDirectionProperty)
        {
            SyncInheritedProperties();
        }
        else if (e.Property == Visual.BoundsProperty ||
                 e.Property == Visual.IsVisibleProperty)
        {
            SyncOverlayWindow();
        }
    }

    private void OnAncestorPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty ||
            e.Property == Visual.BoundsProperty)
        {
            SyncOverlayWindow();
        }
    }

    private void OnOwnerPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TopLevel.ActualThemeVariantProperty ||
            e.Property == WindowBase.TopmostProperty)
        {
            SyncInheritedProperties();
        }
        else if (e.Property == Window.WindowStateProperty ||
                 e.Property == Visual.IsVisibleProperty)
        {
            SyncOverlayWindow();
        }
    }

    private static (uint style, uint exStyle) AdjustOverlayWindowStyles(
        uint style,
        uint exStyle) =>
        (style, (exStyle | WsExToolWindow) & ~WsExAppWindow);

    private IntPtr OwnerWndProc(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (msg is WmWindowPosChanged or WmMove or WmSize or WmExitSizeMove)
        {
            SyncOverlayWindow(preferDirectWin32Move: msg is WmWindowPosChanged or WmMove);
        }

        return IntPtr.Zero;
    }

    private IntPtr OverlayWndProc(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (msg != WmNcHitTest ||
            _overlayWindow is null ||
            _viewportClipCanvas is null ||
            _overlayContainer is null)
        {
            return IntPtr.Zero;
        }

        var packed = lParam.ToInt64();
        var screenX = unchecked((short)(packed & 0xFFFF));
        var screenY = unchecked((short)((packed >> 16) & 0xFFFF));
        var clientPoint = _overlayWindow.PointToClient(new PixelPoint(screenX, screenY));
        var hit = _viewportClipCanvas.InputHitTest(clientPoint);
        if (hit is null ||
            ReferenceEquals(hit, _viewportClipCanvas) ||
            ReferenceEquals(hit, _overlayContainer) ||
            ReferenceEquals(hit, _overlayWindow))
        {
            handled = true;
            return new IntPtr(HtTransparent);
        }

        return IntPtr.Zero;
    }

    internal static bool TryComputeVisibleBounds(
        Visual anchor,
        Window owner,
        out Rect visibleRectInOwner,
        out Size fullAnchorSize,
        out Vector clipOffset)
    {
        visibleRectInOwner = default;
        fullAnchorSize = default;
        clipOffset = default;

        var anchorBounds = anchor.Bounds;
        if (anchorBounds.Width < 1d || anchorBounds.Height < 1d)
        {
            return false;
        }

        var toOwner = anchor.TransformToVisual(owner);
        if (toOwner is null)
        {
            return false;
        }

        var fullRect = new Rect(0, 0, anchorBounds.Width, anchorBounds.Height)
            .TransformToAABB(toOwner.Value);
        var ownerClient = new Rect(0, 0, owner.ClientSize.Width, owner.ClientSize.Height);
        if (ownerClient.Width < 1d || ownerClient.Height < 1d)
        {
            return false;
        }

        var visibleRect = fullRect.Intersect(ownerClient);
        var current = anchor.GetVisualParent();
        while (current is not null && !ReferenceEquals(current, owner))
        {
            if (current.ClipToBounds)
            {
                var ancestorToOwner = current.TransformToVisual(owner);
                if (ancestorToOwner is not null)
                {
                    var ancestorRect = new Rect(0, 0, current.Bounds.Width, current.Bounds.Height)
                        .TransformToAABB(ancestorToOwner.Value);
                    visibleRect = visibleRect.Intersect(ancestorRect);
                }
            }

            current = current.GetVisualParent();
        }

        if (visibleRect.Width < 1d || visibleRect.Height < 1d)
        {
            return false;
        }

        visibleRectInOwner = visibleRect;
        fullAnchorSize = anchorBounds.Size;
        clipOffset = new Vector(
            Math.Max(0d, visibleRect.X - fullRect.X),
            Math.Max(0d, visibleRect.Y - fullRect.Y));
        return true;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);
}
