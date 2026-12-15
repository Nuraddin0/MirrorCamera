using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using MirrorCamera.Core.Contracts;

namespace MirrorCamera.App.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIconW System Tray service with dynamically rendered studio HICONs
/// and a dark-styled WPF ContextMenu (zero WinForms dependency).
/// </summary>
public sealed class SystemTrayService : ISystemTrayService
{
    private const int WM_USER = 0x0400;
    private const int WM_TRAYICON = WM_USER + 0x42;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIIF_INFO = 0x00000001;

    private HwndSource? _messageWindow;
    private IntPtr _iconIdle;
    private IntPtr _iconStreaming;
    private bool _isAdded;
    private bool _disposed;

    private ContextMenu? _trayMenu;
    private MenuItem? _miVcam;
    private MenuItem? _miOverlay;
    private MenuItem? _miMirror;
    private MenuItem? _miBlur;
    private MenuItem? _miAudio;

    public event EventHandler? ShowStudioRequested;
    public event EventHandler? ToggleVirtualCameraRequested;
    public event EventHandler? ToggleScreenOverlayRequested;
    public event EventHandler? ToggleMirrorRequested;
    public event EventHandler? ToggleBlurRequested;
    public event EventHandler? ToggleAudioDenoiseRequested;
    public event EventHandler? ExitApplicationRequested;

