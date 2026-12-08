using System.Diagnostics;
using System.Runtime.InteropServices;
using DirectShowLib;
using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;
using MirrorCamera.VideoEngine.Internal;
using OpenCvSharp;

namespace MirrorCamera.VideoEngine;

/// <summary>
/// Enumerates physical UVC/DirectShow cameras (excluding MirrorCamera virtual outputs to prevent feedback loops),
/// discovers supported resolutions/FPS via IAMStreamConfig, captures low-latency MJPEG->BGRA32 frames via OpenCvSharp4,
/// and provides an always-available 30fps animated studio test pattern fallback.
/// </summary>
public sealed class DirectShowCameraCaptureService : ICameraCaptureService
{
    public const string SyntheticDeviceId = "synthetic://studio-test";
    public const string SyntheticDeviceName = "MirrorCamera Built-in Test Pattern (Demo)";

    private static readonly IReadOnlyList<CameraCapability> FallbackPhysicalCapabilities =
    [
        new CameraCapability(1920, 1080, 30),
        new CameraCapability(1280, 720, 30),
        new CameraCapability(640, 480, 30)
    ];

    private static readonly IReadOnlyList<CameraCapability> SyntheticCapabilities =
    [
        new CameraCapability(1280, 720, 30),
        new CameraCapability(1920, 1080, 30)
    ];

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private IReadOnlyList<CameraDeviceInfo> _cachedDevices = [];
    private CancellationTokenSource? _captureCts;
    private Thread? _captureThread;
    private TaskCompletionSource<bool>? _captureStartedTcs;
    private volatile bool _isCapturing;
    private CameraDeviceInfo? _activeDevice;
    private CameraCapability? _activeCapability;
    private bool _disposed;

    public bool IsCapturing => _isCapturing;
    public CameraDeviceInfo? ActiveDevice => _activeDevice;
    public CameraCapability? ActiveCapability => _activeCapability;

    public event EventHandler<VideoFrameBuffer>? RawFrameArrived;
    public event EventHandler<string>? CaptureError;

