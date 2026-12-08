using System.Runtime.InteropServices;
using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;
using MirrorCamera.VideoEngine;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace MirrorCamera.Tests;

public sealed class VideoEngineTests
{
    private readonly ITestOutputHelper _output;

    public VideoEngineTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class PinnedTestFrame : IDisposable
    {
        public byte[] Bytes { get; }
        private GCHandle _handle;
        public int Width { get; }
        public int Height { get; }
        public int Stride => Width * 4;

        public PinnedTestFrame(int width, int height)
        {
            Width = width;
            Height = height;
            Bytes = new byte[width * height * 4];
            _handle = GCHandle.Alloc(Bytes, GCHandleType.Pinned);
        }

        public VideoFrameBuffer AsBuffer(long frameIndex = 1) => new()
        {
            Data = _handle.AddrOfPinnedObject(),
            Width = Width,
            Height = Height,
            Stride = Stride,
            Format = PixelFormatType.Bgra32,
            TimestampTicks = frameIndex * 333_333,
            FrameIndex = frameIndex
        };

        public void SetPixel(int x, int y, byte b, byte g, byte r, byte a = 255)
        {
            int idx = (y * Width + x) * 4;
            Bytes[idx + 0] = b;
            Bytes[idx + 1] = g;
            Bytes[idx + 2] = r;
            Bytes[idx + 3] = a;
        }

        public (byte B, byte G, byte R, byte A) GetPixel(int x, int y)
        {
            int idx = (y * Width + x) * 4;
            return (Bytes[idx + 0], Bytes[idx + 1], Bytes[idx + 2], Bytes[idx + 3]);
        }

        public void FillRect(int x0, int y0, int w, int h, byte b, byte g, byte r, byte a = 255)
        {
            for (int y = y0; y < y0 + h; y++)
            {
                for (int x = x0; x < x0 + w; x++)
                {
                    SetPixel(x, y, b, g, r, a);
                }
            }
        }

        public void Dispose()
        {
            if (_handle.IsAllocated)
            {
                _handle.Free();
            }
        }
    }

