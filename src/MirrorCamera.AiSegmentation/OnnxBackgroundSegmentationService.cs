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
/// Real-time 30fps+ AI background segmentation & halo-free studio background compositor using
/// Robust Video Matting (rvm_mobilenetv3_fp32.onnx) on ONNX Runtime DirectML discrete GPU -> CPU,
/// with pre-warmed static recurrent tensor shapes and offline Adaptive Portrait Matte fallback.
/// </summary>
public sealed class OnnxBackgroundSegmentationService : IBackgroundSegmentationService
{
    // 320x192 (exact multiple of 64) with downsample_ratio = 0.5f runs RVM's MobileNetV3+ConvGRU
    // backbone at 160x96 (~9.6x fewer backbone FLOPs than 512x288@1.0) while RVM's neural Deep Guided
    // Filter refines both alpha (pha) and color-decontaminated foreground (fgr) at 320x192!
    public const int RvmInputWidth = 320;
    public const int RvmInputHeight = 192;
    public const float RvmDownsampleRatio = 0.5f;

    private const string StatusDirectMl = "ONNX DirectML GPU";
    private const string StatusOnnxCpu = "ONNX CPU";
    private const string StatusOfflineFallback = "Adaptive Matte (Offline Fallback)";

    private readonly object _frameLock = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly string? _customModelOverridePath;
    private readonly bool _forceOfflineFallback;

    private InferenceSession? _onnxSession;
    private bool _usingDirectMl;
    private string? _loadedModelPath;
    private bool _initAttempted;
    private bool _disposed;

    // Pre-allocated RVM 320x192 input/output buffers (zero steady-state allocations)
    private readonly float[] _srcNchwBuffer = new float[1 * 3 * RvmInputHeight * RvmInputWidth];
    private readonly float[] _fgrNchwBuffer = new float[1 * 3 * RvmInputHeight * RvmInputWidth];
    private bool _hasValidFgrOutput;

    private readonly DenseTensor<float> _srcTensor;
    private readonly NamedOnnxValue _srcNamedValue;
    private readonly NamedOnnxValue _downsampleNamedValue;
    private readonly NamedOnnxValue[] _runInputs = new NamedOnnxValue[6];

    private RecurrentSlot _r1 = new(AiModelConstants.RvmInputR1);
    private RecurrentSlot _r2 = new(AiModelConstants.RvmInputR2);
    private RecurrentSlot _r3 = new(AiModelConstants.RvmInputR3);
    private RecurrentSlot _r4 = new(AiModelConstants.RvmInputR4);

    private readonly Mat _rvmPhaSmallFloat = new(RvmInputHeight, RvmInputWidth, MatType.CV_32FC1);

    private readonly AdaptivePortraitFallbackSegmenter _fallbackSegmenter = new();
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

        _srcTensor = new DenseTensor<float>(_srcNchwBuffer, [1, 3, RvmInputHeight, RvmInputWidth]);
        _srcNamedValue = NamedOnnxValue.CreateFromTensor(AiModelConstants.RvmInputSrc, _srcTensor);

        var downsampleTensor = new DenseTensor<float>(new float[] { RvmDownsampleRatio }, [1]);
        _downsampleNamedValue = NamedOnnxValue.CreateFromTensor(AiModelConstants.RvmInputDownsampleRatio, downsampleTensor);

        ResetRecurrentSlotsCore(shrinkToScalar4D: true);

        if (!_forceOfflineFallback)
        {
            string? existing = ModelAssetLocator.ResolveExistingModelPath(_customModelOverridePath);
            _isAiModelDownloaded = existing is not null;
        }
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
            string? existing = ModelAssetLocator.ResolveExistingModelPath(_customModelOverridePath);
            if (existing is not null && ModelAssetLocator.VerifySha256(existing, AiModelConstants.RvmModelSha256))
            {
                progress?.Report(1.0);
                await Task.Run(() => TryLoadOnnxSession(existing), ct).ConfigureAwait(false);
                return _onnxSession is not null;
            }

            using HttpClient httpClient = new()
            {
                Timeout = TimeSpan.FromMinutes(5)
            };

            string downloadedPath = await ModelAssetLocator
                .DownloadRvmModelAsync(httpClient, progress, ct)
                .ConfigureAwait(false);

