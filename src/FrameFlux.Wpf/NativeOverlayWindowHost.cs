using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace FrameFlux.Wpf;

internal sealed class NativeOverlayWindowHost : IDisposable
{
    private const int GwlExStyle = -20;
    private const int WmMove = 0x0003;
    private const int WmSize = 0x0005;
    private const int WmWindowPosChanged = 0x0047;
    private const int WmNcHitTest = 0x0084;
    private const int WmExitSizeMove = 0x0232;
    private const int HtTransparent = -1;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;

    private readonly FrameworkElement _anchor;
    private readonly Action<string> _overlayUnavailable;
    private Window? _owner;
    private HwndSource? _ownerHwndSource;
    private Window? _overlayWindow;
    private HwndSource? _overlayHwndSource;
    private IntPtr _overlayHwnd;
    private Canvas? _viewportClipCanvas;
    private Grid? _overlayContainer;
    private bool _anchorSubscribed;
    private bool _isActive;
    private bool _windowShown;
    private bool _closingInternally;
    private bool _ownerClosing;
    private bool _syncing;
    private bool _permanentlyUnavailable;
    private string? _permanentUnavailableReason;
    private Rect _lastDipRect;
    private bool _hasLastRect;
    private int _lastPixelX;
    private int _lastPixelY;
    private int _lastPixelWidth;
    private int _lastPixelHeight;
    private Size _lastAnchorSize;
    private Vector _lastClipOffset;
    private bool _disposed;

    internal NativeOverlayWindowHost(
        FrameworkElement anchor,
        Action<string> overlayUnavailable)
    {
        _anchor = anchor;
        _overlayUnavailable = overlayUnavailable;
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

        if (!OperatingSystem.IsWindows())
        {
            unavailableReason = "WPF native overlay requires Windows.";
            return false;
        }

        var owner = Window.GetWindow(_anchor);
        if (owner is null)
        {
            unavailableReason = "MediaView is not attached to a top-level Window.";
            return false;
        }

        unavailableReason = null;
        return true;
    }

    internal void Activate(IReadOnlyList<UIElement> overlays)
    {
        if (_disposed)
        {
            return;
        }

        _isActive = true;
        EnsureOverlayWindow();
        foreach (var child in overlays)
        {
            if (!_overlayContainer!.Children.Contains(child))
            {
                _overlayContainer.Children.Add(child);
            }
        }

        SubscribeAnchor();
        AttachOwner(Window.GetWindow(_anchor));
        SyncInheritedProperties();
        SyncOverlayWindow();
    }

    internal void AddOverlay(UIElement overlay)
    {
        if (_disposed || !_isActive)
        {
            return;
        }

        EnsureOverlayWindow();
        if (!_overlayContainer!.Children.Contains(overlay))
        {
            _overlayContainer.Children.Add(overlay);
        }

        SyncOverlayWindow();
    }

    internal void RemoveOverlay(UIElement overlay)
    {
        if (_overlayContainer is not null)
        {
            _overlayContainer.Children.Remove(overlay);
        }
    }

    internal void Deactivate(Action<UIElement> restoreChild)
    {
        _isActive = false;
        if (_overlayContainer is not null)
        {
            var children = _overlayContainer.Children.Cast<UIElement>().ToArray();
            _overlayContainer.Children.Clear();
            foreach (var child in children)
            {
                restoreChild(child);
            }
        }

        DetachOwner();
        UnsubscribeAnchor();
        DestroyOverlayWindow();
        _hasLastRect = false;
    }

    internal void OnLoaded()
    {
        if (!_isActive || _disposed)
        {
            return;
        }

        AttachOwner(Window.GetWindow(_anchor));
        SyncInheritedProperties();
        SyncOverlayWindow();
    }

    internal void OnUnloaded()
    {
        HideOverlayWindow();
        DetachOwner();
        _hasLastRect = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _isActive = false;
        HideOverlayWindow();
        DetachOwner();
        UnsubscribeAnchor();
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
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            SizeToContent = SizeToContent.Manual,
            SnapsToDevicePixels = true,
            Content = _viewportClipCanvas
        };

