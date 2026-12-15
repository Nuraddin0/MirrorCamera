using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MirrorCamera.App.Services;
using MirrorCamera.App.ViewModels;

namespace MirrorCamera.App;

public partial class OverlayCameraWindow : Window
{
    private const double OuterShadowMargin = 24.0; // 12px left+right, 12px top+bottom
    private const double MinContentWidth = 180.0;
    private const double MaxContentWidth = 560.0;
    private const double SnapEdgeMargin = 24.0;

    private readonly MainViewModel _viewModel;
    private OverlaySettings _settings;
    private bool _allowRealClose;

    private bool _isResizing;
    private Point _resizeStartScreenPt;
    private double _resizeStartWidth;

    public OverlayCameraWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = _viewModel;
        InitializeComponent();

        _settings = OverlaySettingsStore.Load();
        ApplyShapeAndSize(_settings.Width, _settings.Shape, preserveCenter: false);

        if (_settings.Left.HasValue && _settings.Top.HasValue)
        {
            Left = _settings.Left.Value;
            Top = _settings.Top.Value;
            ClampToWorkArea();
        }
        else
        {
            SnapToCorner(_settings.CornerIndex, save: false);
        }

        Closing += (_, e) =>
        {
            if (!_allowRealClose)
            {
                e.Cancel = true;
                _viewModel.IsScreenOverlayEnabled = false;
            }
        };
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    private void OnOverlayMouseEnter(object sender, MouseEventArgs e)
    {
        AnimateHoverControls(1.0, hitTestVisible: true);
    }

