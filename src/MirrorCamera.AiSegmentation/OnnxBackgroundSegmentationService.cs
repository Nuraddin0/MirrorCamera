using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;
using OpenCvSharp;

[assembly: InternalsVisibleTo("MirrorCamera.Tests")]

namespace MirrorCamera.AiSegmentation;

/// <summary>
/// Real-time 1080p 30fps+ AI background segmentation & halo-free studio background compositor using
/// Robust Video Matting (rvm_mobilenetv3_fp32.onnx) on an asynchronous decoupled ONNX DirectML GPU
/// inference worker with triple-buffered mattes (zero steady-state ONNX blocking on the video pipeline)
/// and offline Adaptive Portrait Matte fallback.
/// </summary>
public sealed class OnnxBackgroundSegmentationService : IBackgroundSegmentationService
{
    public const int RvmInputWidth = 320;
    public const int RvmInputHeight = 192;
    public const float RvmDownsampleRatio = 0.5f;

    private const int RvmPlaneSize = RvmInputWidth * RvmInputHeight;
    private const double MinAsyncDispatchIntervalMs = 20.0;

    private const string StatusDirectMl = "ONNX DirectML GPU";
    private const string StatusOnnxCpu = "ONNX CPU";
    private const string StatusOfflineFallback = "Adaptive Matte (Offline Fallback)";

    private readonly object _pipelineLock = new();
    private readonly object _sessionLock = new();
    private readonly object _mailboxLock = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private readonly string? _customModelOverridePath;
    private readonly bool _forceOfflineFallback;

    private InferenceSession? _onnxSession;
    private bool _usingDirectMl;
    private string? _loadedModelPath;
    private bool _initAttempted;
    private volatile bool _disposed;

    // Single crisp 640x480 BGRA staging frame (pipeline resizes once in ~0.4ms; worker packs BOTH YOLO 640x480 & RVM 320x192!)
    private readonly Mat _stagedInput640x480 = new(YoloPersonGateSegmenter.InputHeight, YoloPersonGateSegmenter.InputWidth, MatType.CV_8UC4);
    private readonly Mat _workerInput640x480 = new(YoloPersonGateSegmenter.InputHeight, YoloPersonGateSegmenter.InputWidth, MatType.CV_8UC4);
    private readonly float[] _workerNchwBuffer = new float[3 * RvmPlaneSize];

    private readonly DenseTensor<float> _srcTensor;
    private readonly NamedOnnxValue _srcNamedValue;
    private readonly NamedOnnxValue _downsampleNamedValue;
    private readonly NamedOnnxValue[] _runInputs = new NamedOnnxValue[6];

    private RecurrentSlot _r1 = new(AiModelConstants.RvmInputR1);
    private RecurrentSlot _r2 = new(AiModelConstants.RvmInputR2);
    private RecurrentSlot _r3 = new(AiModelConstants.RvmInputR3);
    private RecurrentSlot _r4 = new(AiModelConstants.RvmInputR4);

    // Triple-buffered matte slots (0, 1, 2): worker writes _workerSlot, swaps with _latestSlot;
    // pipeline swaps _readerSlot with _latestSlot and composites completely lock-free!
    private readonly MatteSlot[] _matteSlots = [new MatteSlot(), new MatteSlot(), new MatteSlot()];
    private int _workerSlotIndex = 0;
    private int _latestSlotIndex = 1;
    private int _readerSlotIndex = 2;
    private long _latestPublishedSeq;
    private long _readerConsumedSeq;
    private bool _hasPublishedMatte;
    private bool _lastModeWasOff = true;

    // Dedicated async ONNX inference worker
    private readonly AutoResetEvent _workAvailableEvent = new(false);
    private readonly ManualResetEventSlim _syncMatteCompletedEvent = new(false);
    private readonly Thread _inferenceThread;
    private volatile bool _stopWorker;
    private bool _workerBusy;
    private bool _hasPendingWork;
    private bool _pendingTemporalReset;
    private long _lastDispatchStamp;

    private readonly AdaptivePortraitFallbackSegmenter _fallbackSegmenter = new();
    private readonly YoloPersonGateSegmenter _personGateSegmenter = new();
    private readonly BackgroundCompositor _compositor = new();

