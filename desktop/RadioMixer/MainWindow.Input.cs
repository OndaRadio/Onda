using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Threading;

namespace RadioMixer;

public partial class MainWindow
{
    // Inherit one input-mode flag across every button, including dynamically
    // created playlist rows. Never clear actual focus when switching windows.
    public static readonly DependencyProperty KeyboardCuesProperty = DependencyProperty.RegisterAttached(
        "KeyboardCues", typeof(bool), typeof(MainWindow),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetKeyboardCues(DependencyObject target) => (bool)target.GetValue(KeyboardCuesProperty);

    private void SetKeyboardCues(bool visible)
    {
        if (GetKeyboardCues(this) != visible) SetValue(KeyboardCuesProperty, visible);
    }

    internal bool CheckMonitorInTest { get; init; }
    private void ConfigureWindowInput()
    {
        var minimum = new Size(MinWidth, MinHeight);
        SourceInitialized += (_, _) =>
        {
            var source = (HwndSource)PresentationSource.FromVisual(this);
            ConfigureMediaKeys(source);
            source.AddHook(WindowSizing);
            if (_isolated && !CheckMonitorInTest) return;
            void FitMonitor(bool initial = false)
            {
                if (_mini || WindowState == WindowState.Minimized || !TryMonitor(source.Handle, out var monitor)) return;
                var dpi = VisualTreeHelper.GetDpi(this);
                double width = monitor.Work.Width / dpi.DpiScaleX, height = monitor.Work.Height / dpi.DpiScaleY;
                double minWidth = Math.Min(minimum.Width, width), minHeight = Math.Min(minimum.Height, height);
                if (MinWidth != minWidth) MinWidth = minWidth;
                if (MinHeight != minHeight) MinHeight = minHeight;
                if (!initial) return;
                Width = Math.Clamp(Width, MinWidth, Math.Max(MinWidth, width * .92));
                Height = Math.Clamp(Height, MinHeight, Math.Max(MinHeight, height * .90));
            }
            FitMonitor(true);
            LocationChanged += (_, _) => FitMonitor();
            DpiChanged += (_, _) => FitMonitor();
            StateChanged += (_, _) => FitMonitor();
        };
        MiniPanel.IsVisibleChanged += (_, _) => UpdateChrome();
        UpdateChrome();

        foreach (var slider in new[] { Volume, MiniVolume })
        {
            slider.PreviewMouseLeftButtonDown += StartVolume;
            slider.PreviewMouseMove += DragVolume;
            slider.PreviewMouseLeftButtonUp += ReleaseVolume;
            slider.PreviewMouseWheel += WheelVolume;
            slider.LostMouseCapture += (_, _) => { if (_volumeDrag == slider) EndVolume(); };
        }
        _hintTime.Tick += (_, _) => HideVolumeHint();
        _scrollTimer.Tick += (_, _) => ScrollFrame();
        ConfigureTrackGestures();
        ConfigureSidebarDrag();
        // Some mouse drivers expose the thumb buttons as browser commands.
        CommandBindings.Add(new CommandBinding(NavigationCommands.BrowseBack, (_, e) => { BrowseButton(false); e.Handled = true; }));
        CommandBindings.Add(new CommandBinding(NavigationCommands.BrowseForward, (_, e) => { BrowseButton(true); e.Handled = true; }));
        PreviewMouseDown += (_, _) => { SetKeyboardCues(false); ClearProgressFocus(); };
        PreviewTouchDown += (_, _) => { SetKeyboardCues(false); ClearProgressFocus(); };
        PreviewMouseDown += ScrollPress;
        PreviewMouseMove += (_, e) => { if (_scrollTarget != null) ScrollPointer(Pointer(e, InputHints).Y); };
        PreviewMouseUp += ScrollRelease;
        PreviewMouseWheel += (_, _) => StopAutoScroll();
        LostMouseCapture += (_, _) => { if (!IsMouseCaptured) StopAutoScroll(); };
        Deactivated += (_, _) => { SetKeyboardCues(false); CancelInput(); };
        Closing += (_, _) => CancelInput();
    }

    // Routed-event checks use points inside the off-screen test window only.
    internal Point TestPointer { get; set; }
    private Point Pointer(MouseEventArgs e, UIElement target) =>
        _isolated ? InputHints.TranslatePoint(TestPointer, target) : e.GetPosition(target);

    // Let Windows handle the caption gesture (restore-on-drag, snap, double click).
    // WPF scales Surface independently of DPI, while WindowChrome expects window DIPs.
    private void UpdateChrome() => ApplyChrome(WindowState == WindowState.Maximized);
    private void ApplyChrome(bool maximized)
    {
        var chrome = WindowChrome.GetWindowChrome(this);
        if (chrome == null || LayoutZoom == null || TitleRow == null) return;
        double edge = _mini || maximized ? 0 : 6;
        Frame.BorderThickness = new Thickness(maximized ? 0 : 1);
        chrome.ResizeBorderThickness = new Thickness(edge);
        chrome.CaptionHeight = _mini ? 0 : Frame.BorderThickness.Top + TitleRow.Height.Value * LayoutZoom.ScaleY - edge;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public PixelRect Display, Work;
        public int Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct PixelPoint(int X, int Y);
    [StructLayout(LayoutKind.Sequential)]
    internal struct SizingInfo
    {
        public PixelPoint Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack;
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(PixelPoint point, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern bool IsZoomed(nint hwnd);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition
    {
        public nint Window, After;
        public int X, Y, Width, Height;
        public uint Flags;
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    private static bool TryMonitor(nint hwnd, out MonitorInfo info)
    {
        const uint nearest = 2;
        info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfo(MonitorFromWindow(hwnd, nearest), ref info) && info.Work.Width > 0 && info.Work.Height > 0;
    }

    // Both rectangles are native pixels. The maximized origin is relative to the
    // selected monitor, even when it is above or to the left of the primary.
    internal static SizingInfo WorkAreaBounds(SizingInfo bounds, PixelRect display, PixelRect work, Size minimum, DpiScale dpi)
    {
        bounds.MaxPosition = new(work.Left - display.Left, work.Top - display.Top);
        bounds.MaxSize = new(work.Width, work.Height);
        bounds.MinTrack = new(Math.Min(work.Width, (int)Math.Ceiling(minimum.Width * dpi.DpiScaleX)),
            Math.Min(work.Height, (int)Math.Ceiling(minimum.Height * dpi.DpiScaleY)));
        bounds.MaxTrack = new(Math.Max(work.Width, bounds.MaxTrack.X), Math.Max(work.Height, bounds.MaxTrack.Y));
        return bounds;
    }
    private nint WindowSizing(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int getMinMaxInfo = 0x0024, windowPosChanging = 0x0046;
        if (_mini || lParam == 0) return 0;
        if (message == windowPosChanging && IsZoomed(hwnd) && !IsIconic(hwnd))
        {
            // USER32 may compensate ptMaxSize a second time for a larger secondary
            // screen. Correct the final native placement, before WPF lays out the
            // client. The proposed top-left identifies the destination even when
            // the extra width would put the center on an adjacent monitor.
            const uint noSize = 1, noMove = 2, nearest = 2;
            var pos = Marshal.PtrToStructure<WindowPosition>(lParam);
            if ((pos.Flags & (noSize | noMove)) == (noSize | noMove)) return 0;
            var monitorId = (pos.Flags & noMove) != 0 ? MonitorFromWindow(hwnd, nearest)
                : MonitorFromPoint(new PixelPoint(pos.X + 32, pos.Y + 32), nearest);
            // A move-only transfer between monitors still needs a new work
            // area. Leave same-screen move-only operations (e.g. drag restore)
            // and changes to Z order alone.
            if ((pos.Flags & noSize) != 0 && monitorId == MonitorFromWindow(hwnd, nearest)) return 0;
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitorId, ref info) && info.Work.Width > 0 && info.Work.Height > 0)
            {
                if ((pos.Flags & noMove) == 0) { pos.X = info.Work.Left; pos.Y = info.Work.Top; }
                pos.Flags &= ~noSize;
                pos.Width = info.Work.Width;
                pos.Height = info.Work.Height;
                Marshal.StructureToPtr(pos, lParam, false);
            }
            return 0;
        }
        if (message != getMinMaxInfo || !TryMonitor(hwnd, out var monitor)) return 0;
        var bounds = WorkAreaBounds(Marshal.PtrToStructure<SizingInfo>(lParam), monitor.Display, monitor.Work,
            new Size(MinWidth, MinHeight), VisualTreeHelper.GetDpi(this));
        Marshal.StructureToPtr(bounds, lParam, false);
        handled = true;
        return 0;
    }

    private Slider? _volumeDrag;
    private readonly DispatcherTimer _hintTime = new() { Interval = TimeSpan.FromMilliseconds(850) };
    private int _wheelRemainder;
    private void StartVolume(object sender, MouseButtonEventArgs e)
    {
        var slider = (Slider)sender;
        e.Handled = true;
        if (!_ready || _shutting || GameAudio || !slider.IsVisible || slider.ActualWidth <= 12) return;
        if (!_isolated)
        {
            slider.Focus();
            if (!slider.CaptureMouse()) return;
        }
        _volumeDrag = slider;
        PositionVolume(slider, Pointer(e, slider).X);
    }
    private void DragVolume(object sender, MouseEventArgs e)
    {
        if (_volumeDrag is not { } slider || sender != slider) return;
        if (GameAudio || !slider.IsVisible) { EndVolume(); e.Handled = true; return; }
        if (!_isolated && e.LeftButton != MouseButtonState.Pressed) { EndVolume(); return; }
        PositionVolume(slider, Pointer(e, slider).X);
        e.Handled = true;
    }
    private void ReleaseVolume(object sender, MouseButtonEventArgs e)
    {
        if (_volumeDrag is not { } slider || sender != slider) return;
        if (GameAudio || !slider.IsVisible) { EndVolume(); e.Handled = true; return; }
        PositionVolume(slider, Pointer(e, slider).X);
        EndVolume();
        e.Handled = true;
    }
    private void EndVolume()
    {
        var slider = _volumeDrag;
        _volumeDrag = null;
        if (slider?.IsMouseCaptured == true) slider.ReleaseMouseCapture();
        HideVolumeHint();
    }
    private void HideVolumeHint()
    {
        _hintTime.Stop();
        VolumeHint.Visibility = Visibility.Collapsed;
    }
    private void PositionVolume(Slider slider, double x)
    {
        if (!_ready || _shutting || GameAudio || !slider.IsVisible) return;
        // A click on the thumb itself must be as exact as a drag on the rail.
        const double inset = 6;
        double track = slider.ActualWidth - 2 * inset;
        if (track <= 0) return;
        SetVolumeLevel(slider, VolumeScale.FromPercent(100 * (x - inset) / track));
    }
    private void WheelVolume(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        var slider = (Slider)sender;
        if (!_ready || _shutting || GameAudio || !slider.IsVisible) return;
        _wheelRemainder += e.Delta;
        int steps = _wheelRemainder / Mouse.MouseWheelDeltaForOneLine;
        _wheelRemainder %= Mouse.MouseWheelDeltaForOneLine;
        if (steps != 0) SetVolumeLevel(slider, VolumeScale.Step(Volume.Value, steps));
    }
    private bool AdjustVolumeKey(KeyEventArgs e, ModifierKeys modifiers)
    {
        var slider = _mini ? MiniVolume : Volume;
        bool isOnVolumeSlider = false;
        bool blockedParent = false;
        // Keep caret movement, seeking, drop-downs and the search tabs' own arrow keys.
        for (var node = e.OriginalSource as DependencyObject; node != null;
             node = node is ContentElement content ? ContentOperations.GetParent(content) :
                    node is Visual ? VisualTreeHelper.GetParent(node) : null)
        {
            if (ReferenceEquals(node, Volume) || ReferenceEquals(node, MiniVolume))
            {
                isOnVolumeSlider = true;
                if (!ReferenceEquals(node, slider)) blockedParent = true;
                break;
            }
            if (node is TextBoxBase or PasswordBox or ComboBox or MenuItem or ScrollBar ||
                node is Slider ||
                node is WrapPanel panel && _searchBody != null && panel.Parent == _searchBody.Parent)
            {
                blockedParent = true;
                break;
            }
        }
        if (isOnVolumeSlider)
        {
            if (e.Key is Key.End or Key.Home or Key.PageUp or Key.PageDown)
                return true;
            if (modifiers == ModifierKeys.None && e.Key is Key.Up or Key.Down)
            {
                if (_ready && !_shutting && !GameAudio && !_dragging && !blockedParent && slider.IsVisible && slider.IsEnabled)
                {
                    HideVolumeHint();
                    SetVolumeLevel(slider, VolumeScale.Step(Volume.Value, e.Key == Key.Up ? 1 : -1), false);
                }
                return true;
            }
            if (modifiers == ModifierKeys.None && e.Key is Key.Left or Key.Right &&
                (!_ready || _shutting || GameAudio || _dragging || blockedParent || !slider.IsVisible || !slider.IsEnabled))
                return true;
        }
        if (modifiers != ModifierKeys.None || e.Key is not (Key.Left or Key.Right) ||
            !_ready || _shutting || GameAudio || _dragging) return false;
        if (!slider.IsVisible || !slider.IsEnabled || blockedParent) return false;
        HideVolumeHint();
        SetVolumeLevel(slider, VolumeScale.Step(Volume.Value, e.Key == Key.Right ? 1 : -1), false);
        return true;
    }
    private void SetVolumeLevel(Slider slider, double level, bool floatingHint = true)
    {
        double clean = VolumeScale.Sanitize(level, .5);
        Volume.Value = clean;
        if (!floatingHint || slider.ActualWidth <= 12) return;
        var p = slider.TranslatePoint(new Point(6 + clean * (slider.ActualWidth - 12), 0), InputHints);
        Canvas.SetLeft(VolumeHint, Math.Clamp(p.X - VolumeHint.Width / 2, 0, Math.Max(0, InputHints.ActualWidth - VolumeHint.Width)));
        Canvas.SetTop(VolumeHint, Math.Max(0, p.Y - VolumeHint.Height));
        VolumeHint.Visibility = Visibility.Visible;
        _hintTime.Stop();
        if (_volumeDrag == null) _hintTime.Start();
    }

    private readonly DispatcherTimer _scrollTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly Stopwatch _scrollClock = new();
    private ScrollViewer? _scrollTarget;
    private double _anchorY, _travel, _scrollOffset;
    private bool _heldMiddle, _heldMoved;
    private MouseButton? _suppressRelease;
    private const double DeadZone = 9;

    private static ScrollViewer? ScrollParent(DependencyObject? node)
    {
        while (node != null)
        {
            if (node is TextBoxBase or Slider or ScrollBar || node is ScrollViewer { TemplatedParent: TextBoxBase }) return null;
            if (node is ScrollViewer { ScrollableHeight: > 0, IsVisible: true, IsEnabled: true } view &&
                view.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled) return view;
            node = node is ContentElement content ? ContentOperations.GetParent(content) :
                node is Visual ? VisualTreeHelper.GetParent(node) : null;
        }
        return null;
    }
    private void ScrollPress(object sender, MouseButtonEventArgs e)
    {
        _suppressRelease = null;
        if (_scrollTarget != null)
        {
            StopAutoScroll();
            _suppressRelease = e.ChangedButton;
            e.Handled = true;
            return;
        }
        if (e.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2)
        {
            _suppressRelease = e.ChangedButton;
            e.Handled = true;
            BrowseButton(e.ChangedButton == MouseButton.XButton2);
            return;
        }
        if (e.ChangedButton == MouseButton.Middle && _volumeDrag == null &&
            ScrollParent(e.OriginalSource as DependencyObject) is { } view)
            e.Handled = BeginAutoScroll(view, Pointer(e, InputHints));
    }
    private bool BeginAutoScroll(ScrollViewer view, Point anchor)
    {
        if (!_isolated && !CaptureMouse()) return false;
        _scrollTarget = view;
        _scrollOffset = view.VerticalOffset;
        _anchorY = anchor.Y;
        _heldMiddle = true;
        _heldMoved = false;
        Canvas.SetLeft(ScrollAnchor, anchor.X - ScrollAnchor.Width / 2);
        Canvas.SetTop(ScrollAnchor, anchor.Y - ScrollAnchor.Height / 2);
        ScrollAnchor.Visibility = Visibility.Visible;
        ScrollPointer(anchor.Y);
        ForceCursor = true;
        _scrollClock.Restart();
        _scrollTimer.Start();
        return true;
    }
    private void ScrollPointer(double y)
    {
        var distance = y - _anchorY;
        _travel = Math.CopySign(Math.Max(0, Math.Abs(distance) - DeadZone), distance);
        if (_heldMiddle && _travel != 0) _heldMoved = true;
        Cursor = _travel < 0 ? Cursors.ScrollN : _travel > 0 ? Cursors.ScrollS : Cursors.ScrollNS;
    }
    private void ScrollRelease(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == _suppressRelease) { _suppressRelease = null; e.Handled = true; return; }
        if (_scrollTarget == null || e.ChangedButton != MouseButton.Middle) return;
        _heldMiddle = false;
        if (_heldMoved) StopAutoScroll();
        e.Handled = true;
    }
    private void ScrollFrame()
    {
        var seconds = Math.Min(.05, _scrollClock.Elapsed.TotalSeconds);
        _scrollClock.Restart();
        var view = _scrollTarget;
        if (view == null || !view.IsVisible || !view.IsEnabled || view.ScrollableHeight <= 0 ||
            (Overlay.IsVisible && !Overlay.IsAncestorOf(view)))
        {
            StopAutoScroll();
            return;
        }
        if (_travel == 0) return;
        // Track tables virtualize in pixels. Keep fractional pixels across frames
        // so very slow movement remains smooth at every zoom level.
        var speed = Math.Min(7600, Math.Abs(_travel) * 4 + _travel * _travel * .078);
        var next = Math.Clamp(_scrollOffset + Math.CopySign(speed * seconds / LayoutZoom.ScaleY, _travel),
            0, view.ScrollableHeight);
        if (next == _scrollOffset) return;
        _scrollOffset = next;
        view.ScrollToVerticalOffset(next);
    }
    private void StopAutoScroll()
    {
        if (_scrollTarget == null) return;
        _scrollTarget = null;
        _scrollTimer.Stop();
        _scrollClock.Reset();
        ScrollAnchor.Visibility = Visibility.Collapsed;
        ForceCursor = false;
        ClearValue(CursorProperty);
        if (IsMouseCaptured) ReleaseMouseCapture();
    }
    private void CancelInput()
    {
        EndSidebarDrag();
        EndTrackGesture();
        StopAutoScroll();
        EndVolume();
    }
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if(_sidebarDrag!=null && e.Key==Key.Escape){EndSidebarDrag();e.Handled=true;return;}
        if(_trackGesture!=null && e.Key==Key.Escape){EndTrackGesture();e.Handled=true;return;}
        bool navigateButtons = e.Key == Key.Tab || (e.OriginalSource is ButtonBase &&
            e.Key is Key.Up or Key.Down or Key.Left or Key.Right);
        if (navigateButtons && (Keyboard.Modifiers & ~ModifierKeys.Shift) == 0)
            SetKeyboardCues(true);
        if (_scrollTarget != null || _volumeDrag != null)
        {
            CancelInput();
            if (e.Key is Key.Escape or Key.BrowserBack or Key.BrowserForward) e.Handled = true;
        }
        else if (e.Key is Key.BrowserBack or Key.BrowserForward)
        {
            if (!e.IsRepeat) BrowseButton(e.Key == Key.BrowserForward);
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