    [Fact]
    public void OpenCvEffects_Transform_MirrorH_MirrorV_Rotations_AndPtzZoomPan()
    {
        using var processor = new OpenCvVideoEffectsProcessor();
        const int w = 160;
        const int h = 160; // square so 90/270 rotations map quadrants cleanly

        using var src = new PinnedTestFrame(w, h);
        using var dst = new PinnedTestFrame(w, h);

        // 4 distinct colored quadrants:
        // TL = Red (0,0,240), TR = Green (0,240,0), BL = Blue (240,0,0), BR = Yellow (0,240,240)
        src.FillRect(0, 0, w / 2, h / 2, b: 0, g: 0, r: 240);
        src.FillRect(w / 2, 0, w / 2, h / 2, b: 0, g: 240, r: 0);
        src.FillRect(0, h / 2, w / 2, h / 2, b: 240, g: 0, r: 0);
        src.FillRect(w / 2, h / 2, w / 2, h / 2, b: 0, g: 240, r: 240);

        // 1. Horizontal Mirror: TL becomes Green, TR becomes Red
        processor.ApplyTransform(src.AsBuffer(), dst.AsBuffer(), new TransformSettings(MirrorHorizontal: true, MirrorVertical: false));
        Assert.Equal((0, 240, 0, 255), dst.GetPixel(20, 20));
        Assert.Equal((0, 0, 240, 255), dst.GetPixel(140, 20));

        // 2. Vertical Flip: TL becomes Blue, BL becomes Red
        processor.ApplyTransform(src.AsBuffer(), dst.AsBuffer(), new TransformSettings(MirrorHorizontal: false, MirrorVertical: true));
        Assert.Equal((240, 0, 0, 255), dst.GetPixel(20, 20));
        Assert.Equal((0, 0, 240, 255), dst.GetPixel(20, 140));

        // 3. Rotation 90° CW: TL moves to TR, BL moves to TL
        processor.ApplyTransform(src.AsBuffer(), dst.AsBuffer(), new TransformSettings(MirrorHorizontal: false, Rotation: RotationAngle.Deg90));
        Assert.Equal((240, 0, 0, 255), dst.GetPixel(20, 20));   // BL -> TL
        Assert.Equal((0, 0, 240, 255), dst.GetPixel(140, 20));  // TL -> TR

        // 4. Rotation 180°: TL moves to BR, BR moves to TL
        processor.ApplyTransform(src.AsBuffer(), dst.AsBuffer(), new TransformSettings(MirrorHorizontal: false, Rotation: RotationAngle.Deg180));
        Assert.Equal((0, 240, 240, 255), dst.GetPixel(20, 20)); // BR -> TL
        Assert.Equal((0, 0, 240, 255), dst.GetPixel(140, 140)); // TL -> BR

        // 5. Rotation 270° CW: TR moves to TL, TL moves to BL
        processor.ApplyTransform(src.AsBuffer(), dst.AsBuffer(), new TransformSettings(MirrorHorizontal: false, Rotation: RotationAngle.Deg270));
        Assert.Equal((0, 240, 0, 255), dst.GetPixel(20, 20));   // TR -> TL
        Assert.Equal((0, 0, 240, 255), dst.GetPixel(20, 140));  // TL -> BL

        // 6. Digital PTZ Zoom 2.0 + Pan (-1, -1) -> entire frame comes from TL (Red)
        processor.ApplyTransform(src.AsBuffer(), dst.AsBuffer(), new TransformSettings(MirrorHorizontal: false, Zoom: 2.0, PanX: -1.0, PanY: -1.0));
        Assert.Equal((0, 0, 240, 255), dst.GetPixel(80, 80));

        // 7. Digital PTZ Zoom 2.0 + Pan (+1, +1) -> entire frame comes from BR (Yellow)
        processor.ApplyTransform(src.AsBuffer(), dst.AsBuffer(), new TransformSettings(MirrorHorizontal: false, Zoom: 2.0, PanX: 1.0, PanY: 1.0));
        Assert.Equal((0, 240, 240, 255), dst.GetPixel(80, 80));
    }

    [Fact]
    public void OpenCvEffects_VideoDenoise_ReducesLowLightGrainVariance()
    {
        using var processor = new OpenCvVideoEffectsProcessor();
        const int w = 256;
        const int h = 144;
        var rng = new Random(42);

        var settings = new VideoDenoiseSettings(
            Enabled: true,
            Preset: VideoDenoisePreset.AggressiveLowLight,
            TemporalStrength: 80.0,
            SpatialStrength: 70.0);

        double rawVarianceSum = 0.0;
        double denoisedVariance = 0.0;

        using var frame = new PinnedTestFrame(w, h);
        for (int f = 0; f < 10; f++)
        {
            // Fill uniform mid-dark surface (90, 90, 90) + heavy synthetic CMOS low-light grain (+/- 24)
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int nB = rng.Next(-24, 25);
                    int nG = rng.Next(-24, 25);
                    int nR = rng.Next(-24, 25);
                    frame.SetPixel(
                        x, y,
                        (byte)Math.Clamp(90 + nB, 0, 255),
                        (byte)Math.Clamp(90 + nG, 0, 255),
                        (byte)Math.Clamp(90 + nR, 0, 255));
                }
            }

            if (f == 9)
            {
                rawVarianceSum = ComputeLumaVariance(frame);
            }

            processor.ApplyVideoDenoise(frame.AsBuffer(f + 1), settings);