    private volatile bool _isModelReady;
    private volatile bool _isAiModelDownloaded;
    private volatile string _executionProviderName = "OpenCV-Fallback";
    private volatile string _engineStatusText = StatusOfflineFallback;
    private double _lastInferenceMs;

    public OnnxBackgroundSegmentationService()
        : this(customModelOverridePath: null, forceOfflineFallback: false)
    {
    }

    internal OnnxBackgroundSegmentationService(string? customModelOverridePath, bool forceOfflineFallback = false)
    {
        _customModelOverridePath = customModelOverridePath;
        _forceOfflineFallback = forceOfflineFallback;

        _srcTensor = new DenseTensor<float>(_workerNchwBuffer, [1, 3, RvmInputHeight, RvmInputWidth]);
        _srcNamedValue = NamedOnnxValue.CreateFromTensor(AiModelConstants.RvmInputSrc, _srcTensor);

        var downsampleTensor = new DenseTensor<float>(new float[] { RvmDownsampleRatio }, [1]);
        _downsampleNamedValue = NamedOnnxValue.CreateFromTensor(AiModelConstants.RvmInputDownsampleRatio, downsampleTensor);

        ResetRecurrentSlotsCore(shrinkToScalar4D: true);

        if (!_forceOfflineFallback)
        {
            string? existing = ModelAssetLocator.ResolveExistingModelPath(_customModelOverridePath);
            _isAiModelDownloaded = existing is not null;
        }

        _inferenceThread = new Thread(InferenceWorkerLoop)
        {
            Name = "MirrorCamera.OnnxSegmentationWorker",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _inferenceThread.Start();
    }

    public bool IsModelReady => _isModelReady;

    public bool IsAiModelDownloaded => _isAiModelDownloaded;

    public string ExecutionProviderName => _executionProviderName;

    public string EngineStatusText => _engineStatusText;

    public double LastInferenceMs => Volatile.Read(ref _lastInferenceMs);

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() => InitializeSyncCore(), ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<bool> DownloadModelAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using HttpClient httpClient = new()
            {
                Timeout = TimeSpan.FromMinutes(5)
            };

            string? rvmPath = ModelAssetLocator.ResolveExistingModelPath(_customModelOverridePath);
            if (rvmPath is null || !ModelAssetLocator.VerifySha256(rvmPath, AiModelConstants.RvmModelSha256))
            {
                var rvmProgress = progress is null ? null : new Progress<double>(p => progress.Report(p * 0.55));
                rvmPath = await ModelAssetLocator
                    .DownloadRvmModelAsync(httpClient, rvmProgress, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                progress?.Report(0.55);
            }

            // Also ensure the secondary YOLO11n-seg Semantic Person Gate model is present
            string? gatePath = ModelAssetLocator.ResolveExistingPersonGateModelPath(rvmPath);
            if (gatePath is null || !ModelAssetLocator.VerifySha256(gatePath, ModelAssetLocator.PersonGateModelSha256))
            {
                try
                {
                    var gateProgress = progress is null ? null : new Progress<double>(p => progress.Report(0.55 + p * 0.45));
                    await ModelAssetLocator
                        .DownloadPersonGateModelAsync(httpClient, gateProgress, ct)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // RVM still works cleanly even if secondary gate download fails offline
                }
            }

            progress?.Report(1.0);
            await Task.Run(() => TryLoadOnnxSession(rvmPath), ct).ConfigureAwait(false);
            return _onnxSession is not null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void ApplyBackgroundEffect(in VideoFrameBuffer frameInPlace, BackgroundSettings settings)
    {
        if (_disposed || !frameInPlace.IsValid)
        {
            return;
        }

        if (settings.Mode == BackgroundEffectMode.Off)
        {
            lock (_mailboxLock)
            {
                _lastModeWasOff = true;
            }

            return;
        }

        lock (_pipelineLock)
        {
            if (_disposed)
            {
                return;
            }

            if (!_initAttempted)
            {
                InitializeSyncCore();
            }

            long startStamp = Stopwatch.GetTimestamp();

            bool needSyncFirstMatte;
            bool shouldDispatchAsync;

            lock (_mailboxLock)
            {
                needSyncFirstMatte = !_hasPublishedMatte || _lastModeWasOff;
                _lastModeWasOff = false;

                double sinceLastDispatchMs = _lastDispatchStamp == 0
                    ? double.MaxValue
                    : Stopwatch.GetElapsedTime(_lastDispatchStamp).TotalMilliseconds;

                shouldDispatchAsync = needSyncFirstMatte || (!_workerBusy && sinceLastDispatchMs >= MinAsyncDispatchIntervalMs);
            }

            if (shouldDispatchAsync)
            {
                // Single fast Linear resize to 640x480 (~0.45ms at 1080p) — worker extracts both
                // crisp 640x480 YOLO11n-seg and 320x192 RVM tensors completely off the video thread!
                using var fullMat = Mat.FromPixelData(frameInPlace.Height, frameInPlace.Width, MatType.CV_8UC4, frameInPlace.Data, frameInPlace.Stride);
                lock (_mailboxLock)
                {
                    Cv2.Resize(fullMat, _stagedInput640x480, new Size(YoloPersonGateSegmenter.InputWidth, YoloPersonGateSegmenter.InputHeight), 0, 0, InterpolationFlags.Linear);

                    if (needSyncFirstMatte)
                    {
                        _syncMatteCompletedEvent.Reset();
                    }

                    _hasPendingWork = true;
                    _workerBusy = true;
                    _lastDispatchStamp = Stopwatch.GetTimestamp();
                }

                _workAvailableEvent.Set();

                if (needSyncFirstMatte)
                {
                    // Synchronously wait ONLY on Frame #1 / post-reset / Off->Active transition so there is
                    // zero unblurred flash and deterministic unit tests get an immediate fresh matte.
                    _syncMatteCompletedEvent.Wait(millisecondsTimeout: 5000);
                }
            }

            // Acquire latest completed triple-buffered matte (lock-free during entire compositing!)
            MatteSlot? readerSlot = AcquireLatestMatteSlot();
            if (readerSlot is not null && readerSlot.HasValidData)
            {
                _compositor.Composite(
                    frameInPlace,
                    readerSlot.AlphaFloat,
                    readerSlot.HasFgr ? readerSlot.FgrNchw : null,
                    RvmInputWidth,
                    RvmInputHeight,
                    settings);
            }

            double blockingMs = Stopwatch.GetElapsedTime(startStamp).TotalMilliseconds;
            Volatile.Write(ref _lastInferenceMs, blockingMs);
        }
    }

    public void ResetTemporalState()
    {
        if (_disposed)
        {
            return;
        }

        lock (_mailboxLock)
        {
            _pendingTemporalReset = true;
            _hasPublishedMatte = false;
            _lastModeWasOff = true;
        }
    }

    private MatteSlot? AcquireLatestMatteSlot()
    {
        lock (_mailboxLock)
        {
            if (!_hasPublishedMatte)
            {
                return null;
            }

            if (_latestPublishedSeq > _readerConsumedSeq)
            {
                (_readerSlotIndex, _latestSlotIndex) = (_latestSlotIndex, _readerSlotIndex);
                _readerConsumedSeq = _latestPublishedSeq;
            }

            return _matteSlots[_readerSlotIndex];
        }
    }

    private void InferenceWorkerLoop()
    {
        while (true)
        {
            _workAvailableEvent.WaitOne();
            if (_stopWorker)
            {
                break;
            }

            while (!_stopWorker)
            {
                bool doReset;

                lock (_mailboxLock)
                {
                    if (!_hasPendingWork)
                    {
                        _workerBusy = false;
                        break;
                    }

                    _hasPendingWork = false;
                    doReset = _pendingTemporalReset;
                    _pendingTemporalReset = false;
                    _stagedInput640x480.CopyTo(_workerInput640x480);
                }

                MatteSlot targetSlot = _matteSlots[_workerSlotIndex];

                lock (_sessionLock)
                {
                    if (_stopWorker || _disposed)
                    {
                        break;
                    }

                    if (doReset)
                    {
                        ResetRecurrentSlotsCore(shrinkToScalar4D: false);
                        _personGateSegmenter.Reset();
                        _fallbackSegmenter.Reset();
                    }

                    RunWorkerInferenceIntoSlotLocked(targetSlot);
                }

                lock (_mailboxLock)
                {
                    (_workerSlotIndex, _latestSlotIndex) = (_latestSlotIndex, _workerSlotIndex);
                    _latestPublishedSeq++;
                    _hasPublishedMatte = true;
                    _syncMatteCompletedEvent.Set();

                    if (!_hasPendingWork)
                    {
                        _workerBusy = false;
                        break;
                    }
                }
            }
        }
    }

    private void RunWorkerInferenceIntoSlotLocked(MatteSlot targetSlot)
    {
        if (_onnxSession is not null)
        {
            var workerFrame = new VideoFrameBuffer
            {
                Data = _workerInput640x480.Data,
                Width = _workerInput640x480.Width,
                Height = _workerInput640x480.Height,
                Stride = (int)_workerInput640x480.Step(),
                Format = PixelFormatType.Bgra32
            };
            PackDownsampledBgraToNchwRgb(workerFrame, _workerNchwBuffer);

            try
            {
                ExecuteSessionGraphIntoSlotLocked(targetSlot, applySemanticGate: true);
                return;
            }
            catch
            {
                if (_usingDirectMl && _loadedModelPath is not null && TryRebuildCpuSessionLocked(_loadedModelPath))
                {
                    try
                    {
                        ExecuteSessionGraphIntoSlotLocked(targetSlot, applySemanticGate: true);
                        return;
                    }
                    catch
                    {
                        // Fall through to offline adaptive fallback
                    }
                }

                ActivateFallbackModeLocked(isDownloaded: _isAiModelDownloaded);
            }
        }

        Mat fallbackMask = _fallbackSegmenter.ComputeAlphaMask(_workerInput640x480);
        Cv2.Resize(fallbackMask, targetSlot.AlphaFloat, new Size(RvmInputWidth, RvmInputHeight), 0, 0, InterpolationFlags.Linear);
        targetSlot.HasFgr = false;
        targetSlot.HasValidData = true;
    }

    private void InitializeSyncCore()
    {
        lock (_sessionLock)
        {
            if (_disposed)
            {
                return;
            }

            _initAttempted = true;

            if (_forceOfflineFallback)
            {
                ActivateFallbackModeLocked(isDownloaded: false);
                return;
            }

            string? modelPath = ModelAssetLocator.ResolveExistingModelPath(_customModelOverridePath);
            if (modelPath is null)
            {
                ActivateFallbackModeLocked(isDownloaded: false);
                return;
            }

            TryLoadOnnxSessionLocked(modelPath);
        }
    }

    private void TryLoadOnnxSession(string modelPath)
    {
        lock (_sessionLock)
        {
            if (_disposed)
            {
                return;
            }

            TryLoadOnnxSessionLocked(modelPath);
        }
    }

    private void TryLoadOnnxSessionLocked(string modelPath)
    {
        InferenceSession? newSession = null;
        bool directMlLoaded = false;

        IReadOnlyList<DxgiAdapterSelector.HardwareAdapterCandidate> hardwareGpus = DxgiAdapterSelector.GetRankedHardwareAdapters();
        foreach (DxgiAdapterSelector.HardwareAdapterCandidate gpu in hardwareGpus)
        {
            try
            {
                using var dmlOptions = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    EnableMemoryPattern = false,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
                };
                dmlOptions.AddFreeDimensionOverrideByName("batch_size", 1);
                dmlOptions.AppendExecutionProvider_DML(gpu.DeviceId);

                newSession = new InferenceSession(modelPath, dmlOptions);
                directMlLoaded = true;
                break;
            }
            catch
            {
                newSession?.Dispose();
                newSession = null;
                directMlLoaded = false;
            }
        }

        if (newSession is null)
        {
            try
            {
                using var cpuOptions = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
                    InterOpNumThreads = 1,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
                };
                cpuOptions.AddFreeDimensionOverrideByName("batch_size", 1);

                newSession = new InferenceSession(modelPath, cpuOptions);
            }
            catch
            {
                newSession?.Dispose();
                newSession = null;
            }
        }

        if (_disposed)
        {
            newSession?.Dispose();
            return;
        }

        InferenceSession? oldSession = _onnxSession;
        _onnxSession = newSession;
        oldSession?.Dispose();

        ResetRecurrentSlotsCore(shrinkToScalar4D: true);

        if (newSession is not null)
        {
            _loadedModelPath = modelPath;
            _usingDirectMl = directMlLoaded;
            _isAiModelDownloaded = true;
            _isModelReady = true;
            _executionProviderName = directMlLoaded ? "DirectML" : "CPU";
            _engineStatusText = directMlLoaded ? StatusDirectMl : StatusOnnxCpu;

            PreWarmSessionLocked();

            // Load secondary YOLO11n-seg Semantic Person Gate to eliminate false positives on
            // black curtains, dark chairs, and background clutter.
            string? personGatePath = ModelAssetLocator.ResolveExistingPersonGateModelPath(modelPath);
            if (personGatePath is not null)
            {
                _personGateSegmenter.TryLoad(personGatePath, hardwareGpus);
            }
        }
        else
        {
            ActivateFallbackModeLocked(isDownloaded: ModelAssetLocator.IsPlausibleOnnxFile(modelPath));
        }

        lock (_mailboxLock)
        {
            _hasPublishedMatte = false;
        }
    }

