using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Glide.App.Services;
using Glide.Diagnostics.Runtime;

namespace Glide.App.Platform;

/// <summary>
/// Windows-only browser-style frame integration.
///
/// Chromium and Firefox do not place ordinary application Buttons beside a stock OS caption.
/// They draw the top-row controls themselves, then teach Win32 which rectangles semantically are
/// HTMINBUTTON / HTMAXBUTTON / HTCLOSE and which edge pixels are resize borders. That preserves
/// Windows shell behaviour (notably the Windows 11 Snap Layout hover contract) while allowing tabs
/// and arbitrary application UI to occupy the same visual row.
///
/// Glide follows that architecture here. Avalonia owns pixels; Win32 owns non-client semantics.
/// </summary>
internal sealed class WindowsBrowserFrameController : IDisposable
{
    private const int GwlpWndProc = -4;
    private const int GwlStyle = -16;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    private const long WsSysMenu = 0x00080000L;
    private const long WsThickFrame = 0x00040000L;
    private const long WsMinimizeBox = 0x00020000L;
    private const long WsMaximizeBox = 0x00010000L;
    private const uint WsExAppWindow = 0x00040000;
    private const uint WmSetIcon = 0x0080;
    private const int IconSmall = 0;
    private const int IconBig = 1;
    private const int IconSmall2 = 2;
    private const int GclpHIcon = -14;
    private const int GclpHIconSm = -34;
    private const int SmCxIcon = 11;
    private const int SmCyIcon = 12;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;

    private const uint WmNcHitTest = 0x0084;
    private const uint WmNcMouseMove = 0x00A0;
    private const uint WmNcLButtonDown = 0x00A1;
    private const uint WmNcLButtonUp = 0x00A2;
    private const uint WmNcLButtonDblClk = 0x00A3;
    private const uint WmNcMouseLeave = 0x02A2;
    private const uint WmSysCommand = 0x0112;
    private const uint WmSetCursor = 0x0020;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmCtlColorStatic = 0x0138;
    private const uint WmSize = 0x0005;
    private const uint WmEnterSizeMove = 0x0231;
    private const uint WmExitSizeMove = 0x0232;
    private const uint WmSettingChange = 0x001A;
    private const uint WmDisplayChange = 0x007E;
    private const uint WmDpiChanged = 0x02E0;
    private const uint WmAppRefitMaximized = 0x8000 + 0x47;
    private const int SpiSetWorkArea = 0x002F;
    private const int SizeMaximized = 2;
    private const uint MonitorDefaultToNearest = 2;
    private const int VkRButton = 0x02;
    private const int IdcArrow = 32512;

    private const int HtClient = 1;
    private const int HtMinButton = 8;
    private const int HtMaxButton = 9;
    private const int HtClose = 20;

    private const int ScMinimize = 0xF020;
    private const int ScMaximize = 0xF030;
    private const int ScClose = 0xF060;
    private const int ScRestore = 0xF120;

    private const uint TmeLeave = 0x00000002;
    private const uint TmeNonClient = 0x00000010;
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsExNoActivate = 0x08000000;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpHideWindow = 0x0080;

    private readonly Window _window;
    private readonly Button _minimize;
    private readonly Button _maximize;
    private readonly Button _close;
    private readonly IntPtr _hwnd;
    private readonly WndProc _wndProc;
    private readonly IntPtr _previousWndProc;
    private readonly Func<PixelPoint, bool>? _selectionHitTest;
    private readonly Func<int, int, bool> _interactiveAt;
    private readonly Func<PixelPoint, bool>? _imageHitTest;
    private readonly Action? _minimizeAction;
    private readonly Action? _maximizeAction;
    private readonly Action? _closeAction;
    private readonly Action? _nativeResizeStarted;
    private readonly Action? _nativeResizeEnded;
    private readonly Control? _protectedClientChrome;
    private readonly IntPtr _zoomInCursor;
    private readonly IntPtr _zoomOutCursor;
    private int _hotHit = HtClient;
    private int _pressedHit = HtClient;
    private bool _disposed;
    private bool _selectionZoomOutPressed;
    private IntPtr _privacyCurtain;
    private IntPtr _privacyBrush;
    private uint _privacyColor;
    private readonly Win32Properties.CustomWindowStylesCallback _stylesCallback;
    private IntPtr _bigIcon;
    private IntPtr _smallIcon;

