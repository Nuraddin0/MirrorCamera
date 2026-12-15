using System.Diagnostics;
using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;
using MirrorCamera.VideoEngine.Internal;
using OpenCvSharp;

namespace MirrorCamera.VideoEngine;

/// <summary>
/// Coordinates the deterministic 6-stage real-time 30fps studio video pipeline:
/// Capture -> RawAligned Copy (when split/peek) -> Transform -> VideoDenoise ->
/// AI Background Effect -> Color &amp; Lighting -> Dual Fan-Out (clean Virtual Camera feed + WPF UI preview).
/// </summary>
public sealed class VideoPipelineOrchestrator : IVideoPipelineOrchestrator
{
    private const int PreviewRingCount = 3;

    private readonly ICameraCaptureService _captureService;
    private readonly IVideoEffectsProcessor _effectsProcessor;
    private readonly IBackgroundSegmentationService _segmentationService;
    private readonly IVirtualCameraPublisher _virtualCameraPublisher;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _incomingFrameLock = new();
    private readonly object _snapshotLock = new();
    private readonly AutoResetEvent _frameReadySignal = new(false);

    // Triple-buffered "latest frame wins" capture -> processing mailbox (zero lock held during Buffer.MemoryCopy)
    private readonly PinnedFrameBuffer[] _mailboxSlots = [new(), new(), new()];
    private int _writerSlot = 0;
    private int _latestReadySlot = 1;
    private int _readerSlot = 2;
    private bool _hasUnconsumedFrame;

    // Pre-allocated pipeline stage buffers
    private readonly PinnedFrameBuffer _rawAlignedBuffer = new();
    private PinnedFrameBuffer _cleanSlotActive = new();
    private PinnedFrameBuffer _cleanSlotPublished = new();
    private bool _hasPublishedCleanFrame;
    private readonly PinnedFrameBuffer _splitPreviewBuffer = new();

    // Recycled byte[] ring buffer for FrameRenderedEventArgs (zero GC pressure across async WPF Dispatcher renders)
    private readonly byte[]?[] _previewByteRing = new byte[]?[PreviewRingCount];
    private int _previewRingCursor;

    private StudioEffectState _effectState = StudioEffectState.Default;
    private FrameMetrics _latestMetrics;
    private volatile bool _isRunning;
    private volatile bool _isVirtualCameraEnabled = true;
    private int _resetTemporalRequested;

    // Telemetry state
    private long _capturedFrameCount;
    private long _droppedFrames;
    private long _lastCaptureTick;
    private double _smoothedCaptureFps;

    // Virtual camera tracking
    private int _vcamPublishedWidth;
    private int _vcamPublishedHeight;
    private int _vcamPublishedFps;
    private int _targetFps = 30;

    private CancellationTokenSource? _pipelineCts;
    private Thread? _pipelineThread;
    private TaskCompletionSource<bool>? _firstCleanFrameTcs;
    private bool _disposed;

    public VideoPipelineOrchestrator(
        ICameraCaptureService captureService,
        IVideoEffectsProcessor effectsProcessor,
        IBackgroundSegmentationService segmentationService,
        IVirtualCameraPublisher virtualCameraPublisher)
    {
        ArgumentNullException.ThrowIfNull(captureService);
        ArgumentNullException.ThrowIfNull(effectsProcessor);
        ArgumentNullException.ThrowIfNull(segmentationService);
        ArgumentNullException.ThrowIfNull(virtualCameraPublisher);

        _captureService = captureService;
        _effectsProcessor = effectsProcessor;
        _segmentationService = segmentationService;
        _virtualCameraPublisher = virtualCameraPublisher;

        _latestMetrics = new FrameMetrics(
            CaptureFps: 0,
            OutputFps: 0,
            TotalFrameTimeMs: 0,
            SegmentationTimeMs: 0,
            EffectsTimeMs: 0,
            Width: 0,
            Height: 0,
            DroppedFrames: 0,
            AiExecutionProvider: _segmentationService.ExecutionProviderName ?? "CPU");

        _captureService.RawFrameArrived += OnRawFrameArrived;
        _captureService.CaptureError += OnCaptureError;
    }

    public bool IsRunning => _isRunning;

