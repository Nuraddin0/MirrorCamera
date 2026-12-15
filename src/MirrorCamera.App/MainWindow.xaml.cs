using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using MirrorCamera.App.ViewModels;

namespace MirrorCamera.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _explicitExitRequested;
    private bool _hasShownTrayHint;

    // Viewport interaction state
    private bool _isDraggingSplit;
    private bool _isDraggingPtzPan;
    private Point _lastViewportDragPt;

    // 2D PTZ Pad state
    private bool _isDraggingPtzPad;

    private Line? _splitDividerLine;
    private OverlayCameraWindow? _overlayWindow;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = _viewModel;
        InitializeComponent();

        BuildSplitDividerLine();

        SourceInitialized += OnWindowSourceInitialized;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        _viewModel.RequestShowWindow += (_, _) => RestoreFromTray();
        _viewModel.RequestHideToTray += (_, _) => MinimizeToTray();
        _viewModel.ScreenOverlayVisibilityChanged += (_, visible) => SetScreenOverlayVisible(visible);
        _viewModel.RequestExplicitExit += (_, _) =>
        {
            _explicitExitRequested = true;
            Close();
        };

        UpdatePtzReticlePosition();
    }

    public bool BypassTrayOnClose { get; set; }

    public void ForceExplicitClose()
    {
        _explicitExitRequested = true;
        Close();
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int dark = 1;
                DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
                int captionColor = 0x001F1612; // COLORREF BGR matching #12161F BgSurface
                DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int)); // DWMWA_CAPTION_COLOR
            }
        }
        catch
        {
            // Ignore on older Windows builds without DWM caption color attribute
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_explicitExitRequested && !BypassTrayOnClose && _viewModel.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            MinimizeToTray();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_overlayWindow is not null)
        {
            _overlayWindow.ForceClose();
            _overlayWindow = null;
        }
    }

    private void SetScreenOverlayVisible(bool visible)
    {
        if (visible)
        {
            _overlayWindow ??= new OverlayCameraWindow(_viewModel);
            _overlayWindow.Show();
        }
        else
        {
            _overlayWindow?.Hide();
        }
    }

    private void MinimizeToTray()
    {
        ShowInTaskbar = false;
        Hide();
        if (!_hasShownTrayHint)
        {
            _hasShownTrayHint = true;
            _viewModel.NotifyMinimizedToTray();
        }
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void BuildSplitDividerLine()
    {
        _splitDividerLine = new Line
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0x4F, 0x8C, 0xFF)),
            StrokeThickness = 2.0,
            IsHitTestVisible = false
        };
        Panel.SetZIndex(_splitDividerLine, 1);
        Panel.SetZIndex(SplitThumbPill, 2);
        SplitOverlayCanvas.Children.Add(_splitDividerLine);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName is nameof(MainViewModel.SplitRatio) or nameof(MainViewModel.IsSplitCompareEnabled) or nameof(MainViewModel.PreviewBitmap))
        {
            UpdateSplitOverlayGeometry();
        }

        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName is nameof(MainViewModel.PanX) or nameof(MainViewModel.PanY))
        {
            UpdatePtzReticlePosition();
        }
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSplitOverlayGeometry();
    }

    private Rect GetRenderedImageRect()
    {
        double hostW = ViewportHostGrid.ActualWidth;
        double hostH = ViewportHostGrid.ActualHeight;
        if (hostW <= 1 || hostH <= 1)
        {
            return Rect.Empty;
        }

        double imgW = ViewportImage.ActualWidth;
        double imgH = ViewportImage.ActualHeight;
        if (imgW > 1 && imgH > 1)
        {
            double left = (hostW - imgW) * 0.5;
            double top = (hostH - imgH) * 0.5;
            return new Rect(left, top, imgW, imgH);
        }

        return new Rect(0, 0, hostW, hostH);
    }

    private void UpdateSplitOverlayGeometry()
    {
        if (!_viewModel.IsSplitCompareEnabled || _splitDividerLine is null)
        {
            return;
        }

        Rect rect = GetRenderedImageRect();
        if (rect.IsEmpty || rect.Width <= 4)
        {
            return;
        }

        double splitX = rect.Left + (rect.Width * _viewModel.SplitRatio);
        _splitDividerLine.X1 = splitX;
        _splitDividerLine.X2 = splitX;
        _splitDividerLine.Y1 = rect.Top;
        _splitDividerLine.Y2 = rect.Bottom;

        Canvas.SetLeft(SplitThumbPill, splitX - 16);
        Canvas.SetTop(SplitThumbPill, rect.Top + (rect.Height * 0.5) - 16);

        Canvas.SetLeft(AfterBadgeBorder, Math.Max(16, rect.Right - 96));
    }

    private void OnViewportMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double step = e.Delta > 0 ? 0.15 : -0.15;
        _viewModel.Zoom = Math.Clamp(_viewModel.Zoom + step, 1.0, 4.0);
        e.Handled = true;
    }

    private void OnViewportMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Point pt = e.GetPosition(ViewportHostGrid);
        Rect rect = GetRenderedImageRect();
        if (rect.IsEmpty)
        {
            return;
        }

        if (_viewModel.IsSplitCompareEnabled)
        {
            double splitX = rect.Left + (rect.Width * _viewModel.SplitRatio);
            if (Math.Abs(pt.X - splitX) <= 22)
            {
                _isDraggingSplit = true;
                ViewportHostGrid.CaptureMouse();
                ViewportHostGrid.Cursor = Cursors.SizeWE;
                e.Handled = true;
                return;
            }
        }

        if (_viewModel.Zoom > 1.01)
        {
            _isDraggingPtzPan = true;
            _lastViewportDragPt = pt;
            ViewportHostGrid.CaptureMouse();
            ViewportHostGrid.Cursor = Cursors.SizeAll;
            e.Handled = true;
        }
    }

    private void OnViewportMouseMove(object sender, MouseEventArgs e)
    {
        Point pt = e.GetPosition(ViewportHostGrid);
        Rect rect = GetRenderedImageRect();
        if (rect.IsEmpty || rect.Width <= 1 || rect.Height <= 1)
        {
            return;
        }

        if (_isDraggingSplit)
        {
            double ratio = (pt.X - rect.Left) / rect.Width;
            _viewModel.SplitRatio = Math.Clamp(ratio, 0.05, 0.95);
            return;
        }

        if (_isDraggingPtzPan)
        {
            double dx = pt.X - _lastViewportDragPt.X;
            double dy = pt.Y - _lastViewportDragPt.Y;
            _lastViewportDragPt = pt;

            double sensitivity = 2.0 / Math.Max(1.0, _viewModel.Zoom);
            _viewModel.PanX = Math.Clamp(_viewModel.PanX - ((dx / rect.Width) * sensitivity), -1.0, 1.0);
            _viewModel.PanY = Math.Clamp(_viewModel.PanY - ((dy / rect.Height) * sensitivity), -1.0, 1.0);
            return;
        }

        // Hover cursor feedback
        if (_viewModel.IsSplitCompareEnabled)
        {
            double splitX = rect.Left + (rect.Width * _viewModel.SplitRatio);
            if (Math.Abs(pt.X - splitX) <= 20)
            {
                ViewportHostGrid.Cursor = Cursors.SizeWE;
                return;
            }
        }

        ViewportHostGrid.Cursor = _viewModel.Zoom > 1.01 ? Cursors.Hand : Cursors.Arrow;
    }

    private void OnViewportMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        ReleaseViewportDrag();
    }

    private void OnViewportMouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isDraggingSplit && !_isDraggingPtzPan)
        {
            ViewportHostGrid.Cursor = Cursors.Arrow;
        }
    }

    private void ReleaseViewportDrag()
    {
        if (_isDraggingSplit || _isDraggingPtzPan)
        {
            _isDraggingSplit = false;
            _isDraggingPtzPan = false;
            ViewportHostGrid.ReleaseMouseCapture();
            ViewportHostGrid.Cursor = Cursors.Arrow;
        }
    }

    // Interactive 2D PTZ Framing Pad
    private void OnPtzPadMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingPtzPad = true;
        PtzPadCanvas.CaptureMouse();
        UpdatePanFromPadPoint(e.GetPosition(PtzPadCanvas));
    }

    private void OnPtzPadMouseMove(object sender, MouseEventArgs e)
    {
        if (_isDraggingPtzPad)
        {
            UpdatePanFromPadPoint(e.GetPosition(PtzPadCanvas));
        }
    }

    private void OnPtzPadMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingPtzPad)
        {
            _isDraggingPtzPad = false;
            PtzPadCanvas.ReleaseMouseCapture();
        }
    }

    private void UpdatePanFromPadPoint(Point pt)
    {
        double w = PtzPadCanvas.Width;
        double h = PtzPadCanvas.Height;
        if (w <= 1 || h <= 1)
        {
            return;
        }

        if (_viewModel.Zoom <= 1.01)
        {
            _viewModel.Zoom = 1.5; // Auto-engage subtle zoom if user drags 2D framing pad at 1.0x
        }

        double nx = ((pt.X / w) * 2.0) - 1.0;
        double ny = ((pt.Y / h) * 2.0) - 1.0;
        _viewModel.PanX = Math.Clamp(nx, -1.0, 1.0);
        _viewModel.PanY = Math.Clamp(ny, -1.0, 1.0);
    }

    private void UpdatePtzReticlePosition()
    {
        if (PtzPadCanvas is null || PtzReticleDot is null)
        {
            return;
        }

        double w = PtzPadCanvas.Width;
        double h = PtzPadCanvas.Height;
        double x = ((_viewModel.PanX + 1.0) * 0.5) * w;
        double y = ((_viewModel.PanY + 1.0) * 0.5) * h;

        Canvas.SetLeft(PtzReticleDot, Math.Clamp(x - 9, 0, w - 18));
        Canvas.SetTop(PtzReticleDot, Math.Clamp(y - 9, 0, h - 18));
    }

    private void OnSliderDoubleClickReset(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider slider && slider.Tag is not null)
        {
            if (double.TryParse(slider.Tag.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double defaultVal))
            {
                slider.Value = defaultVal;
                e.Handled = true;
            }
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