    private WindowsBrowserFrameController(Window window, Button minimize, Button maximize, Button close, IntPtr hwnd, Func<PixelPoint, bool>? selectionHitTest, Func<PixelPoint, bool>? imageHitTest, Action? minimizeAction, Action? maximizeAction, Action? closeAction, Action? nativeResizeStarted, Action? nativeResizeEnded, Control? protectedClientChrome)
    {
        _window = window;
        _minimize = minimize;
        _maximize = maximize;
        _close = close;
        _hwnd = hwnd;
        _selectionHitTest = selectionHitTest;
        _imageHitTest = imageHitTest;
        _minimizeAction = minimizeAction;
        _maximizeAction = maximizeAction;
        _closeAction = closeAction;
        _nativeResizeStarted = nativeResizeStarted;
        _nativeResizeEnded = nativeResizeEnded;
        _protectedClientChrome = protectedClientChrome;
        _zoomInCursor = GlideCreateZoomCursor(0);
        _zoomOutCursor = GlideCreateZoomCursor(1);
        _wndProc = WindowProc;
        _interactiveAt = IsInteractiveClientAt;

        // Keep the standard capabilities advertised on the HWND even though the caption pixels are
        // client-drawn. Windows 11 uses these capabilities together with HTMAXBUTTON for Snap Layouts.
        var style = GetWindowLongPtrCompat(_hwnd, GwlStyle).ToInt64();
        style |= WsSysMenu | WsThickFrame | WsMinimizeBox | WsMaximizeBox;
        SetWindowLongPtrCompat(_hwnd, GwlStyle, new IntPtr(style));

        var proc = Marshal.GetFunctionPointerForDelegate(_wndProc);
        _previousWndProc = SetWindowLongPtrCompat(_hwnd, GwlpWndProc, proc);

        // Avalonia rebuilds GWL_STYLE from its own model on every WindowState / ShowInTaskbar /
        // decoration update and, for SystemDecorations="None", strips WS_SYSMENU and WS_THICKFRAME.
        // Setting them once above was therefore undone by the first maximize/restore, leaving a
        // window the shell no longer treats as a normal app window (lost taskbar icon, no Snap
        // Layouts). The styles callback reapplies them on every Avalonia rewrite.
        _stylesCallback = ApplyFrameStyles;
        Win32Properties.AddWindowStylesCallback(_window, _stylesCallback);
        ApplyTaskbarIcons();
    }

    private (uint style, uint exStyle) ApplyFrameStyles(uint style, uint exStyle)
    {
        if (_disposed || _window.WindowState == WindowState.FullScreen) return (style, exStyle);
        style |= (uint)(WsSysMenu | WsThickFrame | WsMinimizeBox | WsMaximizeBox);
        if (_window.ShowInTaskbar) exStyle |= WsExAppWindow;
        return (style, exStyle);
    }