    public void Initialize()
    {
        if (_isAdded || _disposed)
        {
            return;
        }

        try
        {
            var parameters = new HwndSourceParameters("MirrorCameraTraySink")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0
            };
            _messageWindow = new HwndSource(parameters);
            _messageWindow.AddHook(WndProc);

            _iconIdle = CreateStudioTrayIcon(isLive: false);
            _iconStreaming = CreateStudioTrayIcon(isLive: true);

            BuildContextMenu();

            var data = CreateNotifyIconData(_iconIdle, "MirrorCamera Studio — Ready");
            _isAdded = Shell_NotifyIconW(NIM_ADD, ref data);
        }
        catch
        {
            // Resilient in headless/session-0 environments
        }
    }

    public void UpdateTrayState(
        bool isVirtualCamStreaming,
        bool isMirrorOn,
        bool isBlurOn,
        bool isAudioDenoiseOn,
        string statusTooltip)
    {
        if (_disposed)
        {
            return;
        }

        if (_miVcam is not null)
        {
            _miVcam.IsChecked = isVirtualCamStreaming;
            _miVcam.Header = isVirtualCamStreaming
                ? "Virtual Camera: LIVE (Click to Stop)"
                : "Virtual Camera: Off (Click to Start)";
        }
        if (_miMirror is not null) _miMirror.IsChecked = isMirrorOn;
        if (_miBlur is not null) _miBlur.IsChecked = isBlurOn;
        if (_miAudio is not null) _miAudio.IsChecked = isAudioDenoiseOn;

        if (!_isAdded || _messageWindow is null)
        {
            return;
        }

        IntPtr icon = isVirtualCamStreaming ? _iconStreaming : _iconIdle;
        string tip = string.IsNullOrWhiteSpace(statusTooltip) ? "MirrorCamera Studio" : statusTooltip;
        if (tip.Length > 120) tip = tip[..120];

        var data = CreateNotifyIconData(icon, tip);
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    public void UpdateScreenOverlayState(bool isOverlayVisible)
    {
        if (!_disposed && _miOverlay is not null)
        {
            _miOverlay.IsChecked = isOverlayVisible;
        }
    }

    public void ShowNotification(string title, string message)
    {
        if (!_isAdded || _messageWindow is null || _disposed)
        {
            return;
        }

        var data = CreateNotifyIconData(_iconStreaming != IntPtr.Zero ? _iconStreaming : _iconIdle, "MirrorCamera Studio");
        data.uFlags |= NIF_INFO;
        data.szInfoTitle = title.Length > 60 ? title[..60] : title;
        data.szInfo = message.Length > 240 ? message[..240] : message;
        data.dwInfoFlags = NIIF_INFO;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private void BuildContextMenu()
    {
        _trayMenu = new ContextMenu();

        var miOpen = new MenuItem { Header = "Open MirrorCamera", FontWeight = FontWeights.SemiBold };
        miOpen.Click += (_, _) => ShowStudioRequested?.Invoke(this, EventArgs.Empty);

        _miVcam = new MenuItem { Header = "Virtual Camera" };
        _miVcam.Click += (_, _) => ToggleVirtualCameraRequested?.Invoke(this, EventArgs.Empty);

        _miOverlay = new MenuItem { Header = "Show Screen Camera Overlay" };
        _miOverlay.Click += (_, _) => ToggleScreenOverlayRequested?.Invoke(this, EventArgs.Empty);

        _miMirror = new MenuItem { Header = "Mirror Camera" };
        _miMirror.Click += (_, _) => ToggleMirrorRequested?.Invoke(this, EventArgs.Empty);

        _miBlur = new MenuItem { Header = "Background Blur" };
        _miBlur.Click += (_, _) => ToggleBlurRequested?.Invoke(this, EventArgs.Empty);

        _miAudio = new MenuItem { Header = "Mic Noise Removal" };
        _miAudio.Click += (_, _) => ToggleAudioDenoiseRequested?.Invoke(this, EventArgs.Empty);

        var miExit = new MenuItem { Header = "Quit MirrorCamera" };
        miExit.Click += (_, _) => ExitApplicationRequested?.Invoke(this, EventArgs.Empty);

        _trayMenu.Items.Add(miOpen);
        _trayMenu.Items.Add(new Separator { Background = System.Windows.Media.Brushes.DarkSlateGray, Margin = new Thickness(4, 3, 4, 3) });
        _trayMenu.Items.Add(_miVcam);
        _trayMenu.Items.Add(_miOverlay);
        _trayMenu.Items.Add(_miMirror);
        _trayMenu.Items.Add(_miBlur);
        _trayMenu.Items.Add(_miAudio);
        _trayMenu.Items.Add(new Separator { Background = System.Windows.Media.Brushes.DarkSlateGray, Margin = new Thickness(4, 3, 4, 3) });
        _trayMenu.Items.Add(miExit);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAYICON)
        {
            int mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                ShowStudioRequested?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
            else if (mouseMsg == WM_RBUTTONUP && _trayMenu is not null)
            {
                SetForegroundWindow(hwnd);
                _trayMenu.IsOpen = true;
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private NOTIFYICONDATAW CreateNotifyIconData(IntPtr icon, string tooltip)
    {
        return new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _messageWindow?.Handle ?? IntPtr.Zero,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = icon,
            szTip = tooltip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
    }

    /// <summary>
    /// Synthesizes a 2x2 supersampled 32x32 32-bpp ARGB branded MirrorCamera lens icon
    /// matching Assets/MirrorCamera.ico (with bright emerald live badge when streaming).
    /// </summary>
    private static unsafe IntPtr CreateStudioTrayIcon(bool isLive)
    {
        const int size = 32;
        uint[] pixels = new uint[size * size];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int sumA = 0, sumR = 0, sumG = 0, sumB = 0;
                for (int sy = 0; sy < 2; sy++)
                {
                    for (int sx = 0; sx < 2; sx++)
                    {
                        double px = x + ((sx + 0.5) * 0.5);
                        double py = y + ((sy + 0.5) * 0.5);
                        SampleBrandTrayPixel(px, py, size, isLive, out byte a, out byte r, out byte g, out byte b);
                        sumA += a;
                        sumR += r * a / 255;
                        sumG += g * a / 255;
                        sumB += b * a / 255;
                    }
                }

                byte outA = (byte)(sumA / 4);
                uint argb = 0;
                if (outA > 0)
                {
                    byte outR = (byte)Math.Clamp((sumR * 255) / Math.Max(1, sumA), 0, 255);
                    byte outG = (byte)Math.Clamp((sumG * 255) / Math.Max(1, sumA), 0, 255);
                    byte outB = (byte)Math.Clamp((sumB * 255) / Math.Max(1, sumA), 0, 255);
                    argb = ((uint)outA << 24) | ((uint)outR << 16) | ((uint)outG << 8) | outB;
                }

                pixels[((size - 1 - y) * size) + x] = argb;
            }
        }

        byte[] maskBytes = new byte[(size * size) / 8];
        IntPtr hbmMask = CreateBitmap(size, size, 1, 1, maskBytes);

        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = size,
            biHeight = size,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr hbmColor = CreateDIBSection(screenDc, ref bmi, 0, out IntPtr bitsPtr, IntPtr.Zero, 0);
        ReleaseDC(IntPtr.Zero, screenDc);

        if (hbmColor != IntPtr.Zero && bitsPtr != IntPtr.Zero)
        {
            Marshal.Copy((int[])(object)pixels, 0, bitsPtr, pixels.Length);
        }

        var iconInfo = new ICONINFO
        {
            fIcon = true,
            hbmMask = hbmMask,
            hbmColor = hbmColor
        };
        IntPtr hIcon = CreateIconIndirect(ref iconInfo);

        if (hbmMask != IntPtr.Zero) DeleteObject(hbmMask);
        if (hbmColor != IntPtr.Zero) DeleteObject(hbmColor);

        return hIcon;
    }

    private static void SampleBrandTrayPixel(double px, double py, int size, bool isLive, out byte a, out byte r, out byte g, out byte b)
    {
        a = 0; r = 0; g = 0; b = 0;
        double cx = size * 0.5;
        double cy = size * 0.5;

        // Rounded squircle signed distance (half-extent = 14.2, corner radius = 6.5)
        double qx = Math.Abs(px - cx) - 7.7;
        double qy = Math.Abs(py - cy) - 7.7;
        double sdf = Math.Sqrt((Math.Max(qx, 0) * Math.Max(qx, 0)) + (Math.Max(qy, 0) * Math.Max(qy, 0))) + Math.Min(Math.Max(qx, qy), 0) - 6.5;

        if (sdf <= 0)
        {
            a = 255;
            if (sdf >= -1.3)
            {
                // Electric indigo border
                r = 0x5B; g = 0x95; b = 0xFF;
            }
            else
            {
                // Obsidian gradient body
                r = 0x11; g = 0x17; b = 0x25;
            }

            // Lens centered at (cx, cy)
            double dx = px - cx;
            double dy = py - cy;
            double dist = Math.Sqrt((dx * dx) + (dy * dy));

            if (dist <= 10.2)
            {
                if (dist >= 8.1)
                {
                    // Outer blue metallic ring
                    r = 0x4F; g = 0x8C; b = 0xFF;
                }
                else if (dist >= 5.6)
                {
                    // Deep optical glass barrel
                    r = 0x0B; g = 0x14; b = 0x28;
                }
                else if (dist >= 2.7)
                {
                    // Split mirror iris (left indigo, right cyan)
                    if (dx >= 0) { r = 0x38; g = 0xBD; b = 0xF8; }
                    else { r = 0x4F; g = 0x8C; b = 0xFF; }
                }
                else
                {
                    // Dark pupil
                    r = 0x08; g = 0x0B; b = 0x13;
                }

                // Vertical mirror split glint
                if (dist <= 7.8 && Math.Abs(dx) <= 0.55)
                {
                    r = 0xE2; g = 0xE8; b = 0xF0;
                }

                // Specular highlight dot
                double fx = px - (cx - 3.3);
                double fy = py - (cy - 3.2);
                if (((fx * fx) + (fy * fy)) <= 2.1)
                {
                    r = 0xFF; g = 0xFF; b = 0xFF;
                }
            }
        }

        // Prominent live emerald status dot at bottom-right when VCAM LIVE
        if (isLive)
        {
            double ldx = px - 25.2;
            double ldy = py - 25.2;
            double ldist = Math.Sqrt((ldx * ldx) + (ldy * ldy));
            if (ldist <= 5.6)
            {
                a = 255;
                if (ldist >= 4.2)
                {
                    r = 0x0B; g = 0x0D; b = 0x12;
                }
                else
                {
                    r = 0x10; g = 0xB9; b = 0x81;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (_isAdded && _messageWindow is not null)
        {
            var data = CreateNotifyIconData(IntPtr.Zero, string.Empty);
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _isAdded = false;
        }

        _messageWindow?.Dispose();
        if (_iconIdle != IntPtr.Zero) DestroyIcon(_iconIdle);
        if (_iconStreaming != IntPtr.Zero) DestroyIcon(_iconStreaming);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint cPlanes, uint cBitsPerPel, byte[] lpvBits);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