    private void PreWarmSessionLocked()
    {
        if (_onnxSession is null)
        {
            return;
        }

        MatteSlot warmSlot = _matteSlots[_workerSlotIndex];

        try
        {
            Array.Clear(_workerNchwBuffer);
            ExecuteSessionGraphIntoSlotLocked(warmSlot, applySemanticGate: false);
            ExecuteSessionGraphIntoSlotLocked(warmSlot, applySemanticGate: false);
            ResetRecurrentSlotsCore(shrinkToScalar4D: false);
            warmSlot.HasValidData = false;
            warmSlot.HasFgr = false;
        }
        catch
        {
            if (_usingDirectMl && _loadedModelPath is not null && TryRebuildCpuSessionLocked(_loadedModelPath))
            {
                try
                {
                    Array.Clear(_workerNchwBuffer);
                    ExecuteSessionGraphIntoSlotLocked(warmSlot, applySemanticGate: false);
                    ResetRecurrentSlotsCore(shrinkToScalar4D: false);
                    warmSlot.HasValidData = false;
                    warmSlot.HasFgr = false;
                }
                catch
                {
                    ActivateFallbackModeLocked(isDownloaded: _isAiModelDownloaded);
                }
            }
        }
    }

    private void ActivateFallbackModeLocked(bool isDownloaded)
    {
        _onnxSession?.Dispose();
        _onnxSession = null;
        _usingDirectMl = false;
        _isAiModelDownloaded = isDownloaded;
        _isModelReady = true;
        _executionProviderName = "OpenCV-Fallback";
        _engineStatusText = StatusOfflineFallback;
    }