    public bool IsVirtualCameraEnabled
    {
        get => _isVirtualCameraEnabled;
        set
        {
            bool previous = _isVirtualCameraEnabled;
            _isVirtualCameraEnabled = value;
            if (previous && !value && !_isRunning)
            {
                StopVirtualCameraPublisherSafe();
            }
        }
    }

    public StudioEffectState CurrentEffectState => Volatile.Read(ref _effectState);

    public FrameMetrics LatestMetrics => Volatile.Read(ref _latestMetrics);

    public event EventHandler<FrameRenderedEventArgs>? FrameRendered;
    public event EventHandler<string>? PipelineStatusChanged;

    public void UpdateEffectState(StudioEffectState newState)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(newState);

        StudioEffectState prev = Interlocked.Exchange(ref _effectState, newState);

        if (prev.Transform.Rotation != newState.Transform.Rotation ||
            prev.Transform.MirrorHorizontal != newState.Transform.MirrorHorizontal ||
            prev.Transform.MirrorVertical != newState.Transform.MirrorVertical ||
            (prev.VideoDenoise.Enabled && !newState.VideoDenoise.Enabled))
        {
            Interlocked.Exchange(ref _resetTemporalRequested, 1);
        }
    }

    public async Task StartAsync(string cameraDeviceId, CameraCapability capability, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(capability);

        await StopAsync(ct).ConfigureAwait(false);

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _targetFps = Math.Clamp(capability.Fps <= 0 ? 30 : capability.Fps, 5, 120);
            Interlocked.Exchange(ref _droppedFrames, 0);
            Interlocked.Exchange(ref _capturedFrameCount, 0);
            _lastCaptureTick = 0;
            _smoothedCaptureFps = 0;

            lock (_incomingFrameLock)
            {
                _writerSlot = 0;
                _latestReadySlot = 1;
                _readerSlot = 2;
                _hasUnconsumedFrame = false;
            }

            lock (_snapshotLock)
            {
                _hasPublishedCleanFrame = false;
                _firstCleanFrameTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _effectsProcessor.ResetTemporalHistory();
            _segmentationService.ResetTemporalState();

            if (!_segmentationService.IsModelReady)
            {
                try
                {
                    await _segmentationService.InitializeAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    PipelineStatusChanged?.Invoke(this, $"AI segmentation fallback active: {ex.Message}");
                }
            }

            var cts = new CancellationTokenSource();
            _pipelineCts = cts;
            _frameReadySignal.Reset();

            var worker = new Thread(() => RunPipelineWorkerLoop(cts.Token))
            {
                Name = "MirrorCamera.VideoPipeline",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };

            _isRunning = true;
            _pipelineThread = worker;
            worker.Start();

            try
            {
                await _captureService.StartCaptureAsync(cameraDeviceId, capability, ct).ConfigureAwait(false);
            }
            catch
            {
                _isRunning = false;
                cts.Cancel();
                _frameReadySignal.Set();
                worker.Join(TimeSpan.FromSeconds(2));
                cts.Dispose();
                _pipelineCts = null;
                _pipelineThread = null;
                throw;
            }

            string activeName = _captureService.ActiveDevice?.Name ?? cameraDeviceId;
            CameraCapability activeCap = _captureService.ActiveCapability ?? capability;
            PipelineStatusChanged?.Invoke(this, $"Streaming {activeName} ({activeCap.DisplayLabel})");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (!_isRunning && _pipelineThread is null && !_captureService.IsCapturing)
        {
            StopVirtualCameraPublisherSafe();
            return;
        }

        await _captureService.StopCaptureAsync(ct).ConfigureAwait(false);

        CancellationTokenSource? ctsToCancel;
        Thread? threadToJoin;

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _isRunning = false;
            ctsToCancel = _pipelineCts;
            threadToJoin = _pipelineThread;
            _pipelineCts = null;
            _pipelineThread = null;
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

        _frameReadySignal.Set();

        if (threadToJoin is not null && threadToJoin.IsAlive && Thread.CurrentThread != threadToJoin)
        {
            await Task.Run(() => threadToJoin.Join(TimeSpan.FromSeconds(3)), CancellationToken.None).ConfigureAwait(false);
        }

        ctsToCancel?.Dispose();
        StopVirtualCameraPublisherSafe();
        PipelineStatusChanged?.Invoke(this, "Pipeline stopped");
    }

    public async Task<string> SaveSnapshotAsync(string directoryPath, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string resolvedDir = string.IsNullOrWhiteSpace(directoryPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "MirrorCamera")
            : directoryPath;

        Directory.CreateDirectory(resolvedDir);

        Task<bool>? waitTask = null;
        lock (_snapshotLock)
        {
            if (!_hasPublishedCleanFrame && _firstCleanFrameTcs is not null && _isRunning)
            {
                waitTask = _firstCleanFrameTcs.Task;
            }
        }

        if (waitTask is not null)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await waitTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Fall through and check buffer availability below.
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Timed out waiting for first frame.
            }
        }

        byte[] snapshotBgra;
        int width;
        int height;
        int stride;

        lock (_snapshotLock)
        {
            if (!_hasPublishedCleanFrame || _cleanSlotPublished.RawArray is null ||
                _cleanSlotPublished.Width <= 0 || _cleanSlotPublished.Height <= 0)
            {
                throw new InvalidOperationException("No processed video frame is currently available to save a snapshot.");
            }

            width = _cleanSlotPublished.Width;
            height = _cleanSlotPublished.Height;
            stride = _cleanSlotPublished.Stride;
            int totalBytes = stride * height;
            snapshotBgra = new byte[totalBytes];
            Buffer.BlockCopy(_cleanSlotPublished.RawArray, 0, snapshotBgra, 0, totalBytes);
        }

        byte[] pngBytes = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            unsafe
            {
                fixed (byte* ptr = snapshotBgra)
                {
                    using var bgraMat = Mat.FromPixelData(height, width, MatType.CV_8UC4, (IntPtr)ptr, stride);
                    using var bgrMat = new Mat(height, width, MatType.CV_8UC3);
                    Cv2.CvtColor(bgraMat, bgrMat, ColorConversionCodes.BGRA2BGR);
                    if (!Cv2.ImEncode(".png", bgrMat, out byte[] encoded))
                    {
                        throw new InvalidOperationException("Failed to encode clean studio snapshot as PNG.");
                    }
                    return encoded;
                }
            }
        }, ct).ConfigureAwait(false);

        string fileName = $"MirrorCamera_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png";
        string fullPath = Path.Combine(resolvedDir, fileName);
        await File.WriteAllBytesAsync(fullPath, pngBytes, ct).ConfigureAwait(false);
        return fullPath;
    }

    private void OnRawFrameArrived(object? sender, VideoFrameBuffer rawFrame)
    {
        if (!_isRunning || !rawFrame.IsValid)
        {
            return;
        }

        long nowTicks = Stopwatch.GetTimestamp();
        long prevTick = Interlocked.Exchange(ref _lastCaptureTick, nowTicks);
        if (prevTick > 0 && nowTicks > prevTick)
        {
            double instantFps = Stopwatch.Frequency / (double)(nowTicks - prevTick);
            if (instantFps is > 0.5 and < 240.0)
            {
                double currentSmoothed = Volatile.Read(ref _smoothedCaptureFps);
                double updated = currentSmoothed <= 0.1
                    ? instantFps
                    : (currentSmoothed * 0.85 + instantFps * 0.15);
                Volatile.Write(ref _smoothedCaptureFps, updated);
            }
        }

        Interlocked.Increment(ref _capturedFrameCount);

        // Lock-free copy into capture thread's exclusive staging slot (<0.4ms at 1080p)
        int writeIdx = _writerSlot;
        _mailboxSlots[writeIdx].CopyFrom(in rawFrame);

        // 5ns atomic slot-index publish ("latest frame wins" — never blocks capture on processing!)
        lock (_incomingFrameLock)
        {
            if (_hasUnconsumedFrame)
            {
                Interlocked.Increment(ref _droppedFrames);
            }

            _writerSlot = _latestReadySlot;
            _latestReadySlot = writeIdx;
            _hasUnconsumedFrame = true;
        }

        _frameReadySignal.Set();
    }

    private void OnCaptureError(object? sender, string errorMessage)
    {
        PipelineStatusChanged?.Invoke(this, errorMessage);
    }

    private void RunPipelineWorkerLoop(CancellationToken ct)
    {
        long lastOutputTick = 0;
        double smoothedOutputFps = 0.0;
        double smoothedTotalMs = 0.0;
        double smoothedSegMs = 0.0;
        double smoothedEffectsMs = 0.0;
        long outputFrameIndex = 0;

        while (!ct.IsCancellationRequested)
        {
            if (!_frameReadySignal.WaitOne(50))
            {
                if (!_isVirtualCameraEnabled && _virtualCameraPublisher.IsPublishing)
                {
                    StopVirtualCameraPublisherSafe();
                }
                continue;
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            VideoFrameBuffer rawFrame;
            lock (_incomingFrameLock)
            {
                if (!_hasUnconsumedFrame)
                {
                    continue;
                }

                // Zero-copy swap between mailbox latest slot and worker thread's exclusive read slot
                int consumedIdx = _latestReadySlot;
                _latestReadySlot = _readerSlot;
                _readerSlot = consumedIdx;
                _hasUnconsumedFrame = false;
                rawFrame = _mailboxSlots[consumedIdx].AsFrameBuffer(Stopwatch.GetTimestamp(), outputFrameIndex);
            }

            if (!rawFrame.IsValid)
            {
                continue;
            }

            try
            {
                ProcessSingleFrame(
                    in rawFrame,
                    outputFrameIndex++,
                    ref lastOutputTick,
                    ref smoothedOutputFps,
                    ref smoothedTotalMs,
                    ref smoothedSegMs,
                    ref smoothedEffectsMs);
            }
            catch (Exception ex)
            {
                PipelineStatusChanged?.Invoke(this, $"Frame processing warning: {ex.Message}");
            }
        }
    }

    private void ProcessSingleFrame(
        in VideoFrameBuffer rawFrame,
        long frameIndex,
        ref long lastOutputTick,
        ref double smoothedOutputFps,
        ref double smoothedTotalMs,
        ref double smoothedSegMs,
        ref double smoothedEffectsMs)
    {
        long frameStartTick = Stopwatch.GetTimestamp();

        if (Interlocked.Exchange(ref _resetTemporalRequested, 0) != 0)
        {
            _effectsProcessor.ResetTemporalHistory();
            _segmentationService.ResetTemporalState();
        }

        // Atomic lock-free snapshot of immutable StudioEffectState for deterministic 6-stage frame execution
        StudioEffectState state = Volatile.Read(ref _effectState);

        int outWidth = rawFrame.Width;
        int outHeight = rawFrame.Height;
        bool needRawComparison = state.PreviewComparison.IsSplitEnabled || state.PreviewComparison.IsPeekRawActive;

        // Stage 0: RawOutputAlignedFrame copy when Split Compare or Hold-Raw Peek is active
        VideoFrameBuffer rawAlignedFrame = default;
        if (needRawComparison)
        {
            _rawAlignedBuffer.CopyFrom(in rawFrame);
            rawAlignedFrame = _rawAlignedBuffer.AsFrameBuffer(rawFrame.TimestampTicks, frameIndex);
        }

        // Allocate/reuse active clean working buffer
        VideoFrameBuffer workingFrame = _cleanSlotActive.EnsureCapacity(
            outWidth,
            outHeight,
            rawFrame.TimestampTicks,
            frameIndex);

        long effectsStart1 = Stopwatch.GetTimestamp();

        // Stage 1: Transform (Rotation 0/90/180/270, Mirror H/V, Digital PTZ Zoom & Pan)
        _effectsProcessor.ApplyTransform(in rawFrame, in workingFrame, state.Transform);

        // Stage 2: Video Denoise (Motion-adaptive temporal EMA + spatial chroma/luma denoise before AI & sharpen)
        if (state.VideoDenoise.Enabled && state.VideoDenoise.Preset != VideoDenoisePreset.Off)
        {
            _effectsProcessor.ApplyVideoDenoise(in workingFrame, state.VideoDenoise);
        }

        long effectsAfterDenoise = Stopwatch.GetTimestamp();

        // Stage 3: AI Person Segmentation & Background Effect (Blur, Portrait Bokeh, Dim, SolidColor, CustomImage)
        double segStageMs = 0.0;
        if (state.Background.Mode != BackgroundEffectMode.Off)
        {
            long segStart = Stopwatch.GetTimestamp();
            _segmentationService.ApplyBackgroundEffect(in workingFrame, state.Background);
            long segEnd = Stopwatch.GetTimestamp();
            segStageMs = (segEnd - segStart) * 1000.0 / Stopwatch.Frequency;
            if (_segmentationService.LastInferenceMs > 0.01)
            {
                segStageMs = Math.Max(segStageMs, _segmentationService.LastInferenceMs);
            }
        }

        long effectsStart2 = Stopwatch.GetTimestamp();

        // Stage 4: Color & Lighting Studio (Low-Light Boost, Brightness, Contrast, Temp/Tint, Saturation, Sharpness, Vignette)
        if (state.ColorLighting.Enabled)
        {
            _effectsProcessor.ApplyColorAndLighting(in workingFrame, state.ColorLighting);
        }

        long effectsEnd2 = Stopwatch.GetTimestamp();

        // workingFrame is now CleanProcessedFrame!
        VideoFrameBuffer cleanProcessedFrame = workingFrame;

        // Stage 5a: Virtual Camera Publisher (ALWAYS clean processed frame — NEVER send UI split lines to Zoom/Teams!)
        if (_isVirtualCameraEnabled)
        {
            PublishCleanFrameToVirtualCam(in cleanProcessedFrame);
        }
        else if (_virtualCameraPublisher.IsPublishing)
        {
            StopVirtualCameraPublisherSafe();
        }

        // Stage 5b: UI Preview Composition (Split / Peek Raw if active) + Recycled byte[] Event + Telemetry
        EventHandler<FrameRenderedEventArgs>? frameSubscribers = FrameRendered;
        long splitStart = Stopwatch.GetTimestamp();
        VideoFrameBuffer previewSourceFrame;
        if (frameSubscribers is not null && needRawComparison && rawAlignedFrame.IsValid)
        {
            VideoFrameBuffer compositeDst = _splitPreviewBuffer.EnsureCapacity(
                outWidth,
                outHeight,
                rawFrame.TimestampTicks,
                frameIndex);
            _effectsProcessor.ComposeSplitPreview(
                in rawAlignedFrame,
                in cleanProcessedFrame,
                in compositeDst,
                state.PreviewComparison);
            previewSourceFrame = compositeDst;
        }
        else
        {
            previewSourceFrame = cleanProcessedFrame;
        }
        long frameEndTick = Stopwatch.GetTimestamp();

        // Copy preview bytes into recycled 3-slot byte[] ring only when UI subscriber is attached
        byte[]? recycledPreviewArray = frameSubscribers is not null
            ? CopyIntoRecycledPreviewBuffer(in previewSourceFrame)
            : null;

        // Zero-copy swap cleanProcessedFrame into _cleanSlotPublished so SaveSnapshotAsync always gets a clean frame
        lock (_snapshotLock)
        {
            (_cleanSlotActive, _cleanSlotPublished) = (_cleanSlotPublished, _cleanSlotActive);
            _hasPublishedCleanFrame = true;
            _firstCleanFrameTcs?.TrySetResult(true);
        }

        // Compute accurate rolling EMA telemetry (strictly processing work, zero sleep/wait overhead)
        double totalMs = (frameEndTick - frameStartTick) * 1000.0 / Stopwatch.Frequency;
        double effectsMs = ((effectsAfterDenoise - effectsStart1) + (effectsEnd2 - effectsStart2) + (frameEndTick - splitStart))
                           * 1000.0 / Stopwatch.Frequency;

        if (lastOutputTick > 0 && frameEndTick > lastOutputTick)
        {
            double instantOutFps = Stopwatch.Frequency / (double)(frameEndTick - lastOutputTick);
            if (instantOutFps is > 0.5 and < 240.0)
            {
                smoothedOutputFps = smoothedOutputFps <= 0.1
                    ? instantOutFps
                    : (smoothedOutputFps * 0.85 + instantOutFps * 0.15);
            }
        }
        lastOutputTick = frameEndTick;

        smoothedTotalMs = smoothedTotalMs <= 0.01 ? totalMs : (smoothedTotalMs * 0.82 + totalMs * 0.18);
        smoothedEffectsMs = smoothedEffectsMs <= 0.01 ? effectsMs : (smoothedEffectsMs * 0.82 + effectsMs * 0.18);
        smoothedSegMs = state.Background.Mode == BackgroundEffectMode.Off
            ? 0.0
            : (smoothedSegMs <= 0.01 ? segStageMs : (smoothedSegMs * 0.82 + segStageMs * 0.18));

        double capFps = Volatile.Read(ref _smoothedCaptureFps);
        if (capFps <= 0.1)
        {
            capFps = smoothedOutputFps;
        }

        var metrics = new FrameMetrics(
            CaptureFps: Math.Round(capFps, 1),
            OutputFps: Math.Round(smoothedOutputFps, 1),
            TotalFrameTimeMs: Math.Round(smoothedTotalMs, 2),
            SegmentationTimeMs: Math.Round(smoothedSegMs, 2),
            EffectsTimeMs: Math.Round(smoothedEffectsMs, 2),
            Width: outWidth,
            Height: outHeight,
            DroppedFrames: Interlocked.Read(ref _droppedFrames),
            AiExecutionProvider: _segmentationService.ExecutionProviderName ?? "CPU");

        Volatile.Write(ref _latestMetrics, metrics);

        if (frameSubscribers is not null && recycledPreviewArray is not null)
        {
            int byteCount = previewSourceFrame.ByteLength;
            frameSubscribers.Invoke(this, new FrameRenderedEventArgs
            {
                BgraPixels = new ReadOnlyMemory<byte>(recycledPreviewArray, 0, byteCount),
                Width = previewSourceFrame.Width,
                Height = previewSourceFrame.Height,
                Stride = previewSourceFrame.Stride,
                Metrics = metrics
            });
        }
    }

    private void PublishCleanFrameToVirtualCam(in VideoFrameBuffer cleanFrame)
    {
        try
        {
            int fps = _captureService.ActiveCapability?.Fps ?? _targetFps;
            if (fps <= 0) fps = 30;

            bool needsRestart =
                !_virtualCameraPublisher.IsPublishing ||
                _vcamPublishedWidth != cleanFrame.Width ||
                _vcamPublishedHeight != cleanFrame.Height ||
                _vcamPublishedFps != fps;

            if (needsRestart)
            {
                _virtualCameraPublisher.StartPublishing(cleanFrame.Width, cleanFrame.Height, fps);
                _vcamPublishedWidth = cleanFrame.Width;
                _vcamPublishedHeight = cleanFrame.Height;
                _vcamPublishedFps = fps;
            }

            _virtualCameraPublisher.PublishFrame(in cleanFrame);
        }
        catch (Exception ex)
        {
            PipelineStatusChanged?.Invoke(this, $"Virtual camera publish warning: {ex.Message}");
        }
    }

    private void StopVirtualCameraPublisherSafe()
    {
        try
        {
            if (_virtualCameraPublisher.IsPublishing)
            {
                _virtualCameraPublisher.StopPublishing();
            }
        }
        catch
        {
            // Ignore shutdown errors on publisher.
        }
        finally
        {
            _vcamPublishedWidth = 0;
            _vcamPublishedHeight = 0;
            _vcamPublishedFps = 0;
        }
    }

    private unsafe byte[] CopyIntoRecycledPreviewBuffer(in VideoFrameBuffer frame)
    {
        int totalBytes = frame.ByteLength;
        int slot = _previewRingCursor;
        _previewRingCursor = (slot + 1) % PreviewRingCount;

        byte[]? buffer = _previewByteRing[slot];
        if (buffer is null || buffer.Length < totalBytes)
        {
            buffer = new byte[totalBytes];
            _previewByteRing[slot] = buffer;
        }

        fixed (byte* dstPtr = buffer)
        {
            Buffer.MemoryCopy((void*)frame.Data, dstPtr, totalBytes, totalBytes);
        }

        return buffer;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _captureService.RawFrameArrived -= OnRawFrameArrived;
        _captureService.CaptureError -= OnCaptureError;

        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        ReleaseInternalResources();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _captureService.RawFrameArrived -= OnRawFrameArrived;
        _captureService.CaptureError -= OnCaptureError;

        StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        ReleaseInternalResources();
    }

    private void ReleaseInternalResources()
    {
        _disposed = true;
        _frameReadySignal.Dispose();
        _lifecycleLock.Dispose();
        for (int i = 0; i < _mailboxSlots.Length; i++)
        {
            _mailboxSlots[i].Dispose();
        }
        _rawAlignedBuffer.Dispose();
        _cleanSlotActive.Dispose();
        _cleanSlotPublished.Dispose();
        _splitPreviewBuffer.Dispose();
    }
}