    public Task<IReadOnlyList<CameraDeviceInfo>> EnumerateCamerasAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return Task.Run<IReadOnlyList<CameraDeviceInfo>>(() =>
        {
            ct.ThrowIfCancellationRequested();
            var list = new List<CameraDeviceInfo>();

            try
            {
                DsDevice[]? rawDevices = DsDevice.GetDevicesOfCat(FilterCategory.VideoInputDevice);
                if (rawDevices is not null)
                {
                    for (int dsIndex = 0; dsIndex < rawDevices.Length; dsIndex++)
                    {
                        DsDevice dsDevice = rawDevices[dsIndex];
                        try
                        {
                            ct.ThrowIfCancellationRequested();

                            string friendlyName = string.IsNullOrWhiteSpace(dsDevice.Name)
                                ? $"Camera {dsIndex + 1}"
                                : dsDevice.Name.Trim();

                            // Self-capture feedback loop guard: exclude MirrorCamera virtual camera devices.
                            if (friendlyName.Contains("MirrorCamera", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            string deviceId = !string.IsNullOrWhiteSpace(dsDevice.DevicePath)
                                ? dsDevice.DevicePath
                                : $"dshow://{dsIndex}:{friendlyName}";

                            IReadOnlyList<CameraCapability> capabilities = QueryStreamCapabilitiesSafe(dsDevice);
                            list.Add(new CameraDeviceInfo(deviceId, dsIndex, friendlyName, capabilities));
                        }
                        finally
                        {
                            dsDevice.Dispose();
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                CaptureError?.Invoke(this, $"Camera enumeration warning: {ex.Message}");
            }

            // Only append the built-in synthetic test pattern when 0 physical cameras are found,
            // keeping the camera selector clean for real end-users.
            if (list.Count == 0)
            {
                list.Add(CreateSyntheticDeviceInfo());
            }

            _cachedDevices = list;
            return list;
        }, ct);
    }

    public async Task StartCaptureAsync(string deviceId, CameraCapability capability, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(capability);

        await StopCaptureAsync(ct).ConfigureAwait(false);

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IReadOnlyList<CameraDeviceInfo> devices = _cachedDevices;
            if (devices.Count == 0)
            {
                devices = await EnumerateCamerasAsync(ct).ConfigureAwait(false);
            }

            CameraDeviceInfo selectedDevice = ResolveTargetDevice(devices, deviceId);
            CameraCapability normalizedCap = NormalizeRequestedCapability(capability);

            var cts = new CancellationTokenSource();
            var startedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            _captureCts = cts;
            _captureStartedTcs = startedTcs;
            _activeDevice = selectedDevice;
            _activeCapability = normalizedCap;

            var thread = new Thread(() => RunCaptureThread(selectedDevice, normalizedCap, startedTcs, cts.Token))
            {
                Name = "MirrorCamera.CaptureThread",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };

            _captureThread = thread;
            thread.Start();

            using CancellationTokenRegistration reg = ct.Register(() => startedTcs.TrySetCanceled(ct));
            await startedTcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopCaptureAsync(CancellationToken ct = default)
    {
        CancellationTokenSource? ctsToCancel;
        Thread? threadToJoin;

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ctsToCancel = _captureCts;
            threadToJoin = _captureThread;
            _captureCts = null;
            _captureThread = null;
            _captureStartedTcs = null;
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (ctsToCancel is not null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch
            {
                // Ignore cancellation race.
            }
        }

        if (threadToJoin is not null && threadToJoin.IsAlive && Thread.CurrentThread != threadToJoin)
        {
            await Task.Run(() => threadToJoin.Join(TimeSpan.FromSeconds(3)), CancellationToken.None).ConfigureAwait(false);
        }

        ctsToCancel?.Dispose();
        _isCapturing = false;
        _activeDevice = null;
        _activeCapability = null;
    }

    private static CameraDeviceInfo CreateSyntheticDeviceInfo() =>
        new(
            DeviceId: SyntheticDeviceId,
            DeviceIndex: -1,
            Name: SyntheticDeviceName,
            Capabilities: SyntheticCapabilities);

    private static CameraDeviceInfo ResolveTargetDevice(IReadOnlyList<CameraDeviceInfo> devices, string? deviceId)
    {
        if (string.Equals(deviceId, SyntheticDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return CreateSyntheticDeviceInfo();
        }

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            CameraDeviceInfo? exact = devices.FirstOrDefault(
                d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        // Prefer first physical camera if available, otherwise built-in synthetic test pattern.
        CameraDeviceInfo? firstPhysical = devices.FirstOrDefault(
            d => !string.Equals(d.DeviceId, SyntheticDeviceId, StringComparison.OrdinalIgnoreCase));
        return firstPhysical ?? devices.FirstOrDefault() ?? CreateSyntheticDeviceInfo();
    }

    private static CameraCapability NormalizeRequestedCapability(CameraCapability cap)
    {
        int width = Math.Clamp(cap.Width <= 0 ? 1280 : cap.Width, 320, 3840);
        int height = Math.Clamp(cap.Height <= 0 ? 720 : cap.Height, 240, 2160);
        int fps = Math.Clamp(cap.Fps <= 0 ? 30 : cap.Fps, 5, 120);
        // Ensure even dimensions for YCrCb / NV12 / YUY2 compatibility downstream.
        width &= ~1;
        height &= ~1;
        return new CameraCapability(width, height, fps);
    }

    private void RunCaptureThread(
        CameraDeviceInfo requestedDevice,
        CameraCapability requestedCap,
        TaskCompletionSource<bool> startedTcs,
        CancellationToken ct)
    {
        using var pinnedBuffer = new PinnedFrameBuffer();
        bool useSynthetic = string.Equals(requestedDevice.DeviceId, SyntheticDeviceId, StringComparison.OrdinalIgnoreCase)
                            || requestedDevice.DeviceIndex < 0;

        VideoCapture? capture = null;

        try
        {
            if (!useSynthetic)
            {
                capture = TryOpenPhysicalCamera(requestedDevice.DeviceIndex, requestedCap, out string? openError);
                if (capture is null)
                {
                    // Seamless fallback to synthetic studio pattern when physical webcam is busy/unavailable.
                    useSynthetic = true;
                    _activeDevice = CreateSyntheticDeviceInfo();
                    CaptureError?.Invoke(
                        this,
                        $"Camera '{requestedDevice.Name}' unavailable ({openError ?? "busy or disconnected"}); running {SyntheticDeviceName}.");
                }
            }

            _isCapturing = true;
            startedTcs.TrySetResult(true);

            if (useSynthetic || capture is null)
            {
                RunSyntheticPatternLoop(requestedCap, pinnedBuffer, ct);
            }
            else
            {
                RunPhysicalCaptureLoop(capture, requestedCap, pinnedBuffer, ct);
            }
        }
        catch (OperationCanceledException)
        {
            startedTcs.TrySetCanceled(ct);
        }
        catch (Exception ex)
        {
            CaptureError?.Invoke(this, $"Capture error: {ex.Message}");
            startedTcs.TrySetException(ex);
        }
        finally
        {
            _isCapturing = false;
            capture?.Dispose();
        }
    }

    private static VideoCapture? TryOpenPhysicalCamera(int deviceIndex, CameraCapability cap, out string? failureReason)
    {
        failureReason = null;
        ReadOnlySpan<VideoCaptureAPIs> backends = [VideoCaptureAPIs.DSHOW, VideoCaptureAPIs.MSMF];

        foreach (VideoCaptureAPIs api in backends)
        {
            VideoCapture? vc = null;
            try
            {
                vc = new VideoCapture(deviceIndex, api);
                if (!vc.IsOpened())
                {
                    vc.Dispose();
                    continue;
                }

                // Order of property calls is critical (#6): set MJPG FourCC BEFORE Width/Height/FPS,
                // and re-assert MJPG + FPS if the DSHOW UVC driver resets format on resolution negotiation.
                int mjpgFourCc = VideoWriter.FourCC('M', 'J', 'P', 'G');
                vc.Set(VideoCaptureProperties.FourCC, mjpgFourCc);
                vc.FrameWidth = cap.Width;
                vc.FrameHeight = cap.Height;
                if ((int)vc.Get(VideoCaptureProperties.FourCC) != mjpgFourCc)
                {
                    vc.Set(VideoCaptureProperties.FourCC, mjpgFourCc);
                }
                vc.Fps = cap.Fps;
                vc.BufferSize = 1;

                using var probeMat = new Mat();
                bool gotFrame = false;
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    if (vc.Read(probeMat) && !probeMat.Empty() && probeMat.Width > 0 && probeMat.Height > 0)
                    {
                        gotFrame = true;
                        break;
                    }
                    Thread.Sleep(25);
                }

                if (gotFrame)
                {
                    return vc;
                }

                failureReason = $"{api} opened but returned empty frames";
                vc.Dispose();
            }
            catch (Exception ex)
            {
                failureReason = $"{api}: {ex.Message}";
                vc?.Dispose();
            }
        }

        return null;
    }

    private void RunPhysicalCaptureLoop(
        VideoCapture capture,
        CameraCapability requestedCap,
        PinnedFrameBuffer pinnedBuffer,
        CancellationToken ct)
    {
        using var rawMat = new Mat();
        long frameIndex = 0;
        int consecutiveFailures = 0;

        while (!ct.IsCancellationRequested)
        {
            bool ok;
            try
            {
                ok = capture.Read(rawMat);
            }
            catch (Exception ex)
            {
                CaptureError?.Invoke(this, $"Physical frame read failed: {ex.Message}");
                ok = false;
            }

            if (!ok || rawMat.Empty() || rawMat.Width <= 0 || rawMat.Height <= 0)
            {
                consecutiveFailures++;
                if (consecutiveFailures >= 45)
                {
                    CaptureError?.Invoke(
                        this,
                        "Physical camera stream lost; switching seamlessly to Built-in Test Pattern.");
                    _activeDevice = CreateSyntheticDeviceInfo();
                    RunSyntheticPatternLoop(requestedCap, pinnedBuffer, ct);
                    return;
                }

                if (ct.WaitHandle.WaitOne(15))
                {
                    break;
                }
                continue;
            }

            consecutiveFailures = 0;
            int width = rawMat.Width & ~1;
            int height = rawMat.Height & ~1;
            if (width <= 0 || height <= 0)
            {
                continue;
            }

            long tsTicks = Stopwatch.GetTimestamp();
            VideoFrameBuffer outBuf = pinnedBuffer.EnsureCapacity(width, height, tsTicks, frameIndex++);

            using var dstBgra = Mat.FromPixelData(height, width, MatType.CV_8UC4, outBuf.Data, outBuf.Stride);
            Mat srcView = (rawMat.Width == width && rawMat.Height == height)
                ? rawMat
                : new Mat(rawMat, new Rect(0, 0, width, height));

            try
            {
                ConvertMatToBgra(srcView, dstBgra);
            }
            finally
            {
                if (!ReferenceEquals(srcView, rawMat))
                {
                    srcView.Dispose();
                }
            }

            if (_activeCapability is null || _activeCapability.Width != width || _activeCapability.Height != height)
            {
                _activeCapability = new CameraCapability(width, height, requestedCap.Fps);
            }

            RawFrameArrived?.Invoke(this, outBuf);
        }
    }

    private static void ConvertMatToBgra(Mat src, Mat dstBgra)
    {
        int channels = src.Channels();
        switch (channels)
        {
            case 4:
                src.CopyTo(dstBgra);
                break;
            case 3:
                Cv2.CvtColor(src, dstBgra, ColorConversionCodes.BGR2BGRA);
                break;
            case 1:
                Cv2.CvtColor(src, dstBgra, ColorConversionCodes.GRAY2BGRA);
                break;
            case 2:
                Cv2.CvtColor(src, dstBgra, ColorConversionCodes.YUV2BGRA_YUY2);
                break;
            default:
                src.CopyTo(dstBgra);
                break;
        }
    }

    /// <summary>
    /// Renders a smooth 30fps studio test scene featuring:
    /// - Warm-lit studio room background + SMPTE/Macbeth-style color chart + L/R orientation markers,
    /// - Animated realistic human portrait/silhouette (skin-toned face/neck, hair, shoulders, blinking/swaying)
    ///   so ONNX RVM &amp; Offline Adaptive Segmentation both produce crisp masks,
    /// - Synthetic CMOS low-light chroma/luma sensor grain so Video Denoise &amp; Low-Light Boost visibly shine.
    /// </summary>
    private void RunSyntheticPatternLoop(
        CameraCapability capability,
        PinnedFrameBuffer pinnedBuffer,
        CancellationToken ct)
    {
        int width = capability.Width;
        int height = capability.Height;
        int fps = Math.Clamp(capability.Fps, 10, 60);
        double frameIntervalTicks = Stopwatch.Frequency / (double)fps;

        using var staticBackdrop = BuildStaticStudioBackdrop(width, height);
        using var frameCanvasBgr = new Mat(height, width, MatType.CV_8UC3);

        long startTicks = Stopwatch.GetTimestamp();
        long frameIndex = 0;
        uint rngState = 0x9E3779B9u;

        while (!ct.IsCancellationRequested)
        {
            long targetNextTicks = startTicks + (long)((frameIndex + 1) * frameIntervalTicks);
            double elapsedSeconds = (Stopwatch.GetTimestamp() - startTicks) / (double)Stopwatch.Frequency;

            staticBackdrop.CopyTo(frameCanvasBgr);
            DrawAnimatedStudioSubject(frameCanvasBgr, width, height, elapsedSeconds, frameIndex);

            long tsTicks = Stopwatch.GetTimestamp();
            VideoFrameBuffer outBuf = pinnedBuffer.EnsureCapacity(width, height, tsTicks, frameIndex);
            InjectNoiseAndConvertToBgra(frameCanvasBgr, outBuf, ref rngState);

            RawFrameArrived?.Invoke(this, outBuf);
            frameIndex++;

            long nowTicks = Stopwatch.GetTimestamp();
            long remainingTicks = targetNextTicks - nowTicks;
            if (remainingTicks > 0)
            {
                double remainingMs = remainingTicks * 1000.0 / Stopwatch.Frequency;
                if (remainingMs > 2.0)
                {
                    if (ct.WaitHandle.WaitOne((int)(remainingMs - 1.0)))
                    {
                        break;
                    }
                }

                while (!ct.IsCancellationRequested && Stopwatch.GetTimestamp() < targetNextTicks)
                {
                    Thread.SpinWait(64);
                }
            }
            else if (remainingTicks < -(long)(frameIntervalTicks * 4))
            {
                // Re-anchor clock if thread was paused by debugger or OS sleep.
                startTicks = nowTicks - (long)(frameIndex * frameIntervalTicks);
            }
        }
    }

    private static Mat BuildStaticStudioBackdrop(int width, int height)
    {
        var bg = new Mat(height, width, MatType.CV_8UC3);

        // Studio ambient dark slate gradient wall + warm key-light glow.
        unsafe
        {
            float cx = width * 0.5f;
            float cy = height * 0.42f;
            float invW = 1.0f / width;
            float invH = 1.0f / height;

            for (int y = 0; y < height; y++)
            {
                byte* row = (byte*)(bg.Data + y * bg.Step());
                float ny = y * invH;
                float dy = (y - cy) * invH;

                for (int x = 0; x < width; x++)
                {
                    float nx = x * invW;
                    float dx = (x - cx) * invW;
                    float dist2 = dx * dx + dy * dy;
                    float glow = MathF.Max(0f, 1.0f - dist2 * 2.8f);

                    int b = (int)(30 + 20 * (1f - ny) + 26 * glow);
                    int g = (int)(26 + 18 * (1f - ny) + 22 * glow);
                    int r = (int)(24 + 14 * nx + 28 * glow);

                    row[x * 3 + 0] = (byte)Math.Clamp(b, 0, 255);
                    row[x * 3 + 1] = (byte)Math.Clamp(g, 0, 255);
                    row[x * 3 + 2] = (byte)Math.Clamp(r, 0, 255);
                }
            }
        }

        // Subtle architectural studio shelves / framing grid in background (great for testing Bokeh Blur & PTZ).
        var gridColor = new Scalar(52, 46, 42);
        int step = Math.Max(48, width / 16);
        for (int x = step; x < width; x += step)
        {
            Cv2.Line(bg, new Point(x, 0), new Point(x, height), gridColor, 1);
        }
        for (int y = step; y < height; y += step)
        {
            Cv2.Line(bg, new Point(0, y), new Point(width, y), gridColor, 1);
        }

        // Background studio bookshelf / warm practical lamp bokeh circles (makes Portrait Bokeh shine!).
        Cv2.Circle(bg, new Point((int)(width * 0.16), (int)(height * 0.28)), height / 14, new Scalar(75, 165, 235), -1, LineTypes.AntiAlias);
        Cv2.Circle(bg, new Point((int)(width * 0.16), (int)(height * 0.28)), height / 22, new Scalar(155, 220, 255), -1, LineTypes.AntiAlias);
        Cv2.Circle(bg, new Point((int)(width * 0.84), (int)(height * 0.24)), height / 16, new Scalar(220, 140, 70), -1, LineTypes.AntiAlias);
        Cv2.Circle(bg, new Point((int)(width * 0.84), (int)(height * 0.24)), height / 26, new Scalar(250, 205, 145), -1, LineTypes.AntiAlias);

        // Studio Color Reference Chart on top-right wall (6 swatches for Color/Saturation/Temp testing).
        int chartW = Math.Max(150, width / 7);
        int chartH = Math.Max(90, height / 7);
        int chartX = width - chartW - (width / 28);
        int chartY = height / 12;
        Cv2.Rectangle(bg, new Rect(chartX - 6, chartY - 6, chartW + 12, chartH + 12), new Scalar(22, 24, 30), -1);
        Cv2.Rectangle(bg, new Rect(chartX - 6, chartY - 6, chartW + 12, chartH + 12), new Scalar(95, 105, 120), 1);

        Scalar[] swatches =
        [
            new Scalar(68, 68, 220),   // Red
            new Scalar(72, 185, 65),   // Green
            new Scalar(230, 125, 55),  // Blue
            new Scalar(65, 210, 235),  // Yellow
            new Scalar(205, 85, 195),  // Magenta
            new Scalar(220, 215, 70)   // Cyan
        ];
        int swCols = 3;
        int swRows = 2;
        int cellW = chartW / swCols;
        int cellH = chartH / swRows;
        for (int r = 0; r < swRows; r++)
        {
            for (int c = 0; c < swCols; c++)
            {
                var rect = new Rect(chartX + c * cellW + 2, chartY + r * cellH + 2, cellW - 4, cellH - 4);
                Cv2.Rectangle(bg, rect, swatches[r * swCols + c], -1);
            }
        }

        // Low-light shadow test patch on bottom-left (makes Low-Light Boost & Video Denoise clearly visible).
        int darkBoxX = width / 28;
        int darkBoxY = (int)(height * 0.66);
        int darkBoxW = Math.Max(140, width / 7);
        int darkBoxH = Math.Max(80, height / 8);
        Cv2.Rectangle(bg, new Rect(darkBoxX, darkBoxY, darkBoxW, darkBoxH), new Scalar(14, 15, 18), -1);
        Cv2.Rectangle(bg, new Rect(darkBoxX + darkBoxW / 3, darkBoxY + 8, darkBoxW / 3 - 4, darkBoxH - 16), new Scalar(28, 30, 35), -1);
        Cv2.Rectangle(bg, new Rect(darkBoxX + (2 * darkBoxW) / 3, darkBoxY + 8, darkBoxW / 3 - 8, darkBoxH - 16), new Scalar(46, 48, 56), -1);
        Cv2.Rectangle(bg, new Rect(darkBoxX, darkBoxY, darkBoxW, darkBoxH), new Scalar(80, 88, 102), 1);

        // Clear L / R & MIRROR CAM orientation markers so Mirror H / Mirror V / Rotation are unmistakable.
        double fontScale = Math.Max(0.55, width / 1600.0);
        Cv2.PutText(bg, "L [RAW LEFT]", new Point(darkBoxX, height / 10), HersheyFonts.HersheySimplex, fontScale, new Scalar(245, 165, 95), 2, LineTypes.AntiAlias);
        Cv2.PutText(bg, "[RAW RIGHT] R", new Point(chartX - 20, height - height / 14), HersheyFonts.HersheySimplex, fontScale, new Scalar(140, 215, 110), 2, LineTypes.AntiAlias);

        return bg;
    }

    private static void DrawAnimatedStudioSubject(Mat canvas, int width, int height, double t, long frameIndex)
    {
        // Natural gentle breathing + head/torso sway so motion-adaptive denoise & temporal AI matting work live.
        double swayX = Math.Sin(t * 1.35) * (width * 0.032) + Math.Sin(t * 0.55) * (width * 0.012);
        double bobY = Math.Sin(t * 2.1) * (height * 0.010);

        int centerX = (int)Math.Round(width * 0.50 + swayX);
        int headCenterY = (int)Math.Round(height * 0.41 + bobY);
        int headRx = (int)Math.Round(height * 0.115);
        int headRy = (int)Math.Round(height * 0.150);

        // Torso / studio blazer shoulders
        int shoulderY = (int)Math.Round(height * 0.72 + bobY * 0.6);
        int shoulderRx = (int)Math.Round(height * 0.30);
        int shoulderRy = (int)Math.Round(height * 0.33);

        Cv2.Ellipse(
            canvas,
            new Point(centerX, height + (int)(height * 0.04)),
            new Size(shoulderRx, (int)(height * 0.44)),
            0, 180, 360,
            new Scalar(68, 56, 48), // Tailored charcoal-navy studio jacket
            -1,
            LineTypes.AntiAlias);

        // Inner crew-neck shirt collar
        Cv2.Ellipse(
            canvas,
            new Point(centerX, shoulderY - (int)(height * 0.06)),
            new Size((int)(headRx * 0.85), (int)(headRy * 0.65)),
            0, 0, 180,
            new Scalar(210, 212, 216),
            -1,
            LineTypes.AntiAlias);

        // Back hair silhouette
        Cv2.Ellipse(
            canvas,
            new Point(centerX, headCenterY - (int)(headRy * 0.10)),
            new Size((int)(headRx * 1.14), (int)(headRy * 1.16)),
            0, 0, 360,
            new Scalar(32, 36, 48),
            -1,
            LineTypes.AntiAlias);

        // Neck (warm natural YCrCb skin tone so YCrCb skin-prior + ONNX RVM both lock onto person)
        var neckSkin = new Scalar(128, 158, 206);
        var faceSkin = new Scalar(142, 174, 224);
        var cheekHighlight = new Scalar(156, 188, 236);

        int neckW = (int)(headRx * 0.72);
        int neckH = (int)(headRy * 0.90);
        Cv2.Rectangle(
            canvas,
            new Rect(centerX - neckW / 2, headCenterY + (int)(headRy * 0.55), neckW, neckH),
            neckSkin,
            -1);

        // Ears
        Cv2.Ellipse(canvas, new Point(centerX - headRx, headCenterY + 4), new Size(headRx / 6, headRy / 4), 0, 0, 360, neckSkin, -1, LineTypes.AntiAlias);
        Cv2.Ellipse(canvas, new Point(centerX + headRx, headCenterY + 4), new Size(headRx / 6, headRy / 4), 0, 0, 360, neckSkin, -1, LineTypes.AntiAlias);

        // Face oval
        Cv2.Ellipse(
            canvas,
            new Point(centerX, headCenterY),
            new Size(headRx, headRy),
            0, 0, 360,
            faceSkin,
            -1,
            LineTypes.AntiAlias);

        // Soft key-light highlight on forehead/cheeks
        Cv2.Ellipse(
            canvas,
            new Point(centerX - headRx / 6, headCenterY - headRy / 6),
            new Size((int)(headRx * 0.62), (int)(headRy * 0.62)),
            0, 0, 360,
            cheekHighlight,
            -1,
            LineTypes.AntiAlias);

        // Top hair crown
        Cv2.Ellipse(
            canvas,
            new Point(centerX, headCenterY - (int)(headRy * 0.42)),
            new Size((int)(headRx * 1.06), (int)(headRy * 0.72)),
            0, 175, 365,
            new Scalar(30, 35, 48),
            -1,
            LineTypes.AntiAlias);

        // Eyes (with natural periodic blink every ~3.5s) & eyebrows & subtle smile
        bool blinking = (t % 3.6) > 3.46;
        int eyeOffsetX = (int)(headRx * 0.38);
        int eyeY = headCenterY - (int)(headRy * 0.06);
        int eyeR = Math.Max(3, headRx / 9);

        // Eyebrows
        Cv2.Ellipse(canvas, new Point(centerX - eyeOffsetX, eyeY - eyeR * 2), new Size(eyeR * 2, Math.Max(2, eyeR / 2)), 0, 195, 345, new Scalar(42, 48, 65), Math.Max(2, eyeR / 2), LineTypes.AntiAlias);
        Cv2.Ellipse(canvas, new Point(centerX + eyeOffsetX, eyeY - eyeR * 2), new Size(eyeR * 2, Math.Max(2, eyeR / 2)), 0, 195, 345, new Scalar(42, 48, 65), Math.Max(2, eyeR / 2), LineTypes.AntiAlias);

        if (blinking)
        {
            Cv2.Line(canvas, new Point(centerX - eyeOffsetX - eyeR, eyeY), new Point(centerX - eyeOffsetX + eyeR, eyeY), new Scalar(55, 62, 85), 2, LineTypes.AntiAlias);
            Cv2.Line(canvas, new Point(centerX + eyeOffsetX - eyeR, eyeY), new Point(centerX + eyeOffsetX + eyeR, eyeY), new Scalar(55, 62, 85), 2, LineTypes.AntiAlias);
        }
        else
        {
            Cv2.Ellipse(canvas, new Point(centerX - eyeOffsetX, eyeY), new Size((int)(eyeR * 1.5), eyeR), 0, 0, 360, new Scalar(245, 245, 248), -1, LineTypes.AntiAlias);
            Cv2.Ellipse(canvas, new Point(centerX + eyeOffsetX, eyeY), new Size((int)(eyeR * 1.5), eyeR), 0, 0, 360, new Scalar(245, 245, 248), -1, LineTypes.AntiAlias);
            Cv2.Circle(canvas, new Point(centerX - eyeOffsetX, eyeY), Math.Max(2, (int)(eyeR * 0.72)), new Scalar(48, 42, 36), -1, LineTypes.AntiAlias);
            Cv2.Circle(canvas, new Point(centerX + eyeOffsetX, eyeY), Math.Max(2, (int)(eyeR * 0.72)), new Scalar(48, 42, 36), -1, LineTypes.AntiAlias);
            Cv2.Circle(canvas, new Point(centerX - eyeOffsetX - 1, eyeY - 1), Math.Max(1, eyeR / 4), new Scalar(255, 255, 255), -1, LineTypes.AntiAlias);
            Cv2.Circle(canvas, new Point(centerX + eyeOffsetX - 1, eyeY - 1), Math.Max(1, eyeR / 4), new Scalar(255, 255, 255), -1, LineTypes.AntiAlias);
        }

        // Nose shadow + friendly smile
        Cv2.Line(canvas, new Point(centerX, eyeY + eyeR), new Point(centerX - 2, headCenterY + (int)(headRy * 0.24)), new Scalar(118, 146, 196), Math.Max(2, eyeR / 2), LineTypes.AntiAlias);
        Cv2.Ellipse(
            canvas,
            new Point(centerX, headCenterY + (int)(headRy * 0.42)),
            new Size((int)(headRx * 0.30), (int)(headRy * 0.14)),
            0, 15, 165,
            new Scalar(98, 108, 178),
            Math.Max(2, eyeR / 2 + 1),
            LineTypes.AntiAlias);

        // Subtle studio HUD watermark in top-left corner
        double hudScale = Math.Max(0.45, width / 2100.0);
        Cv2.PutText(
            canvas,
            $"MIRRORCAMERA DEMO STUDIO  {width}x{height}  #{frameIndex:D5}",
            new Point(width / 28, height - height / 16),
            HersheyFonts.HersheySimplex,
            hudScale,
            new Scalar(185, 195, 210),
            1,
            LineTypes.AntiAlias);
    }

    private static unsafe void InjectNoiseAndConvertToBgra(
        Mat srcBgr,
        in VideoFrameBuffer dstBgra,
        ref uint rngSeed)
    {
        int width = dstBgra.Width;
        int height = dstBgra.Height;
        long srcStep = srcBgr.Step();
        int dstStride = dstBgra.Stride;
        byte* srcBase = (byte*)srcBgr.Data;
        byte* dstBase = (byte*)dstBgra.Data;

        uint seedBase = rngSeed ^ 0xA5A55A5Au;
        rngSeed = XorShift32(rngSeed + 0x9E3779B9u);

        Parallel.For(0, height, y =>
        {
            uint s = seedBase ^ (uint)(y * 2654435761u);
            if (s == 0) s = 1;

            byte* srcRow = srcBase + y * srcStep;
            byte* dstRow = dstBase + (long)y * dstStride;

            for (int x = 0; x < width; x++)
            {
                s ^= s << 13;
                s ^= s >> 17;
                s ^= s << 5;

                int b = srcRow[x * 3 + 0];
                int g = srcRow[x * 3 + 1];
                int r = srcRow[x * 3 + 2];

                // Realistic CMOS low-light sensor grain: stronger in dark shadows, subtler in bright highlights.
                int luma = (b + (g << 1) + r) >> 2;
                int grainScale = luma < 80 ? 10 : 5;
                int nB = (((int)(s & 0xFF) - 128) * grainScale) >> 7;
                int nG = (((int)((s >> 8) & 0xFF) - 128) * (grainScale - 2)) >> 7;
                int nR = (((int)((s >> 16) & 0xFF) - 128) * grainScale) >> 7;

                int outB = b + nB;
                int outG = g + nG;
                int outR = r + nR;

                dstRow[x * 4 + 0] = (uint)outB <= 255u ? (byte)outB : (outB < 0 ? (byte)0 : (byte)255);
                dstRow[x * 4 + 1] = (uint)outG <= 255u ? (byte)outG : (outG < 0 ? (byte)0 : (byte)255);
                dstRow[x * 4 + 2] = (uint)outR <= 255u ? (byte)outR : (outR < 0 ? (byte)0 : (byte)255);
                dstRow[x * 4 + 3] = 255;
            }
        });
    }

    private static uint XorShift32(uint x)
    {
        if (x == 0) x = 0x12345678u;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        return x;
    }

    private static IReadOnlyList<CameraCapability> QueryStreamCapabilitiesSafe(DsDevice dsDevice)
    {
        IFilterGraph2? filterGraph = null;
        ICaptureGraphBuilder2? captureGraph = null;
        IBaseFilter? sourceFilter = null;
        object? streamConfigObj = null;

        try
        {
            filterGraph = (IFilterGraph2)new FilterGraph();
            captureGraph = (ICaptureGraphBuilder2)new CaptureGraphBuilder2();

            int hr = captureGraph.SetFiltergraph(filterGraph);
            if (hr < 0)
            {
                return FallbackPhysicalCapabilities;
            }

            hr = filterGraph.AddSourceFilterForMoniker(dsDevice.Mon, null, dsDevice.Name, out sourceFilter);
            if (hr < 0 || sourceFilter is null)
            {
                return FallbackPhysicalCapabilities;
            }

            Guid iidStreamConfig = typeof(IAMStreamConfig).GUID;
            hr = captureGraph.FindInterface(
                PinCategory.Capture,
                MediaType.Video,
                sourceFilter,
                iidStreamConfig,
                out streamConfigObj);

            if ((hr < 0 || streamConfigObj is null) && sourceFilter is not null)
            {
                captureGraph.FindInterface(
                    PinCategory.Preview,
                    MediaType.Video,
                    sourceFilter,
                    iidStreamConfig,
                    out streamConfigObj);
            }

            if (streamConfigObj is not IAMStreamConfig streamConfig)
            {
                return FallbackPhysicalCapabilities;
            }

            hr = streamConfig.GetNumberOfCapabilities(out int count, out int size);
            if (hr < 0 || count <= 0 || size <= 0)
            {
                return FallbackPhysicalCapabilities;
            }

            var discovered = new HashSet<CameraCapability>();
            IntPtr sccBuffer = Marshal.AllocCoTaskMem(size);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    if (streamConfig.GetStreamCaps(i, out AMMediaType mediaType, sccBuffer) < 0 || mediaType is null)
                    {
                        continue;
                    }

                    try
                    {
                        if (mediaType.majorType != MediaType.Video || mediaType.formatPtr == IntPtr.Zero)
                        {
                            continue;
                        }

                        int width = 0;
                        int height = 0;
                        long avgTimePerFrame = 0;

                        if (mediaType.formatType == DirectShowLib.FormatType.VideoInfo &&
                            mediaType.formatSize >= Marshal.SizeOf<VideoInfoHeader>() &&
                            Marshal.PtrToStructure<VideoInfoHeader>(mediaType.formatPtr) is VideoInfoHeader vih)
                        {
                            width = Math.Abs(vih.BmiHeader.Width);
                            height = Math.Abs(vih.BmiHeader.Height);
                            avgTimePerFrame = vih.AvgTimePerFrame;
                        }
                        else if (mediaType.formatType == DirectShowLib.FormatType.VideoInfo2 &&
                                 mediaType.formatSize >= Marshal.SizeOf<VideoInfoHeader2>() &&
                                 Marshal.PtrToStructure<VideoInfoHeader2>(mediaType.formatPtr) is VideoInfoHeader2 vih2)
                        {
                            width = Math.Abs(vih2.BmiHeader.Width);
                            height = Math.Abs(vih2.BmiHeader.Height);
                            avgTimePerFrame = vih2.AvgTimePerFrame;
                        }

                        if (width >= 320 && height >= 240 && width <= 4096 && height <= 2160 &&
                            (width & 1) == 0 && (height & 1) == 0)
                        {
                            int fps = NormalizeStandardFps(avgTimePerFrame);
                            discovered.Add(new CameraCapability(width, height, fps));
                        }
                    }
                    finally
                    {
                        DsUtils.FreeAMMediaType(mediaType);
                    }
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(sccBuffer);
            }

            if (discovered.Count == 0)
            {
                return FallbackPhysicalCapabilities;
            }

            return discovered
                .OrderByDescending(c => c.Width * c.Height)
                .ThenByDescending(c => c.Fps)
                .ThenByDescending(c => c.Width)
                .ToArray();
        }
        catch
        {
            return FallbackPhysicalCapabilities;
        }
        finally
        {
            ReleaseComObjectSafe(streamConfigObj);
            ReleaseComObjectSafe(sourceFilter);
            ReleaseComObjectSafe(captureGraph);
            ReleaseComObjectSafe(filterGraph);
        }
    }

    private static int NormalizeStandardFps(long avgTimePerFrame)
    {
        if (avgTimePerFrame <= 0)
        {
            return 30;
        }

        double rawFps = 10_000_000.0 / avgTimePerFrame;
        int rounded = (int)Math.Round(rawFps);
        return rounded switch
        {
            >= 58 and <= 62 => 60,
            >= 28 and <= 31 => 30,
            >= 23 and <= 25 => 24,
            >= 14 and <= 16 => 15,
            _ => Math.Clamp(rounded, 10, 120)
        };
    }

    private static void ReleaseComObjectSafe(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try
            {
                Marshal.ReleaseComObject(comObj);
            }
            catch
            {
                // Ignore COM cleanup race.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await StopCaptureAsync(CancellationToken.None).ConfigureAwait(false);
        _disposed = true;
        _lifecycleLock.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        StopCaptureAsync(CancellationToken.None).GetAwaiter().GetResult();
        _disposed = true;
        _lifecycleLock.Dispose();
    }
}