    private bool TryRebuildCpuSessionLocked(string modelPath)
    {
        try
        {
            using var cpuOptions = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
                InterOpNumThreads = 1,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
            };
            cpuOptions.AddFreeDimensionOverrideByName("batch_size", 1);

            var cpuSession = new InferenceSession(modelPath, cpuOptions);
            _onnxSession?.Dispose();
            _onnxSession = cpuSession;
            _usingDirectMl = false;
            ResetRecurrentSlotsCore(shrinkToScalar4D: true);
            _executionProviderName = "CPU";
            _engineStatusText = StatusOnnxCpu;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe void PackDownsampledBgraToNchwRgb(in VideoFrameBuffer frame, float[] dstNchwBuffer)
    {
        int srcW = frame.Width;
        int srcH = frame.Height;
        int srcStride = frame.Stride;
        byte* srcBase = (byte*)frame.Data;

        const float inv255 = 1.0f / (255.0f * 256.0f);

        Span<int> x0Arr = stackalloc int[RvmInputWidth];
        Span<int> x1Arr = stackalloc int[RvmInputWidth];
        Span<int> wxArr = stackalloc int[RvmInputWidth];

        float scaleX = (float)srcW / RvmInputWidth;
        for (int dx = 0; dx < RvmInputWidth; dx++)
        {
            float sx = (dx + 0.5f) * scaleX - 0.5f;
            int ix = (int)MathF.Floor(sx);
            int fx = (int)((sx - ix) * 16.0f + 0.5f);
            x0Arr[dx] = Math.Clamp(ix, 0, srcW - 1) * 4;
            x1Arr[dx] = Math.Clamp(ix + 1, 0, srcW - 1) * 4;
            wxArr[dx] = Math.Clamp(fx, 0, 16);
        }

        float scaleY = (float)srcH / RvmInputHeight;

        fixed (float* dstPtr = dstNchwBuffer)
        {
            float* rPlane = dstPtr;
            float* gPlane = dstPtr + RvmPlaneSize;
            float* bPlane = dstPtr + RvmPlaneSize * 2;

            for (int dy = 0; dy < RvmInputHeight; dy++)
            {
                float sy = (dy + 0.5f) * scaleY - 0.5f;
                int iy = (int)MathF.Floor(sy);
                int wy = Math.Clamp((int)((sy - iy) * 16.0f + 0.5f), 0, 16);
                int wy0 = 16 - wy;

                int y0 = Math.Clamp(iy, 0, srcH - 1);
                int y1 = Math.Clamp(iy + 1, 0, srcH - 1);

                byte* row0 = srcBase + (long)y0 * srcStride;
                byte* row1 = srcBase + (long)y1 * srcStride;
                int dstRowOffset = dy * RvmInputWidth;

                for (int dx = 0; dx < RvmInputWidth; dx++)
                {
                    int o0 = x0Arr[dx];
                    int o1 = x1Arr[dx];
                    int wx1 = wxArr[dx];
                    int wx0 = 16 - wx1;

                    int w00 = wy0 * wx0;
                    int w01 = wy0 * wx1;
                    int w10 = wy * wx0;
                    int w11 = wy * wx1;

                    int bSum = row0[o0] * w00 + row0[o1] * w01 + row1[o0] * w10 + row1[o1] * w11;
                    int gSum = row0[o0 + 1] * w00 + row0[o1 + 1] * w01 + row1[o0 + 1] * w10 + row1[o1 + 1] * w11;
                    int rSum = row0[o0 + 2] * w00 + row0[o1 + 2] * w01 + row1[o0 + 2] * w10 + row1[o1 + 2] * w11;

                    int dstIdx = dstRowOffset + dx;
                    rPlane[dstIdx] = rSum * inv255;
                    gPlane[dstIdx] = gSum * inv255;
                    bPlane[dstIdx] = bSum * inv255;
                }
            }
        }
    }

    private void ExecuteSessionGraphIntoSlotLocked(MatteSlot targetSlot, bool applySemanticGate)
    {
        _runInputs[0] = _srcNamedValue;
        _runInputs[1] = _r1.NamedValue;
        _runInputs[2] = _r2.NamedValue;
        _runInputs[3] = _r3.NamedValue;
        _runInputs[4] = _r4.NamedValue;
        _runInputs[5] = _downsampleNamedValue;

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = _onnxSession!.Run(_runInputs);

        foreach (DisposableNamedOnnxValue output in results)
        {
            switch (output.Name)
            {
                case AiModelConstants.RvmOutputPha:
                    CopyTensorToPhaMat(output.AsTensor<float>(), targetSlot.AlphaFloat);
                    targetSlot.HasValidData = true;
                    break;
                case AiModelConstants.RvmOutputFgr:
                    targetSlot.HasFgr = CopyTensorToFgrBuffer(output.AsTensor<float>(), targetSlot.FgrNchw);
                    break;
                case AiModelConstants.RvmOutputR1:
                    _r1.CopyFrom(output.AsTensor<float>());
                    break;
                case AiModelConstants.RvmOutputR2:
                    _r2.CopyFrom(output.AsTensor<float>());
                    break;
                case AiModelConstants.RvmOutputR3:
                    _r3.CopyFrom(output.AsTensor<float>());
                    break;
                case AiModelConstants.RvmOutputR4:
                    _r4.CopyFrom(output.AsTensor<float>());
                    break;
            }
        }

        // Fuse RVM's fine hair alpha matte with YOLO11n-seg's semantic COCO 'person' gate
        // using the crisp native 640x480 frame on this async GPU worker thread!
        if (applySemanticGate && targetSlot.HasValidData && _personGateSegmenter.IsLoaded)
        {
            _personGateSegmenter.ApplySemanticGateFromBgra640x480(_workerInput640x480, RvmInputWidth, RvmInputHeight, targetSlot.AlphaFloat);
        }
    }

    private static unsafe void CopyTensorToPhaMat(Tensor<float> phaTensor, Mat dstPhaFloat)
    {
        Span<float> dstSpan = new((void*)dstPhaFloat.Data, RvmPlaneSize);

        if (phaTensor is DenseTensor<float> dense && dense.Buffer.Length >= RvmPlaneSize)
        {
            dense.Buffer.Span[..RvmPlaneSize].CopyTo(dstSpan);
            return;
        }

        int i = 0;
        foreach (float val in phaTensor)
        {
            if (i >= RvmPlaneSize)
            {
                break;
            }

            dstSpan[i++] = val;
        }
    }

    private static bool CopyTensorToFgrBuffer(Tensor<float> fgrTensor, float[] dstFgrBuffer)
    {
        int expectedCount = dstFgrBuffer.Length;
        if (fgrTensor is DenseTensor<float> dense && dense.Buffer.Length >= expectedCount)
        {
            dense.Buffer.Span[..expectedCount].CopyTo(dstFgrBuffer);
            return true;
        }

        return false;
    }

    private void ResetRecurrentSlotsCore(bool shrinkToScalar4D)
    {
        _r1.Reset(shrinkToScalar4D);
        _r2.Reset(shrinkToScalar4D);
        _r3.Reset(shrinkToScalar4D);
        _r4.Reset(shrinkToScalar4D);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopWorker = true;
        _workAvailableEvent.Set();
        _syncMatteCompletedEvent.Set();

        if (_inferenceThread.IsAlive)
        {
            _inferenceThread.Join(millisecondsTimeout: 3000);
        }

        lock (_pipelineLock)
        {
            lock (_sessionLock)
            {
                _onnxSession?.Dispose();
                _onnxSession = null;
                _personGateSegmenter.Dispose();
                _fallbackSegmenter.Dispose();
                _compositor.Dispose();
                _stagedInput640x480.Dispose();
                _workerInput640x480.Dispose();

                foreach (MatteSlot slot in _matteSlots)
                {
                    slot.Dispose();
                }
            }
        }

        _workAvailableEvent.Dispose();
        _syncMatteCompletedEvent.Dispose();
        _lifecycleGate.Dispose();
    }

    private sealed class MatteSlot : IDisposable
    {
        public Mat AlphaFloat { get; } = new(RvmInputHeight, RvmInputWidth, MatType.CV_32FC1);
        public float[] FgrNchw { get; } = new float[3 * RvmPlaneSize];
        public bool HasFgr;
        public bool HasValidData;

        public void Dispose() => AlphaFloat.Dispose();
    }

    private struct RecurrentSlot
    {
        private readonly string _inputName;
        private float[] _buffer;
        private int[] _dims;

        public NamedOnnxValue NamedValue { get; private set; }

        public RecurrentSlot(string inputName)
        {
            _inputName = inputName;
            _buffer = [0f];
            _dims = [1, 1, 1, 1];
            NamedValue = NamedOnnxValue.CreateFromTensor(_inputName, new DenseTensor<float>(_buffer, _dims));
        }

        public void Reset(bool shrinkToScalar4D)
        {
            if (!shrinkToScalar4D && _buffer.Length > 1)
            {
                Array.Clear(_buffer);
                return;
            }

            if (_dims.Length == 4 && _dims[0] == 1 && _dims[1] == 1 && _dims[2] == 1 && _dims[3] == 1)
            {
                _buffer[0] = 0f;
                return;
            }

            _buffer = [0f];
            _dims = [1, 1, 1, 1];
            NamedValue = NamedOnnxValue.CreateFromTensor(_inputName, new DenseTensor<float>(_buffer, _dims));
        }

        public void CopyFrom(Tensor<float> source)
        {
            ReadOnlySpan<int> srcDims = source.Dimensions;
            int totalLength = (int)source.Length;

            bool sameShape = _dims.Length == srcDims.Length && _buffer.Length == totalLength;
            if (sameShape)
            {
                for (int d = 0; d < srcDims.Length; d++)
                {
                    if (_dims[d] != srcDims[d])
                    {
                        sameShape = false;
                        break;
                    }
                }
            }

            if (!sameShape)
            {
                _dims = srcDims.ToArray();
                _buffer = new float[totalLength];
                NamedValue = NamedOnnxValue.CreateFromTensor(_inputName, new DenseTensor<float>(_buffer, _dims));
            }

            if (source is DenseTensor<float> dense)
            {
                dense.Buffer.Span[..totalLength].CopyTo(_buffer);
            }
            else
            {
                int idx = 0;
                foreach (float v in source)
                {
                    _buffer[idx++] = v;
                }
            }
        }
    }
}