        window.SourceInitialized += OnOverlayWindowSourceInitialized;
        window.Closing += OnOverlayWindowClosing;
        window.Closed += OnOverlayWindowClosed;
        _overlayWindow = window;
        _windowShown = false;
        _overlayHwnd = IntPtr.Zero;
    }

    private void DestroyOverlayWindow()
    {
        var window = _overlayWindow;
        if (window is null)
        {
            return;
        }

        _overlayWindow = null;
        if (_overlayContainer is not null)
        {
            _overlayContainer.Children.Clear();
        }

        window.SourceInitialized -= OnOverlayWindowSourceInitialized;
        window.Closing -= OnOverlayWindowClosing;
        window.Closed -= OnOverlayWindowClosed;

        if (_overlayHwndSource is not null)
        {
            _overlayHwndSource.RemoveHook(OverlayWndProc);
            _overlayHwndSource = null;
        }

        _overlayHwnd = IntPtr.Zero;
        window.Content = null;
        _viewportClipCanvas = null;
        _overlayContainer = null;
        _windowShown = false;
        _hasLastRect = false;

        try
        {
            _closingInternally = true;
            window.Close();
        }
        catch (Exception exception)
        {
            Trace.TraceWarning("WPF native overlay window close failed: {0}", exception.Message);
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
        _anchor.SizeChanged += OnSyncTrigger;
        _anchor.IsVisibleChanged += OnAnchorIsVisibleChanged;
        _anchor.DataContextChanged += OnAnchorDataContextChanged;
    }

    private void UnsubscribeAnchor()
    {
        if (!_anchorSubscribed)
        {
            return;
        }

        _anchorSubscribed = false;
        _anchor.LayoutUpdated -= OnSyncTrigger;
        _anchor.SizeChanged -= OnSyncTrigger;
        _anchor.IsVisibleChanged -= OnAnchorIsVisibleChanged;
        _anchor.DataContextChanged -= OnAnchorDataContextChanged;
    }

    private void AttachOwner(Window? owner)
    {
        if (ReferenceEquals(_owner, owner))
        {
            EnsureOwnerHwndHook();
            return;
        }

        var hadDifferentOwner = _owner is not null;
        DetachOwner();
        if (hadDifferentOwner && _overlayWindow is not null)
        {
            var existingChildren = _overlayContainer?.Children.Cast<UIElement>().ToArray() ?? [];
            DestroyOverlayWindow();
            if (_isActive && existingChildren.Length > 0)
            {
                EnsureOverlayWindow();
                foreach (var child in existingChildren)
                {
                    _overlayContainer!.Children.Add(child);
                }
            }
        }

        _owner = owner;
        _ownerClosing = false;
        if (owner is null)
        {
            return;
        }

        owner.SourceInitialized += OnOwnerSourceInitialized;
        owner.LocationChanged += OnOwnerLocationChanged;
        owner.SizeChanged += OnSyncTrigger;
        owner.StateChanged += OnSyncTrigger;
        owner.IsVisibleChanged += OnOwnerIsVisibleChanged;
        owner.DpiChanged += OnOwnerDpiChanged;
        owner.Closing += OnOwnerClosing;
        owner.Closed += OnOwnerClosed;
        EnsureOwnerHwndHook();
    }

    private void EnsureOwnerHwndHook()
    {
        if (_owner is null || _ownerHwndSource is not null)
        {
            return;
        }

        if (PresentationSource.FromVisual(_owner) is HwndSource source)
        {
            _ownerHwndSource = source;
            source.AddHook(OwnerWndProc);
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
        owner.SourceInitialized -= OnOwnerSourceInitialized;
        owner.LocationChanged -= OnOwnerLocationChanged;
        owner.SizeChanged -= OnSyncTrigger;
        owner.StateChanged -= OnSyncTrigger;
        owner.IsVisibleChanged -= OnOwnerIsVisibleChanged;
        owner.DpiChanged -= OnOwnerDpiChanged;
        owner.Closing -= OnOwnerClosing;
        owner.Closed -= OnOwnerClosed;

        if (_ownerHwndSource is not null)
        {
            _ownerHwndSource.RemoveHook(OwnerWndProc);
            _ownerHwndSource = null;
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
        _overlayWindow.Language = _anchor.Language;
        if (_owner is not null)
        {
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
            var currentOwner = Window.GetWindow(_anchor);
            if (!ReferenceEquals(_owner, currentOwner))
            {
                AttachOwner(currentOwner);
                SyncInheritedProperties();
            }
            else
            {
                EnsureOwnerHwndHook();
            }

            if (_owner is null ||
                _overlayWindow is null ||
                _overlayContainer is null ||
                _overlayContainer.Children.Count == 0 ||
                _ownerClosing ||
                !_owner.IsVisible ||
                _owner.WindowState == WindowState.Minimized ||
                !_anchor.IsVisible)
            {
                HideOverlayWindow();
                return;
            }

            var ownerHandle = new WindowInteropHelper(_owner).Handle;
            if (ownerHandle == IntPtr.Zero)
            {
                HideOverlayWindow();
                return;
            }

            var source = PresentationSource.FromVisual(_owner);
            if (source?.CompositionTarget is null)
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

            var topLeftPixels = _owner.PointToScreen(visibleRectInOwner.TopLeft);
            var bottomRightPixels = _owner.PointToScreen(visibleRectInOwner.BottomRight);
            var pixelLeft = (int)Math.Round(Math.Min(topLeftPixels.X, bottomRightPixels.X));
            var pixelTop = (int)Math.Round(Math.Min(topLeftPixels.Y, bottomRightPixels.Y));
            var pixelWidth = Math.Max(1, (int)Math.Round(Math.Abs(bottomRightPixels.X - topLeftPixels.X)));
            var pixelHeight = Math.Max(1, (int)Math.Round(Math.Abs(bottomRightPixels.Y - topLeftPixels.Y)));

            var fromDevice = source.CompositionTarget.TransformFromDevice;
            var dipTopLeft = fromDevice.Transform(new Point(pixelLeft, pixelTop));
            var dipBottomRight = fromDevice.Transform(new Point(pixelLeft + pixelWidth, pixelTop + pixelHeight));
            var dipRect = new Rect(
                dipTopLeft.X,
                dipTopLeft.Y,
                Math.Max(1d, dipBottomRight.X - dipTopLeft.X),
                Math.Max(1d, dipBottomRight.Y - dipTopLeft.Y));

            if (!_hasLastRect ||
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
                try
                {
                    _overlayWindow.Owner = _owner;
                    _overlayWindow.Left = dipRect.Left;
                    _overlayWindow.Top = dipRect.Top;
                    _overlayWindow.Width = dipRect.Width;
                    _overlayWindow.Height = dipRect.Height;
                    _overlayWindow.Show();
                    _windowShown = true;
                    SaveAppliedRect(dipRect, pixelLeft, pixelTop, pixelWidth, pixelHeight);
                }
                catch (Exception exception)
                {
                    MarkUnavailable($"Unable to show native overlay window: {exception.Message}");
                }
                return;
            }

            if (!_overlayWindow.IsVisible)
            {
                _overlayWindow.Left = dipRect.Left;
                _overlayWindow.Top = dipRect.Top;
                _overlayWindow.Width = dipRect.Width;
                _overlayWindow.Height = dipRect.Height;
                _overlayWindow.Show();
                SaveAppliedRect(dipRect, pixelLeft, pixelTop, pixelWidth, pixelHeight);
                return;
            }

            if (_hasLastRect &&
                _lastPixelX == pixelLeft &&
                _lastPixelY == pixelTop &&
                _lastPixelWidth == pixelWidth &&
                _lastPixelHeight == pixelHeight)
            {
                return;
            }

            var sizeChanged = !_hasLastRect ||
                _lastPixelWidth != pixelWidth ||
                _lastPixelHeight != pixelHeight;

            if (!sizeChanged && preferDirectWin32Move && _overlayHwnd != IntPtr.Zero)
            {
                _ = SetWindowPos(
                    _overlayHwnd,
                    IntPtr.Zero,
                    pixelLeft,
                    pixelTop,
                    0,
                    0,
                    SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
            }
            else
            {
                _overlayWindow.Left = dipRect.Left;
                _overlayWindow.Top = dipRect.Top;
                if (sizeChanged)
                {
                    _overlayWindow.Width = dipRect.Width;
                    _overlayWindow.Height = dipRect.Height;
                }
            }

            SaveAppliedRect(dipRect, pixelLeft, pixelTop, pixelWidth, pixelHeight);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SaveAppliedRect(
        Rect dipRect,
        int pixelLeft,
        int pixelTop,
        int pixelWidth,
        int pixelHeight)
    {
        _lastDipRect = dipRect;
        _lastPixelX = pixelLeft;
        _lastPixelY = pixelTop;
        _lastPixelWidth = pixelWidth;
        _lastPixelHeight = pixelHeight;
        _hasLastRect = true;
    }

    private void HideOverlayWindow()
    {
        if (_overlayWindow is not null && _overlayWindow.IsVisible)
        {
            _overlayWindow.Hide();
        }

        _hasLastRect = false;
    }

    private void MarkUnavailable(string reason)
    {
        if (_permanentlyUnavailable)
        {
            return;
        }

        _permanentlyUnavailable = true;
        _permanentUnavailableReason = reason;
        Trace.TraceWarning("FrameFlux WPF native overlay disabled: {0}", reason);
        _overlayUnavailable(reason);
    }

    private void OnOverlayWindowSourceInitialized(object? sender, EventArgs e)
    {
        if (_overlayWindow is null)
        {
            return;
        }

        if (PresentationSource.FromVisual(_overlayWindow) is HwndSource source)
        {
            _overlayHwndSource = source;
            _overlayHwnd = source.Handle;
            var exStyle = GetWindowLongPtr(_overlayHwnd, GwlExStyle).ToInt64();
            exStyle = (exStyle | WsExToolWindow) & ~WsExAppWindow;
            _ = SetWindowLongPtr(_overlayHwnd, GwlExStyle, new IntPtr(exStyle));
            source.AddHook(OverlayWndProc);
        }
    }

    private void OnOverlayWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closingInternally || _ownerClosing || _disposed)
        {
            return;
        }

        e.Cancel = true;
        _owner?.Close();
    }

    private void OnOverlayWindowClosed(object? sender, EventArgs e)
    {
        _windowShown = false;
        _overlayHwnd = IntPtr.Zero;
        _hasLastRect = false;
    }

    private void OnOwnerSourceInitialized(object? sender, EventArgs e)
    {
        EnsureOwnerHwndHook();
        SyncOverlayWindow();
    }

    private void OnOwnerLocationChanged(object? sender, EventArgs e) =>
        SyncOverlayWindow(preferDirectWin32Move: true);

    private void OnOwnerIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        SyncOverlayWindow();

    private void OnOwnerDpiChanged(object sender, DpiChangedEventArgs e) =>
        SyncOverlayWindow();

    private void OnOwnerClosing(object? sender, System.ComponentModel.CancelEventArgs e)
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

    private void OnSyncTrigger(object? sender, EventArgs e) =>
        SyncOverlayWindow();

    private void OnAnchorIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        SyncOverlayWindow();

    private void OnAnchorDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        SyncInheritedProperties();

    private IntPtr OwnerWndProc(
        IntPtr hwnd,
        int msg,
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
        IntPtr hwnd,
        int msg,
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
        var clientPoint = _overlayWindow.PointFromScreen(new Point(screenX, screenY));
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
        FrameworkElement anchor,
        Window owner,
        out Rect visibleRectInOwner,
        out Size fullAnchorSize,
        out Vector clipOffset)
    {
        visibleRectInOwner = default;
        fullAnchorSize = default;
        clipOffset = default;

        if (anchor.ActualWidth < 1d || anchor.ActualHeight < 1d)
        {
            return false;
        }

        if (!anchor.IsDescendantOf(owner))
        {
            return false;
        }

        var toOwner = anchor.TransformToAncestor(owner);
        var fullRect = toOwner.TransformBounds(new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
        var visibleRect = fullRect;

        DependencyObject? current = VisualTreeHelper.GetParent(anchor);
        while (current is not null)
        {
            if (current is Visual visual)
            {
                var visualToOwner = ReferenceEquals(visual, owner)
                    ? Transform.Identity
                    : visual.TransformToAncestor(owner);

                if (visual is FrameworkElement element &&
                    (element.ClipToBounds ||
                     element is ScrollContentPresenter ||
                     ReferenceEquals(element, owner)))
                {
                    if (element.ActualWidth > 0d && element.ActualHeight > 0d)
                    {
                        var elementRect = visualToOwner.TransformBounds(
                            new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                        visibleRect.Intersect(elementRect);
                    }
                }

                var clipGeometry = VisualTreeHelper.GetClip(visual);
                if (clipGeometry is not null)
                {
                    var clipRect = visualToOwner.TransformBounds(clipGeometry.Bounds);
                    visibleRect.Intersect(clipRect);
                }
            }

            if (ReferenceEquals(current, owner))
            {
                break;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        if (visibleRect.IsEmpty || visibleRect.Width < 1d || visibleRect.Height < 1d)
        {
            return false;
        }

        visibleRectInOwner = visibleRect;
        fullAnchorSize = new Size(anchor.ActualWidth, anchor.ActualHeight);
        clipOffset = new Vector(
            Math.Max(0d, visibleRect.X - fullRect.X),
            Math.Max(0d, visibleRect.Y - fullRect.Y));
        return true;
    }

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, nIndex)
            : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8
            ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong)
            : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

    [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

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