            await Task.Run(() => TryLoadOnnxSession(downloadedPath), ct).ConfigureAwait(false);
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
        if (_disposed || !frameInPlace.IsValid || settings.Mode == BackgroundEffectMode.Off)
        {
            return;
        }

        lock (_frameLock)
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

            Mat smallAlphaFloat = ComputePersonAlphaMaskLocked(frameInPlace);

            _compositor.Composite(
                frameInPlace,
                smallAlphaFloat,
                _hasValidFgrOutput ? _fgrNchwBuffer : null,
                RvmInputWidth,
                RvmInputHeight,
                settings);

            double totalStageMs = Stopwatch.GetElapsedTime(startStamp).TotalMilliseconds;
            Volatile.Write(ref _lastInferenceMs, totalStageMs);
        }
    }

    public void ResetTemporalState()
    {
        lock (_frameLock)
        {
            if (_disposed)
            {
                return;
            }

            // Keep pre-warmed recurrent shapes intact (clearing in-place to 0f) so DirectML never recompiles shaders!
            ResetRecurrentSlotsCore(shrinkToScalar4D: false);
            _fallbackSegmenter.Reset();
        }
    }

    private void InitializeSyncCore()
    {
        lock (_frameLock)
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

            TryLoadOnnxSession(modelPath);
        }
    }

    private void TryLoadOnnxSession(string modelPath)
    {
        InferenceSession? newSession = null;
        bool directMlLoaded = false;

        // 1. Try hardware DXGI DirectML GPUs ranked by dedicated VRAM (discrete RTX GPU first, skipping software WARP)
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

        // 2. Fallback to multi-threaded AVX2 CPU Execution Provider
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

        lock (_frameLock)
        {
            if (_disposed)
            {
                newSession?.Dispose();
                return;
            }

            InferenceSession? oldSession = _onnxSession;
            _onnxSession = newSession;
            oldSession?.Dispose();

            ResetRecurrentSlotsCore(shrinkToScalar4D: true);
            _hasValidFgrOutput = false;

            if (newSession is not null)
            {
                _loadedModelPath = modelPath;
                _usingDirectMl = directMlLoaded;
                _isAiModelDownloaded = true;
                _isModelReady = true;
                _executionProviderName = directMlLoaded ? "DirectML" : "CPU";
                _engineStatusText = directMlLoaded ? StatusDirectMl : StatusOnnxCpu;

                // Pre-warm 2 dummy passes: Pass 0 discovers & sizes exact recurrent buffers [1,16,48,80]..[1,64,6,10];
                // Pass 1 compiles DirectML DX12 PSOs for those steady-state shapes, then clears recurrent memory to 0f.
                PreWarmSessionLocked();
            }
            else
            {
                ActivateFallbackModeLocked(isDownloaded: ModelAssetLocator.IsPlausibleOnnxFile(modelPath));
            }
        }
    }

    private void PreWarmSessionLocked()
    {
        if (_onnxSession is null)
        {
            return;
        }

        try
        {
            Array.Clear(_srcNchwBuffer);
            ExecuteSessionGraphLocked();
            ExecuteSessionGraphLocked();
            ResetRecurrentSlotsCore(shrinkToScalar4D: false);
            _hasValidFgrOutput = false;
        }
        catch
        {
            // If DirectML failed during shader compilation warmup, try CPU session once
            if (_usingDirectMl && _loadedModelPath is not null && TryRebuildCpuSessionLocked(_loadedModelPath))
            {
                try
                {
                    Array.Clear(_srcNchwBuffer);
                    ExecuteSessionGraphLocked();
                    ResetRecurrentSlotsCore(shrinkToScalar4D: false);
                    _hasValidFgrOutput = false;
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
        _hasValidFgrOutput = false;
        _isAiModelDownloaded = isDownloaded;
        _isModelReady = true;
        _executionProviderName = "OpenCV-Fallback";
        _engineStatusText = StatusOfflineFallback;
    }

    private Mat ComputePersonAlphaMaskLocked(in VideoFrameBuffer frame)
    {
        if (_onnxSession is not null)
        {
            try
            {
                return RunRvmInferenceLocked(frame);
            }
            catch
            {
                if (_usingDirectMl && _loadedModelPath is not null && TryRebuildCpuSessionLocked(_loadedModelPath))
                {
                    try
                    {
                        return RunRvmInferenceLocked(frame);
                    }
                    catch
                    {
                        // Fall through to offline adaptive fallback
                    }
                }

                ActivateFallbackModeLocked(isDownloaded: _isAiModelDownloaded);
            }
        }

        using var fullBgraMat = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Data, frame.Stride);
        _hasValidFgrOutput = false;
        return _fallbackSegmenter.ComputeAlphaMask(fullBgraMat);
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
            _hasValidFgrOutput = false;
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

    private unsafe Mat RunRvmInferenceLocked(in VideoFrameBuffer frame)
    {
        // Fused single-pass bilinear downsample + BGRA [0..255] -> planar NCHW RGB [0.0f..1.0f]
        // (eliminates intermediate OpenCV Mat resize & color conversion allocations/copies!)
        PackDownsampledBgraToNchwRgb(frame);

        ExecuteSessionGraphLocked();
        return _rvmPhaSmallFloat;
    }

    private unsafe void PackDownsampledBgraToNchwRgb(in VideoFrameBuffer frame)
    {
        int srcW = frame.Width;
        int srcH = frame.Height;
        int srcStride = frame.Stride;
        byte* srcBase = (byte*)frame.Data;

        const int planeSize = RvmInputWidth * RvmInputHeight;
        const float inv255 = 1.0f / (255.0f * 256.0f); // includes 8-bit fixed-point bilinear weight normalization

        // Precompute X fixed-point coordinates (16.8) on stack
        Span<int> x0Arr = stackalloc int[RvmInputWidth];
        Span<int> x1Arr = stackalloc int[RvmInputWidth];
        Span<int> wxArr = stackalloc int[RvmInputWidth];

        float scaleX = (float)srcW / RvmInputWidth;
        for (int dx = 0; dx < RvmInputWidth; dx++)
        {
            float sx = (dx + 0.5f) * scaleX - 0.5f;
            int ix = (int)MathF.Floor(sx);
            int fx = (int)((sx - ix) * 16.0f + 0.5f); // 0..16
            x0Arr[dx] = Math.Clamp(ix, 0, srcW - 1) * 4;
            x1Arr[dx] = Math.Clamp(ix + 1, 0, srcW - 1) * 4;
            wxArr[dx] = Math.Clamp(fx, 0, 16);
        }

        float scaleY = (float)srcH / RvmInputHeight;

        fixed (float* dstPtr = _srcNchwBuffer)
        {
            float* rPlane = dstPtr;
            float* gPlane = dstPtr + planeSize;
            float* bPlane = dstPtr + planeSize * 2;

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

    private void ExecuteSessionGraphLocked()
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
                    CopyTensorToPhaMat(output.AsTensor<float>());
                    break;
                case AiModelConstants.RvmOutputFgr:
                    CopyTensorToFgrBuffer(output.AsTensor<float>());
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
    }

    private unsafe void CopyTensorToPhaMat(Tensor<float> phaTensor)
    {
        const int expectedCount = RvmInputWidth * RvmInputHeight;
        Span<float> dstSpan = new((void*)_rvmPhaSmallFloat.Data, expectedCount);

        if (phaTensor is DenseTensor<float> dense && dense.Buffer.Length >= expectedCount)
        {
            dense.Buffer.Span[..expectedCount].CopyTo(dstSpan);
            return;
        }

        int i = 0;
        foreach (float val in phaTensor)
        {
            if (i >= expectedCount)
            {
                break;
            }

            dstSpan[i++] = val;
        }
    }

    private void CopyTensorToFgrBuffer(Tensor<float> fgrTensor)
    {
        int expectedCount = _fgrNchwBuffer.Length;
        if (fgrTensor is DenseTensor<float> dense && dense.Buffer.Length >= expectedCount)
        {
            dense.Buffer.Span[..expectedCount].CopyTo(_fgrNchwBuffer);
            _hasValidFgrOutput = true;
            return;
        }

        _hasValidFgrOutput = false;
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

        lock (_frameLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _onnxSession?.Dispose();
            _onnxSession = null;
            _rvmPhaSmallFloat.Dispose();
            _fallbackSegmenter.Dispose();
            _compositor.Dispose();
        }

        _lifecycleGate.Dispose();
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