            if (f == 9)
            {
                denoisedVariance = ComputeLumaVariance(frame);
            }
        }

        _output.WriteLine($"Low-light grain variance: raw={rawVarianceSum:F2}, denoised={denoisedVariance:F2} (reduction={(1.0 - denoisedVariance / rawVarianceSum) * 100.0:F1}%)");
        Assert.True(denoisedVariance < rawVarianceSum * 0.45,
            $"Expected >55% variance reduction, got raw={rawVarianceSum:F2}, denoised={denoisedVariance:F2}");

        // Ensure ResetTemporalHistory executes cleanly
        processor.ResetTemporalHistory();
        processor.ApplyVideoDenoise(frame.AsBuffer(11), settings);
    }

    [Fact]
    public void OpenCvEffects_ColorAndLighting_AppliesLowLightBoostTemperatureBrightnessAndVignette()
    {
        using var processor = new OpenCvVideoEffectsProcessor();
        const int w = 128;
        const int h = 128;

        // 1. Low-Light Boost lifts dark shadows (40 -> significantly brighter)
        using (var frame = new PinnedTestFrame(w, h))
        {
            frame.FillRect(0, 0, w, h, 40, 40, 40);
            processor.ApplyColorAndLighting(frame.AsBuffer(), new ColorLightingSettings(Enabled: true, LowLightBoost: 80.0));
            var (b, g, r, _) = frame.GetPixel(64, 64);
            Assert.True(r > 70 && g > 70 && b > 70, $"Expected shadow lift >70, got ({r},{g},{b})");
        }

        // 2. Warm Temperature shifts Red > Blue; Cool shifts Blue > Red
        using (var warm = new PinnedTestFrame(w, h))
        using (var cool = new PinnedTestFrame(w, h))
        {
            warm.FillRect(0, 0, w, h, 128, 128, 128);
            cool.FillRect(0, 0, w, h, 128, 128, 128);

            processor.ApplyColorAndLighting(warm.AsBuffer(), new ColorLightingSettings(Enabled: true, Temperature: 80.0));
            processor.ApplyColorAndLighting(cool.AsBuffer(), new ColorLightingSettings(Enabled: true, Temperature: -80.0));

            var wPx = warm.GetPixel(64, 64);
            var cPx = cool.GetPixel(64, 64);
            Assert.True(wPx.R > wPx.B + 15, $"Expected warm R>B, got R={wPx.R}, B={wPx.B}");
            Assert.True(cPx.B > cPx.R + 15, $"Expected cool B>R, got R={cPx.R}, B={cPx.B}");
        }

        // 3. Vignette darkens corners relative to center
        using (var vig = new PinnedTestFrame(w, h))
        {
            vig.FillRect(0, 0, w, h, 180, 180, 180);
            processor.ApplyColorAndLighting(vig.AsBuffer(), new ColorLightingSettings(Enabled: true, Vignette: 90.0));
            var center = vig.GetPixel(w / 2, h / 2);
            var corner = vig.GetPixel(2, 2);
            Assert.True(center.R > corner.R + 30, $"Expected center ({center.R}) brighter than corner ({corner.R})");
        }
    }

    [Fact]
    public void OpenCvEffects_ComposeSplitPreview_RendersDividerAndPeekRaw()
    {
        using var processor = new OpenCvVideoEffectsProcessor();
        const int w = 200;
        const int h = 100;

        using var raw = new PinnedTestFrame(w, h);
        using var proc = new PinnedTestFrame(w, h);
        using var dst = new PinnedTestFrame(w, h);

        raw.FillRect(0, 0, w, h, b: 20, g: 30, r: 220);   // Reddish raw
        proc.FillRect(0, 0, w, h, b: 210, g: 180, r: 20); // Cyan processed

        // Split at 0.5 -> x=100; divider at x=99 (#4F8CFF -> BGRA FF,8C,4F,FF) and x=100 (#F3F6FC -> FC,F6,F3,FF)
        processor.ComposeSplitPreview(
            raw.AsBuffer(),
            proc.AsBuffer(),
            dst.AsBuffer(),
            new PreviewComparisonSettings(IsSplitEnabled: true, SplitRatio: 0.5, IsPeekRawActive: false));

        Assert.Equal((20, 30, 220, 255), dst.GetPixel(25, 50));
        Assert.Equal((210, 180, 20, 255), dst.GetPixel(175, 50));
        Assert.Equal((0xFF, 0x8C, 0x4F, 0xFF), dst.GetPixel(99, 50));
        Assert.Equal((0xFC, 0xF6, 0xF3, 0xFF), dst.GetPixel(100, 50));

        // Peek Raw overrides split and copies raw full-frame
        processor.ComposeSplitPreview(
            raw.AsBuffer(),
            proc.AsBuffer(),
            dst.AsBuffer(),
            new PreviewComparisonSettings(IsSplitEnabled: true, SplitRatio: 0.5, IsPeekRawActive: true));

        Assert.Equal((20, 30, 220, 255), dst.GetPixel(175, 50));
    }

    [Fact]
    public async Task VideoPipelineOrchestrator_PublishesCleanFramesWithoutSplitDivider_AndSavesValidPngSnapshot()
    {
        using var capture = new DirectShowCameraCaptureService();
        using var effects = new OpenCvVideoEffectsProcessor();
        using var seg = new NoOpBackgroundSegmentationService();
        using var spyPublisher = new SpyVirtualCameraPublisher();

        using var orchestrator = new VideoPipelineOrchestrator(capture, effects, seg, spyPublisher);

        // Enable split preview + strong warm color shift so processed != raw and divider appears ONLY in preview
        orchestrator.UpdateEffectState(StudioEffectState.Default with
        {
            ColorLighting = new ColorLightingSettings(Enabled: true, Brightness: 25.0, Temperature: 60.0),
            PreviewComparison = new PreviewComparisonSettings(IsSplitEnabled: true, SplitRatio: 0.5, IsPeekRawActive: false)
        });
        orchestrator.IsVirtualCameraEnabled = true;

        var previewFrameTcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int previewWidth = 0;
        int previewHeight = 0;

        orchestrator.FrameRendered += (_, args) =>
        {
            if (!previewFrameTcs.Task.IsCompleted && spyPublisher.PublishedCount >= 2)
            {
                previewWidth = args.Width;
                previewHeight = args.Height;
                previewFrameTcs.TrySetResult(args.BgraPixels.ToArray());
            }
        };

        string snapshotDir = Path.Combine(Path.GetTempPath(), $"MirrorCamera_TestSnap_{Guid.NewGuid():N}");
        try
        {
            await orchestrator.StartAsync(
                DirectShowCameraCaptureService.SyntheticDeviceId,
                new CameraCapability(640, 360, 30));

            byte[] previewBytes = await previewFrameTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            byte[]? vcamBytes = spyPublisher.LastPublishedCopy;

            Assert.NotNull(vcamBytes);
            Assert.True(spyPublisher.PublishedCount >= 2);
            Assert.Equal(previewWidth, spyPublisher.LastWidth);
            Assert.Equal(previewHeight, spyPublisher.LastHeight);

            int splitX = (int)Math.Round(previewWidth * 0.5);
            int midY = previewHeight / 2;

            // Preview MUST have the 2px #4F8CFF / #F3F6FC split divider at splitX-1 / splitX
            int div0 = (midY * previewWidth + (splitX - 1)) * 4;
            int div1 = (midY * previewWidth + splitX) * 4;
            Assert.Equal(0xFF, previewBytes[div0 + 0]);
            Assert.Equal(0x8C, previewBytes[div0 + 1]);
            Assert.Equal(0x4F, previewBytes[div0 + 2]);
            Assert.Equal(0xFC, previewBytes[div1 + 0]);
            Assert.Equal(0xF6, previewBytes[div1 + 1]);
            Assert.Equal(0xF3, previewBytes[div1 + 2]);

            // VirtualCam clean frame MUST NOT contain the split divider line across the whole vertical column
            int matchingDividerRowsInVcam = 0;
            for (int y = 0; y < previewHeight; y++)
            {
                int idx0 = (y * previewWidth + (splitX - 1)) * 4;
                int idx1 = (y * previewWidth + splitX) * 4;
                if (vcamBytes![idx0 + 0] == 0xFF && vcamBytes[idx0 + 1] == 0x8C && vcamBytes[idx0 + 2] == 0x4F &&
                    vcamBytes[idx1 + 0] == 0xFC && vcamBytes[idx1 + 1] == 0xF6 && vcamBytes[idx1 + 2] == 0xF3)
                {
                    matchingDividerRowsInVcam++;
                }
            }
            Assert.Equal(0, matchingDividerRowsInVcam);

            // SaveSnapshotAsync must output a valid PNG file
            string savedPath = await orchestrator.SaveSnapshotAsync(snapshotDir);
            Assert.True(File.Exists(savedPath));
            byte[] pngBytes = await File.ReadAllBytesAsync(savedPath);
            Assert.True(pngBytes.Length > 1000);
            // PNG signature: 89 50 4E 47 0D 0A 1A 0A
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, pngBytes[..8]);

            using Mat decoded = Cv2.ImRead(savedPath, ImreadModes.Color);
            Assert.False(decoded.Empty());
            Assert.Equal(previewWidth, decoded.Cols);
            Assert.Equal(previewHeight, decoded.Rows);

            await orchestrator.StopAsync();
            Assert.False(orchestrator.IsRunning);
        }
        finally
        {
            if (Directory.Exists(snapshotDir))
            {
                Directory.Delete(snapshotDir, recursive: true);
            }
        }
    }

    private static double ComputeLumaVariance(PinnedTestFrame frame)
    {
        double sum = 0;
        double sumSq = 0;
        int n = frame.Width * frame.Height;
        for (int i = 0; i < frame.Bytes.Length; i += 4)
        {
            double luma = 0.114 * frame.Bytes[i] + 0.587 * frame.Bytes[i + 1] + 0.299 * frame.Bytes[i + 2];
            sum += luma;
            sumSq += luma * luma;
        }

        double mean = sum / n;
        return Math.Max(0.0, (sumSq / n) - (mean * mean));
    }

    private sealed class NoOpBackgroundSegmentationService : IBackgroundSegmentationService
    {
        public bool IsModelReady => true;
        public bool IsAiModelDownloaded => false;
        public string ExecutionProviderName => "NoOp";
        public string EngineStatusText => "NoOp";
        public double LastInferenceMs => 0;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> DownloadModelAsync(IProgress<double>? progress = null, CancellationToken ct = default) => Task.FromResult(false);
        public void ApplyBackgroundEffect(in VideoFrameBuffer frameInPlace, BackgroundSettings settings) { }
        public void ResetTemporalState() { }
        public void Dispose() { }
    }

    private sealed class SpyVirtualCameraPublisher : IVirtualCameraPublisher
    {
        private readonly object _lock = new();
        public bool IsPublishing { get; private set; }
        public int ActiveConsumerCount => 0;
        public int PublishedCount { get; private set; }
        public int LastWidth { get; private set; }
        public int LastHeight { get; private set; }
        public byte[]? LastPublishedCopy { get; private set; }

        public void StartPublishing(int width, int height, int fps)
        {
            IsPublishing = true;
            LastWidth = width;
            LastHeight = height;
        }

        public void PublishFrame(in VideoFrameBuffer cleanProcessedBgraFrame)
        {
            lock (_lock)
            {
                int byteCount = cleanProcessedBgraFrame.Width * cleanProcessedBgraFrame.Height * 4;
                byte[] copy = new byte[byteCount];
                Marshal.Copy(cleanProcessedBgraFrame.Data, copy, 0, byteCount);
                LastPublishedCopy = copy;
                LastWidth = cleanProcessedBgraFrame.Width;
                LastHeight = cleanProcessedBgraFrame.Height;
                PublishedCount++;
            }
        }

        public void StopPublishing() => IsPublishing = false;
        public void Dispose() => StopPublishing();
    }
}