    private void OnOverlayMouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isResizing)
        {
            AnimateHoverControls(0.0, hitTestVisible: false);
        }
    }

    private void AnimateHoverControls(double targetOpacity, bool hitTestVisible)
    {
        HoverControlsPanel.IsHitTestVisible = hitTestVisible;
        var anim = new DoubleAnimation(targetOpacity, TimeSpan.FromMilliseconds(hitTestVisible ? 130 : 180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        HoverControlsPanel.BeginAnimation(OpacityProperty, anim);
    }

    private void OnOverlayMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isResizing || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
            SaveCurrentBounds();
        }
        catch
        {
            // Ignore transient DragMove state exceptions
        }
    }

    private void OnOverlayMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double delta = e.Delta > 0 ? 24.0 : -24.0;
        double nextWidth = Math.Clamp(_settings.Width + delta, MinContentWidth, MaxContentWidth);
        ApplyShapeAndSize(nextWidth, _settings.Shape, preserveCenter: true);
        ClampToWorkArea();
        SaveCurrentBounds();
        e.Handled = true;
    }

    private void OnSnapCornerClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        int nextCorner = (_settings.CornerIndex + 1) % 4;
        SnapToCorner(nextCorner, save: true);
    }

    private void OnCycleShapeClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OverlayShape nextShape = _settings.Shape switch
        {
            OverlayShape.Wide16x9 => OverlayShape.Classic4x3,
            OverlayShape.Classic4x3 => OverlayShape.Square1x1,
            OverlayShape.Square1x1 => OverlayShape.Circle,
            _ => OverlayShape.Wide16x9
        };

        ApplyShapeAndSize(_settings.Width, nextShape, preserveCenter: true);
        ClampToWorkArea();
        SaveCurrentBounds();
    }

    private void OnCloseOverlayClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _viewModel.IsScreenOverlayEnabled = false;
    }

    private void OnResizeGripMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _isResizing = true;
        _resizeStartScreenPt = PointToScreen(e.GetPosition(this));
        _resizeStartWidth = _settings.Width;
        ResizeGripBorder.CaptureMouse();
    }

    private void OnResizeGripMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isResizing)
        {
            return;
        }

        e.Handled = true;
        Point currentScreenPt = PointToScreen(e.GetPosition(this));
        double dx = currentScreenPt.X - _resizeStartScreenPt.X;
        double dy = currentScreenPt.Y - _resizeStartScreenPt.Y;
        double delta = Math.Abs(dx) >= Math.Abs(dy) ? dx : dy;

        double nextWidth = Math.Clamp(_resizeStartWidth + delta, MinContentWidth, MaxContentWidth);
        ApplyShapeAndSize(nextWidth, _settings.Shape, preserveCenter: false);
    }

    private void OnResizeGripMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isResizing)
        {
            return;
        }

        e.Handled = true;
        _isResizing = false;
        ResizeGripBorder.ReleaseMouseCapture();
        ClampToWorkArea();
        SaveCurrentBounds();

        if (!IsMouseOver)
        {
            AnimateHoverControls(0.0, hitTestVisible: false);
        }
    }

    private void OnClipHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateFrameClipGeometry();
    }

    private void ApplyShapeAndSize(double contentWidth, OverlayShape shape, bool preserveCenter)
    {
        double clampedW = Math.Clamp(Math.Round(contentWidth), MinContentWidth, MaxContentWidth);
        double aspect = shape switch
        {
            OverlayShape.Wide16x9 => 16.0 / 9.0,
            OverlayShape.Classic4x3 => 4.0 / 3.0,
            OverlayShape.Square1x1 => 1.0,
            OverlayShape.Circle => 1.0,
            _ => 16.0 / 9.0
        };

        double contentHeight = Math.Round(clampedW / aspect);
        double newWinW = clampedW + OuterShadowMargin;
        double newWinH = contentHeight + OuterShadowMargin;

        if (preserveCenter && !double.IsNaN(Left) && !double.IsNaN(Top))
        {
            double cx = Left + (Width * 0.5);
            double cy = Top + (Height * 0.5);
            Left = cx - (newWinW * 0.5);
            Top = cy - (newWinH * 0.5);
        }

        Width = newWinW;
        Height = newWinH;

        _settings = _settings with { Width = clampedW, Shape = shape };

        ShapeLabelText.Text = shape switch
        {
            OverlayShape.Wide16x9 => "16:9",
            OverlayShape.Classic4x3 => "4:3",
            OverlayShape.Square1x1 => "1:1",
            OverlayShape.Circle => "Circle",
            _ => "16:9"
        };

        bool isCircle = shape == OverlayShape.Circle;
        FrameBorder.CornerRadius = isCircle
            ? new CornerRadius(clampedW * 0.5)
            : new CornerRadius(14);
        ResizeGripBorder.Visibility = isCircle ? Visibility.Collapsed : Visibility.Visible;

        UpdateFrameClipGeometry();
    }

    private void UpdateFrameClipGeometry()
    {
        double w = ClipHostGrid.ActualWidth;
        double h = ClipHostGrid.ActualHeight;
        if (w <= 1 || h <= 1)
        {
            return;
        }

        if (_settings.Shape == OverlayShape.Circle)
        {
            double radius = Math.Min(w, h) * 0.5;
            ClipHostGrid.Clip = new EllipseGeometry(new Point(w * 0.5, h * 0.5), radius, radius);
        }
        else
        {
            ClipHostGrid.Clip = new RectangleGeometry(new Rect(0, 0, w, h), 12.5, 12.5);
        }
    }

    private void SnapToCorner(int cornerIndex, bool save)
    {
        Rect workArea = GetCurrentMonitorWorkArea();
        int normalized = ((cornerIndex % 4) + 4) % 4;
        double pad = SnapEdgeMargin - (OuterShadowMargin * 0.5);

        switch (normalized)
        {
            case 0: // Bottom-Right
                Left = workArea.Right - Width - pad;
                Top = workArea.Bottom - Height - pad;
                break;
            case 1: // Bottom-Left
                Left = workArea.Left + pad;
                Top = workArea.Bottom - Height - pad;
                break;
            case 2: // Top-Right
                Left = workArea.Right - Width - pad;
                Top = workArea.Top + pad;
                break;
            case 3: // Top-Left
                Left = workArea.Left + pad;
                Top = workArea.Top + pad;
                break;
        }

        _settings = _settings with { CornerIndex = normalized, Left = Left, Top = Top };
        if (save)
        {
            OverlaySettingsStore.Save(_settings);
        }
    }

    private void ClampToWorkArea()
    {
        Rect work = GetCurrentMonitorWorkArea();
        if (double.IsNaN(Left) || double.IsNaN(Top))
        {
            return;
        }

        double minLeft = work.Left - (OuterShadowMargin * 0.5);
        double maxLeft = work.Right - Width + (OuterShadowMargin * 0.5);
        double minTop = work.Top - (OuterShadowMargin * 0.5);
        double maxTop = work.Bottom - Height + (OuterShadowMargin * 0.5);

        if (maxLeft >= minLeft) Left = Math.Clamp(Left, minLeft, maxLeft);
        if (maxTop >= minTop) Top = Math.Clamp(Top, minTop, maxTop);
    }

    private void SaveCurrentBounds()
    {
        _settings = _settings with { Left = Left, Top = Top };
        OverlaySettingsStore.Save(_settings);
    }

    private Rect GetCurrentMonitorWorkArea()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                IntPtr hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (hMonitor != IntPtr.Zero)
                {
                    var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    if (GetMonitorInfoW(hMonitor, ref info))
                    {
                        Matrix transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                        Point tl = transform.Transform(new Point(info.rcWork.Left, info.rcWork.Top));
                        Point br = transform.Transform(new Point(info.rcWork.Right, info.rcWork.Bottom));
                        return new Rect(tl, br);
                    }
                }
            }
        }
        catch
        {
            // Fall back to primary screen WorkArea
        }

        return SystemParameters.WorkArea;
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
}