    /// <summary>
    /// Attach Glide's icon to the HWND and its window class at the exact sizes the shell asks for.
    /// The taskbar, Alt+Tab and the jump-list header read these handles, independently of the
    /// scaled bitmap Avalonia derives from the XAML Icon.
    /// </summary>
    public void ApplyTaskbarIcons()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        try
        {
            if (_bigIcon == IntPtr.Zero || _smallIcon == IntPtr.Zero)
            {
                // One extraction per process (per icon size), shared by every window: this used to read and decode the icon
                // resources of the exe twice for EACH new window (every detached tab, every Ctrl+N), on the UI thread, and leaked
                // two more icon handles each time.
                var (big, small) = SharedTaskbarIcons();
                if (_bigIcon == IntPtr.Zero) _bigIcon = big;
                if (_smallIcon == IntPtr.Zero) _smallIcon = small;
            }
            if (_bigIcon != IntPtr.Zero)
            {
                SendMessageW(_hwnd, WmSetIcon, new IntPtr(IconBig), _bigIcon);
                SetClassLongPtrCompat(_hwnd, GclpHIcon, _bigIcon);
            }
            if (_smallIcon != IntPtr.Zero)
            {
                SendMessageW(_hwnd, WmSetIcon, new IntPtr(IconSmall), _smallIcon);
                SendMessageW(_hwnd, WmSetIcon, new IntPtr(IconSmall2), _smallIcon);
                SetClassLongPtrCompat(_hwnd, GclpHIconSm, _smallIcon);
            }
        }
        catch { /* icon attachment is cosmetic */ }
    }

    private static readonly object SharedIconGate = new();
    private static (int Big, int Small, IntPtr BigIcon, IntPtr SmallIcon) _sharedIcons;

    /// <summary>
    /// The process icon at the system's big and small sizes, extracted once and reused. Re-extracted only when the system icon
    /// metrics changed (a DPI / display change), and only an icon that was actually found is cached, so a failed extraction retries.
    /// </summary>
    internal static (IntPtr Big, IntPtr Small) SharedTaskbarIcons()
    {
        lock (SharedIconGate)
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return (IntPtr.Zero, IntPtr.Zero);
            var big = GetSystemMetrics(SmCxIcon);
            var small = GetSystemMetrics(SmCxSmIcon);
            if (_sharedIcons.Big != big || _sharedIcons.Small != small) _sharedIcons = (big, small, IntPtr.Zero, IntPtr.Zero);
            if (_sharedIcons.BigIcon == IntPtr.Zero)
                _sharedIcons.BigIcon = ExtractIcon(exe, big, GetSystemMetrics(SmCyIcon));
            if (_sharedIcons.SmallIcon == IntPtr.Zero)
                _sharedIcons.SmallIcon = ExtractIcon(exe, small, GetSystemMetrics(SmCySmIcon));
            return (_sharedIcons.BigIcon, _sharedIcons.SmallIcon);
        }
    }

    private static IntPtr ExtractIcon(string path, int cx, int cy)
    {
        var icons = new IntPtr[1];
        var ids = new uint[1];
        return PrivateExtractIconsW(path, 0, cx, cy, icons, ids, 1, 0) == 1 ? icons[0] : IntPtr.Zero;
    }

    public static WindowsBrowserFrameController? TryAttach(Window window, Button minimize, Button maximize, Button close, Func<PixelPoint, bool>? selectionHitTest = null, Func<PixelPoint, bool>? imageHitTest = null, Action? minimizeAction = null, Action? maximizeAction = null, Action? closeAction = null, Action? nativeResizeStarted = null, Action? nativeResizeEnded = null, Control? protectedClientChrome = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var platform = window.TryGetPlatformHandle();
        if (platform is null || platform.Handle == IntPtr.Zero ||
            !string.Equals(platform.HandleDescriptor, "HWND", StringComparison.OrdinalIgnoreCase))
            return null;

        try { return new WindowsBrowserFrameController(window, minimize, maximize, close, platform.Handle, selectionHitTest, imageHitTest, minimizeAction, maximizeAction, closeAction, nativeResizeStarted, nativeResizeEnded, protectedClientChrome); }
        catch { return null; }
    }

    /// <summary>
    /// Idle cursor auto-hide. Avalonia only applies its cursor when Windows sends WM_SETCURSOR, which does not happen
    /// while the pointer is still, and this subclass (zoom magnifier) can answer WM_SETCURSOR before Avalonia does.
    /// While hidden, WM_SETCURSOR over the client area answers SetCursor(NULL); hiding applies at once when the pointer
    /// is over this window. Showing: the next pointer message restores the normal cursor.
    /// </summary>
    public void SetIdleCursorHidden(bool hidden)
    {
        if (_disposed || _idleCursorHidden == hidden) return;
        _idleCursorHidden = hidden;
        if (!GetCursorPos(out var p)) return;
        var under = WindowFromPoint(p);
        if (under == IntPtr.Zero || (under != _hwnd && GetAncestor(under, GaRoot) != _hwnd)) return;
        if (hidden) { if (IdleCursorHideHitTest?.Invoke(new PixelPoint(p.X, p.Y)) != false) SetCursor(IntPtr.Zero); }
        else SendMessageW(_hwnd, WmSetCursor, _hwnd, new IntPtr(HtClient | (0x0200 << 16)));
    }

    private bool _idleCursorHidden;

    /// <summary>Screen-pixel predicate: true only over the bare picture. Elsewhere WM_SETCURSOR falls through so the normal cursor shows.</summary>
    public Func<PixelPoint, bool>? IdleCursorHideHitTest { get; set; }
    private const uint GaRoot = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    public void SetSelectionZoomOutPressed(bool pressed)
    {
        if (_disposed) return;
        _selectionZoomOutPressed = pressed;
        RefreshZoomCursorAtPointer();
    }

    /// <summary>
    /// Reassert the native frame capabilities after a hidden warm window is shown again.
    /// Windows can stop offering Snap Layouts for a custom-framed HWND after a Hide/Show
    /// transition unless the style and non-client frame are refreshed.
    /// </summary>
    public void RefreshForWarmRestore()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        try
        {
            var style = GetWindowLongPtrCompat(_hwnd, GwlStyle).ToInt64();
            style |= WsSysMenu | WsThickFrame | WsMinimizeBox | WsMaximizeBox;
            SetWindowLongPtrCompat(_hwnd, GwlStyle, new IntPtr(style));
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoSize | SwpNoMove | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
        catch { /* frame style restore is cosmetic; the window keeps working */ }
        ApplyTaskbarIcons();
    }

    /// <summary>Cover the client area of a warm HWND before it is shown.</summary>
    public void ShowPrivacyCurtain(uint rgb)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        try
        {
            HidePrivacyCurtain();
            _privacyColor = rgb;
            _privacyBrush = CreateSolidBrush(new IntPtr((int)rgb));
            _privacyCurtain = CreateWindowExW(WsExNoActivate, "STATIC", "", WsChild | WsVisible,
                0, 0, 0, 0, _hwnd, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            ResizePrivacyCurtain(show: true);
        }
        catch { HidePrivacyCurtain(); }
    }

    public void HidePrivacyCurtain()
    {
        if (_privacyCurtain != IntPtr.Zero)
        {
            try { DestroyWindow(_privacyCurtain); } catch { /* best-effort teardown; the resource may already be closed */ }
            _privacyCurtain = IntPtr.Zero;
        }
        if (_privacyBrush != IntPtr.Zero)
        {
            try { DeleteObject(_privacyBrush); } catch { /* best-effort teardown; the resource may already be closed */ }
            _privacyBrush = IntPtr.Zero;
        }
    }

    private void ResizePrivacyCurtain(bool show)
    {
        if (_privacyCurtain == IntPtr.Zero || !GetClientRect(_hwnd, out var client)) return;
        SetWindowPos(_privacyCurtain, IntPtr.Zero, 0, 0, client.Right - client.Left, client.Bottom - client.Top,
            SwpNoMove | SwpNoActivate | (show ? SwpShowWindow : SwpHideWindow));
    }

    private void RefreshZoomCursorAtPointer()
    {
        if (!GetCursorPos(out var cursorPoint)) return;
        var screenPoint = new PixelPoint(cursorPoint.X, cursorPoint.Y);
        var rightDown = (GetKeyState(VkRButton) & 0x8000) != 0;

        if (_selectionZoomOutPressed && rightDown && _imageHitTest?.Invoke(screenPoint) == true && _zoomOutCursor != IntPtr.Zero)
        {
            SetCursor(_zoomOutCursor);
            return;
        }

        if (_selectionHitTest?.Invoke(screenPoint) == true && _zoomInCursor != IntPtr.Zero)
        {
            SetCursor(_zoomInCursor);
            return;
        }

        var arrow = LoadCursor(IntPtr.Zero, new IntPtr(IdcArrow));
        if (arrow != IntPtr.Zero) SetCursor(arrow);
    }

    private IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        // This delegate is a reverse P/Invoke boundary. A managed exception escaping it can tear down
        // the entire process before Avalonia's normal exception handling sees anything. Keep this as
        // a no-throw boundary and persist the offending Win32 message first.
        try
        {
        switch (message)
        {
            case WmSize:
                ResizePrivacyCurtain(show: true);
                // With SystemDecorations="None" Avalonia does not let Windows size the maximized
                // HWND; it SetWindowPos()es it to the WorkingArea of its *cached* Screen object right
                // after this message. That cache is only invalidated by WM_DISPLAYCHANGE, so after a
                // rotation/resolution change (where Explorer moves the taskbar and updates rcWork
                // later) or a plain taskbar move, maximize lands on the old, e.g. portrait, rect while
                // WS_MAXIMIZE is set. Re-check against the live monitor work area once Avalonia is done.
                if (wParam.ToInt64() == SizeMaximized)
                    PostMessageW(_hwnd, WmAppRefitMaximized, IntPtr.Zero, IntPtr.Zero);
                break;
            case WmAppRefitMaximized:
                RefitMaximizedToLiveWorkArea();
                return IntPtr.Zero;
            case WmDisplayChange:
            case WmDpiChanged:
            case WmSettingChange when wParam.ToInt64() == SpiSetWorkArea:
            {
                var result = CallWindowProcW(_previousWndProc, hwnd, message, wParam, lParam);
                ScheduleWorkAreaResync();
                return result;
            }
            case WmCtlColorStatic when lParam == _privacyCurtain && _privacyBrush != IntPtr.Zero:
                SetBkColor(wParam, _privacyColor);
                return _privacyBrush;
            case WmSetCursor:
            {
                if (_idleCursorHidden && (unchecked((long)lParam) & 0xFFFF) == HtClient &&
                    (IdleCursorHideHitTest is not { } hideTest || (GetCursorPos(out var hidePoint) && hideTest(new PixelPoint(hidePoint.X, hidePoint.Y)))))
                {
                    SetCursor(IntPtr.Zero);
                    return new IntPtr(1);
                }
                // Legacy 1.2.125 path: let Win32 own the +/- magnifier. Cursor movement is then
                // composed by Windows and never causes an Avalonia property/layout/render update.
                if ((unchecked((long)lParam) & 0xFFFF) == HtClient && GetCursorPos(out var cursorPoint))
                {
                    var screenPoint = new PixelPoint(cursorPoint.X, cursorPoint.Y);
                    var rightDown = (GetKeyState(VkRButton) & 0x8000) != 0;
                    if (!rightDown) _selectionZoomOutPressed = false;

                    // A right-click zoom consumes the rectangle immediately on PointerPressed. Keep
                    // the native minus magnifier latched independently until the button comes up so
                    // visual feedback exactly matches legacy without changing gesture/capture logic.
                    if (_selectionZoomOutPressed && rightDown && _imageHitTest?.Invoke(screenPoint) == true)
                    {
                        if (_zoomOutCursor != IntPtr.Zero)
                        {
                            SetCursor(_zoomOutCursor);
                            return new IntPtr(1);
                        }
                    }
                    else if (_selectionHitTest?.Invoke(screenPoint) == true && _zoomInCursor != IntPtr.Zero)
                    {
                        SetCursor(_zoomInCursor);
                        return new IntPtr(1);
                    }
                }
                break;
            }
            case WmRButtonUp:
                SetSelectionZoomOutPressed(false);
                break;

            case WmEnterSizeMove:
                // Any client gesture must yield completely to the native sizing loop.
                _pressedHit = HtClient;
                ClearVisualState();
                // Invoke synchronously: WM_ENTERSIZEMOVE starts a modal Win32 loop and a dispatcher
                // post may not run until that loop has already ended. MainWindow needs the guard set
                // before the first WM_SIZING/mouse movement so routed image/overlay gestures cannot
                // race the native resize operation.
                try { _nativeResizeStarted?.Invoke(); } catch { /* a callback threw; it must not break native resize handling */ }
                break;

            case WmExitSizeMove:
                // WM_EXITSIZEMOVE is the authoritative end of the Win32 modal resize loop.
                // Avalonia can otherwise retain stale secondary-button/capture state into the next
                // PointerPressed, which is perceived as a left click becoming a right click.
                _pressedHit = HtClient;
                ClearVisualState();
                Dispatcher.UIThread.Post(() => RunGuarded(() => _nativeResizeEnded?.Invoke(), "resize_ended"), DispatcherPriority.Input);
                break;
            case WmNcHitTest:
            {
                var x = GetSignedLowWord(lParam);
                var y = GetSignedHighWord(lParam);
                if (!TryBuildHitTestInput(out var input)) break;

                // In fullscreen the absolute top-right physical pixels are owned natively rather than relying only on
                // Avalonia layout (corner close across DPI / auto-hide timing). Prefer the actual cursor position over
                // the packed LPARAM there: robust on mixed/negative-coordinate multi-monitor desktops.
                if (input.Mode == FrameWindowMode.FullScreen && GetCursorPos(out var fullscreenCursor))
                {
                    x = fullscreenCursor.X;
                    y = fullscreenCursor.Y;
                }

                var decision = BrowserFrameHitTestPolicy.Decide(input, x, y, _interactiveAt);
                if (decision.Code != BrowserFrameHitTestPolicy.Defer)
                {
                    TraceTopEdgeHitTest(input, x, y, decision.Code, decision.Reason);
                    return new IntPtr(decision.Code);
                }
                if (LiveDiagnosticTrace.IsEnabled && BrowserFrameHitTestPolicy.IsInTopBand(input, y))
                {
                    // Record what the previous procedure (Avalonia -> DefWindowProc) answered for the top band.
                    var deferred = CallWindowProcW(_previousWndProc, hwnd, message, wParam, lParam);
                    TraceTopEdgeHitTest(input, x, y, (int)deferred.ToInt64(), decision.Reason);
                    return deferred;
                }
                break;
            }

            case WmNcMouseMove:
            {
                var hit = wParam.ToInt32();
                if (IsCaptionButtonHit(hit))
                {
                    SetHot(hit);
                    RequestNonClientMouseLeave();
                    return IntPtr.Zero;
                }
                ClearVisualState();
                break;
            }

            case WmNcMouseLeave:
                ClearVisualState();
                return IntPtr.Zero;

            case WmNcLButtonDown:
            {
                var hit = wParam.ToInt32();
                if (IsCaptionButtonHit(hit))
                {
                    LiveDiagnosticTrace.Write("win32", "nc_button_down", new { hit, message = "WM_NCLBUTTONDOWN" });
                    _pressedHit = hit;
                    SetHot(hit);
                    SetPressed(hit, true);
                    return IntPtr.Zero;
                }
                break;
            }

            case WmNcLButtonDblClk:
                if (IsCaptionButtonHit(wParam.ToInt32())) return IntPtr.Zero;
                break;

            case WmNcLButtonUp:
            {
                var hit = wParam.ToInt32();
                var pressed = _pressedHit;
                _pressedHit = HtClient;
                SetPressed(pressed, false);
                if (IsCaptionButtonHit(pressed))
                {
                    LiveDiagnosticTrace.Write("win32", "nc_button_up", new { pressed, hit, dispatch = pressed == hit });
                    SetHot(hit);
                    if (pressed == hit) DispatchSystemButton(pressed);
                    return IntPtr.Zero;
                }
                break;
            }
        }

        return CallWindowProcW(_previousWndProc, hwnd, message, wParam, lParam);
    
        }
        catch (Exception ex)
        {
            LiveDiagnosticTrace.WriteException("win32", "window_proc_exception", ex, new
            {
                hwnd = hwnd.ToInt64(),
                message = $"0x{message:X4}",
                wParam = wParam.ToInt64(),
                lParam = lParam.ToInt64(),
                windowState = _window.WindowState.ToString()
            });
            try { return CallWindowProcW(_previousWndProc, hwnd, message, wParam, lParam); }
            catch { return IntPtr.Zero; }
        }
    }
    private void ScheduleWorkAreaResync()
    {
        // Explorer re-docks the taskbar asynchronously after a display change, so rcWork can still
        // be transitional when WM_DISPLAYCHANGE arrives. Resync now and again once it has settled.
        foreach (var delayMs in new[] { 0, 300, 1200 })
        {
            DispatcherTimer.RunOnce(() => RunGuarded(() =>
            {
                if (_disposed) return;
                InvalidateAvaloniaScreenCache();
                RefitMaximizedToLiveWorkArea();
            }, "work_area_resync"), TimeSpan.FromMilliseconds(Math.Max(1, delayMs)));
        }
    }

    /// <summary>
    /// 5.2.9: runs a callback posted from the window procedure. A failure is noted in crash.log and dropped; it must not
    /// end Glide.
    /// </summary>
    private static void RunGuarded(Action action, string name)
    {
        try { action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecoveredErrorLog.Note("window_frame_callback_failed", ex, name);
        }
    }

    private void InvalidateAvaloniaScreenCache()
    {
        // Avalonia only refreshes its monitor cache on WM_DISPLAYCHANGE (it ignores SPI_SETWORKAREA).
        // Forwarding a synthetic one straight to its WndProc is side-effect free and makes the next
        // Avalonia maximize use the current work area.
        try { CallWindowProcW(_previousWndProc, _hwnd, WmDisplayChange, IntPtr.Zero, IntPtr.Zero); } catch { /* best-effort teardown; the resource may already be closed */ }
    }

    private void RefitMaximizedToLiveWorkArea()
    {
        if (_disposed || _hwnd == IntPtr.Zero || _window.WindowState == WindowState.FullScreen || !IsZoomed(_hwnd)) return;
        var monitor = MonitorFromWindow(_hwnd, MonitorDefaultToNearest);
        var info = new NativeMonitorInfo { cbSize = (uint)Marshal.SizeOf<NativeMonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref info) || !GetWindowRect(_hwnd, out var rect)) return;
        var work = info.rcWork;
        if (rect.Left == work.Left && rect.Top == work.Top && rect.Right == work.Right && rect.Bottom == work.Bottom) return;
        LiveDiagnosticTrace.Write("win32", "maximized_refit", new
        {
            from = $"{rect.Left},{rect.Top},{rect.Right},{rect.Bottom}",
            to = $"{work.Left},{work.Top},{work.Right},{work.Bottom}"
        });
        InvalidateAvaloniaScreenCache();
        SetWindowPos(_hwnd, IntPtr.Zero, work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top,
            SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>Gathers the native inputs of the WM_NCHITTEST decision (<see cref="BrowserFrameHitTestPolicy"/>).</summary>
    private bool TryBuildHitTestInput(out FrameHitTestInput input)
    {
        input = default;
        if (!GetWindowRect(_hwnd, out var rect)) return false;
        var window = new PixelRect(rect.Left, rect.Top, Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top));
        var scale = _window.RenderScaling;
        if (_window.WindowState == WindowState.FullScreen)
        {
            input = new FrameHitTestInput(FrameWindowMode.FullScreen, window, rect.Top, scale);
            return true;
        }
        var zoomed = IsZoomed(_hwnd);
        var monitorTop = rect.Top;
        if (zoomed)
        {
            // Only a maximized HWND can sit partly above its monitor; the monitor query is skipped otherwise.
            var monitor = MonitorFromWindow(_hwnd, MonitorDefaultToNearest);
            var info = new NativeMonitorInfo { cbSize = (uint)Marshal.SizeOf<NativeMonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfoW(monitor, ref info)) monitorTop = info.rcMonitor.Top;
        }
        input = new FrameHitTestInput(
            zoomed ? FrameWindowMode.Maximized : FrameWindowMode.Normal,
            window, monitorTop, scale,
            ScreenRectOf(_protectedClientChrome), ScreenRectOf(_close), ScreenRectOf(_maximize), ScreenRectOf(_minimize));
        return true;
    }

    private PixelRect? ScreenRectOf(Control? control)
    {
        if (control is null || !control.IsVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0) return null;
        return BrowserFrameHitTestPolicy.ScreenRect(control.PointToScreen(new Point(0, 0)), control.Bounds.Size, _window.RenderScaling);
    }

    private int _lastTracedHit = -1;
    private int _lastTracedY = int.MinValue;
    private string? _lastTracedReason;

    /// <summary>
    /// Opt-in trace of top-edge hit testing: one line whenever the answer, the rule or the row changes (never per
    /// identical mouse move), so a hover that flickers between client and non-client shows up as alternating lines.
    /// </summary>
    private void TraceTopEdgeHitTest(in FrameHitTestInput input, int x, int y, int hit, string reason)
    {
        if (!LiveDiagnosticTrace.IsEnabled || !BrowserFrameHitTestPolicy.IsInTopBand(input, y)) return;
        if (hit == _lastTracedHit && y == _lastTracedY && ReferenceEquals(reason, _lastTracedReason)) return;
        _lastTracedHit = hit;
        _lastTracedY = y;
        _lastTracedReason = reason;
        LiveDiagnosticTrace.Write("win32", "nchittest_top", new
        {
            x,
            y,
            rowFromTop = y - input.Window.Y,
            hit,
            reason,
            mode = input.Mode.ToString(),
            window = $"{input.Window.X},{input.Window.Y},{input.Window.Right},{input.Window.Bottom}",
            monitorTop = input.MonitorTop,
            scaling = input.Scaling
        });
    }

    private bool IsInteractiveClientAt(int screenX, int screenY)
    {
        try
        {
            var client = _window.PointToClient(new PixelPoint(screenX, screenY));
            for (var current = Avalonia.Input.InputExtensions.InputHitTest(_window, client) as Visual; current is not null; current = Avalonia.VisualTree.VisualExtensions.GetVisualParent(current))
            {
                if (current is Button) return true;
                if (current is StyledElement styled && (styled.Classes.Contains("glideTab") || styled.Classes.Contains("tabHit"))) return true;
                if (ReferenceEquals(current, _window)) break;
            }
        }
        catch { /* hit testing is best effort; fall back to the normal resize band */ }
        return false;
    }

    private void DispatchSystemButton(int hit)
    {
        // Keep native HT* semantics for Windows 11 hover/Snap behaviour, but let Glide decide the
        // click action. This is what makes caption buttons user-configurable without sacrificing
        // the browser-style non-client integration.
        var action = hit switch
        {
            HtMinButton => _minimizeAction,
            HtMaxButton => _maximizeAction,
            HtClose => _closeAction,
            _ => null
        };
        if (action is not null)
        {
            LiveDiagnosticTrace.Write("win32", "caption_action_dispatch", new { hit });
            Action run = action;
            Dispatcher.UIThread.Post(() => RunGuarded(run, "caption_action"));
            return;
        }

        var command = hit switch
        {
            HtMinButton => ScMinimize,
            HtMaxButton => IsZoomed(_hwnd) ? ScRestore : ScMaximize,
            HtClose => ScClose,
            _ => 0
        };
        if (command != 0) PostMessageW(_hwnd, WmSysCommand, new IntPtr(command), IntPtr.Zero);
    }

    private void SetHot(int hit)
    {
        if (_hotHit == hit) return;
        RemoveClass(_minimize, "nativeHot");
        RemoveClass(_maximize, "nativeHot");
        RemoveClass(_close, "nativeHot");
        _hotHit = hit;
        var button = ButtonForHit(hit);
        if (button is not null && !button.Classes.Contains("nativeHot")) button.Classes.Add("nativeHot");
    }

    private void SetPressed(int hit, bool pressed)
    {
        var button = ButtonForHit(hit);
        if (button is null) return;
        if (pressed)
        {
            if (!button.Classes.Contains("nativePressed")) button.Classes.Add("nativePressed");
        }
        else RemoveClass(button, "nativePressed");
    }

    private void ClearVisualState()
    {
        _hotHit = HtClient;
        _pressedHit = HtClient;
        RemoveClass(_minimize, "nativeHot");
        RemoveClass(_maximize, "nativeHot");
        RemoveClass(_close, "nativeHot");
        RemoveClass(_minimize, "nativePressed");
        RemoveClass(_maximize, "nativePressed");
        RemoveClass(_close, "nativePressed");
    }

    private Button? ButtonForHit(int hit) => hit switch
    {
        HtMinButton => _minimize,
        HtMaxButton => _maximize,
        HtClose => _close,
        _ => null
    };

    private static bool IsCaptionButtonHit(int hit) => hit is HtMinButton or HtMaxButton or HtClose;

    private void RequestNonClientMouseLeave()
    {
        var track = new NativeTrackMouseEvent
        {
            cbSize = (uint)Marshal.SizeOf<NativeTrackMouseEvent>(),
            dwFlags = TmeLeave | TmeNonClient,
            hwndTrack = _hwnd,
            dwHoverTime = 0
        };
        TrackMouseEventNative(ref track);
    }

    private static void RemoveClass(Control control, string name)
    {
        while (control.Classes.Remove(name)) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        HidePrivacyCurtain();
        ClearVisualState();
        try { Win32Properties.RemoveWindowStylesCallback(_window, _stylesCallback); } catch { /* best-effort teardown; the resource may already be closed */ }
        if (_hwnd != IntPtr.Zero && _previousWndProc != IntPtr.Zero)
        {
            try { SetWindowLongPtrCompat(_hwnd, GwlpWndProc, _previousWndProc); } catch { /* best-effort teardown; the resource may already be closed */ }
        }
        if (_zoomInCursor != IntPtr.Zero) DestroyCursor(_zoomInCursor);
        if (_zoomOutCursor != IntPtr.Zero) DestroyCursor(_zoomOutCursor);
        // The HWND may still reference these through WM_GETICON until it is destroyed; the handles
        // are tiny and process-lifetime, so they are intentionally not destroyed here.
        GC.KeepAlive(_wndProc);
    }

    private static int GetSignedLowWord(IntPtr value) => unchecked((short)((long)value & 0xFFFF));
    private static int GetSignedHighWord(IntPtr value) => unchecked((short)(((long)value >> 16) & 0xFFFF));

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public uint cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeTrackMouseEvent
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CallWindowProcW(IntPtr previous, IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hwnd, int index);

    private static IntPtr SetWindowLongPtrCompat(IntPtr hwnd, int index, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hwnd, index, value) : new IntPtr(SetWindowLong32(hwnd, index, value.ToInt32()));

    private static IntPtr GetWindowLongPtrCompat(IntPtr hwnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, index) : new IntPtr(GetWindowLong32(hwnd, index));

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateSolidBrush(IntPtr colorRef);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr objectHandle);

    [DllImport("gdi32.dll")]
    private static extern uint SetBkColor(IntPtr hdc, uint colorRef);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIconsW(string file, int index, int cx, int cy, IntPtr[] icons, uint[] ids, uint count, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern IntPtr SetClassLongPtr64(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "SetClassLongW")]
    private static extern uint SetClassLong32(IntPtr hwnd, int index, uint value);

    private static IntPtr SetClassLongPtrCompat(IntPtr hwnd, int index, IntPtr value) =>
        IntPtr.Size == 8 ? SetClassLongPtr64(hwnd, index, value) : new IntPtr(SetClassLong32(hwnd, index, (uint)value.ToInt32()));

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref NativeMonitorInfo info);

    [DllImport("user32.dll", EntryPoint = "TrackMouseEvent")]
    private static extern bool TrackMouseEventNative(ref NativeTrackMouseEvent trackEvent);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyCursor(IntPtr cursor);

    [DllImport("Glide.Native", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr GlideCreateZoomCursor(int zoomOut);
}
