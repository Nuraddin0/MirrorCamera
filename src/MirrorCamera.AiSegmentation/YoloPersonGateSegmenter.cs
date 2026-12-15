using System.Runtime.CompilerServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace MirrorCamera.AiSegmentation;

/// <summary>
/// Semantic COCO 'person' (class 0) instance-segmentation gate powered by YOLO11n-seg
/// on ONNX Runtime DirectML GPU -> CPU. Eliminates false-positive foreground bleeding on
/// black curtains, dark chairs, coats, and background clutter while preserving fine hair
/// via soft dilation before multiplying with RVM's high-detail alpha matte.
/// </summary>
internal sealed class YoloPersonGateSegmenter : IDisposable
{
    public const int InputWidth = 640;
    public const int InputHeight = 480;
    private const int InputPlane = InputWidth * InputHeight;

    private const int ProtoWidth = 160;
    private const int ProtoHeight = 120;
    private const int ProtoPlane = ProtoWidth * ProtoHeight;
    private const int NumAnchors = 6300;
    private const int NumMaskCoeffs = 32;
    private const int PersonClassRow = 4; // rows 0..3 = cx,cy,w,h; row 4 = COCO class 0 (person)
    private const int MaskCoeffStartRow = 84; // 4 + 80 classes

    private const float PersonConfThreshold = 0.28f;
    private const float NmsIoUThreshold = 0.42f;
    private const float NmsIoAThreshold = 0.52f;
    private const int MaxTrackedPersons = 4;

    private InferenceSession? _session;
    private bool _usingDirectMl;
    private string? _loadedModelPath;
    private bool _disposed;

    // Pre-allocated zero-GC buffers
    private readonly float[] _inputBuffer = new float[3 * InputPlane];
    private readonly DenseTensor<float> _inputTensor;
    private readonly NamedOnnxValue[] _runInputs;

    private readonly Mat _rawMask120x160 = new(ProtoHeight, ProtoWidth, MatType.CV_32FC1);
    private readonly Mat _rawMaskAtRvmRes = new();
    private readonly Mat _dilatedAtRvmRes = new();
    private readonly Mat _gateAtRvmRes = new();
    private readonly Mat _emaGateAtRvmRes = new();
    private readonly Mat _dilateKernel;

    private readonly PersonCandidate[] _candidates = new PersonCandidate[64];
    private readonly float[] _coeffsScratch = new float[NumMaskCoeffs];
    private bool _hasTemporalEma;

    public YoloPersonGateSegmenter()
    {
        _inputTensor = new DenseTensor<float>(_inputBuffer, [1, 3, InputHeight, InputWidth]);
        _runInputs = [NamedOnnxValue.CreateFromTensor("images", _inputTensor)];
        // Minimal 3x3 ellipse at 320x192 (~6px at 1080p) preserves fine hair without opening a wide window over adjacent curtains
        _dilateKernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
    }

    public bool IsLoaded => _session is not null;

    public bool TryLoad(string modelPath, IReadOnlyList<DxgiAdapterSelector.HardwareAdapterCandidate> hardwareGpus)
    {
        if (_disposed || !ModelAssetLocator.IsPlausibleOnnxFile(modelPath))
        {
            return false;
        }

        InferenceSession? newSession = null;
        bool directMl = false;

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
                dmlOptions.AppendExecutionProvider_DML(gpu.DeviceId);

                newSession = new InferenceSession(modelPath, dmlOptions);
                directMl = true;
                break;
            }
            catch
            {
                newSession?.Dispose();
                newSession = null;
                directMl = false;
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
                    IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
                    InterOpNumThreads = 1,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
                };

                newSession = new InferenceSession(modelPath, cpuOptions);
            }
            catch
            {
                newSession?.Dispose();
                newSession = null;
            }
        }

        if (newSession is null)
        {
            return false;
        }

        _session?.Dispose();
        _session = newSession;
        _usingDirectMl = directMl;
        _loadedModelPath = modelPath;
        _hasTemporalEma = false;

        // Pre-warm 1 pass so DirectML DX12 shaders compile during InitializeAsync()
        try
        {
            Array.Clear(_inputBuffer);
            using var _ = _session.Run(_runInputs);
        }
        catch
        {
            if (_usingDirectMl && TryRebuildCpuSession(modelPath))
            {
                try
                {
                    Array.Clear(_inputBuffer);
                    using var _ = _session!.Run(_runInputs);
                }
                catch
                {
                    _session?.Dispose();
                    _session = null;
                    return false;
                }
            }
            else
            {
                _session?.Dispose();
                _session = null;
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Computes the semantic human-only gate from a crisp 640x480 BGRA frame on the async worker
    /// thread and multiplies it into <paramref name="rvmPhaInPlace"/>.
    /// </summary>
    public unsafe bool ApplySemanticGateFromBgra640x480(Mat bgra640x480, int rvmWidth, int rvmHeight, Mat rvmPhaInPlace)
    {
        if (_disposed || _session is null || bgra640x480.Empty())
        {
            return false;
        }

        try
        {
            PackBgra640x480ToYoloInput(bgra640x480);
            RunYoloMaskExtraction(bgra640x480, rvmWidth, rvmHeight);
            MultiplyGateIntoAlpha(rvmPhaInPlace, _emaGateAtRvmRes, _rawMaskAtRvmRes, bgra640x480);
            return true;
        }
        catch
        {
            if (_usingDirectMl && _loadedModelPath is not null && TryRebuildCpuSession(_loadedModelPath))
            {
                try
                {
                    RunYoloMaskExtraction(bgra640x480, rvmWidth, rvmHeight);
                    MultiplyGateIntoAlpha(rvmPhaInPlace, _emaGateAtRvmRes, _rawMaskAtRvmRes, bgra640x480);
                    return true;
                }
                catch
                {
                    // Disable gate cleanly on unexpected failure
                }
            }

            _session?.Dispose();
            _session = null;
            return false;
        }
    }

    public void Reset()
    {
        _hasTemporalEma = false;
    }

    private bool TryRebuildCpuSession(string modelPath)
    {
        try
        {
            using var cpuOptions = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
                InterOpNumThreads = 1,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
            };

            var cpuSession = new InferenceSession(modelPath, cpuOptions);
            _session?.Dispose();
            _session = cpuSession;
            _usingDirectMl = false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private unsafe void PackBgra640x480ToYoloInput(Mat bgra640x480)
    {
        const float inv255 = 1.0f / 255.0f;
        long step = bgra640x480.Step();
        byte* srcBase = (byte*)bgra640x480.Data;

        fixed (float* dstPtr = _inputBuffer)
        {
            float* rPlane = dstPtr;
            float* gPlane = dstPtr + InputPlane;
            float* bPlane = dstPtr + InputPlane * 2;

            for (int y = 0; y < InputHeight; y++)
            {
                byte* row = srcBase + y * step;
                int rowOffset = y * InputWidth;

                for (int x = 0; x < InputWidth; x++)
                {
                    int px = x * 4;
                    int dstIdx = rowOffset + x;
                    bPlane[dstIdx] = row[px] * inv255;
                    gPlane[dstIdx] = row[px + 1] * inv255;
                    rPlane[dstIdx] = row[px + 2] * inv255;
                }
            }
        }
    }

    private unsafe void RunYoloMaskExtraction(Mat bgra640x480, int targetW, int targetH)
    {
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = _session!.Run(_runInputs);

        ReadOnlySpan<float> detSpan = default;
        ReadOnlySpan<float> protoSpan = default;

        foreach (DisposableNamedOnnxValue item in results)
        {
            if (item.Name == "output0" && item.AsTensor<float>() is DenseTensor<float> detDense)
            {
                detSpan = detDense.Buffer.Span;
            }
            else if (item.Name == "output1" && item.AsTensor<float>() is DenseTensor<float> protoDense)
            {
                protoSpan = protoDense.Buffer.Span;
            }
        }

        // Clear raw mask buffer to 0.0f
        _rawMask120x160.SetTo(Scalar.All(0.0));

        if (detSpan.Length >= (MaskCoeffStartRow + NumMaskCoeffs) * NumAnchors &&
            protoSpan.Length >= NumMaskCoeffs * ProtoPlane)
        {
            // 1. Collect top person candidates (class 0 = row 4)
            int candCount = 0;
            for (int a = 0; a < NumAnchors; a++)
            {
                float conf = detSpan[PersonClassRow * NumAnchors + a];
                if (conf < PersonConfThreshold)
                {
                    continue;
                }

                float cx = detSpan[0 * NumAnchors + a];
                float cy = detSpan[1 * NumAnchors + a];
                float bw = detSpan[2 * NumAnchors + a];
                float bh = detSpan[3 * NumAnchors + a];

                var cand = new PersonCandidate(a, conf, cx - bw * 0.5f, cy - bh * 0.5f, cx + bw * 0.5f, cy + bh * 0.5f);

                if (candCount < _candidates.Length)
                {
                    _candidates[candCount++] = cand;
                }
                else
                {
                    // Replace lowest-confidence candidate if higher
                    int minIdx = 0;
                    float minConf = _candidates[0].Conf;
                    for (int i = 1; i < candCount; i++)
                    {
                        if (_candidates[i].Conf < minConf)
                        {
                            minConf = _candidates[i].Conf;
                            minIdx = i;
                        }
                    }

                    if (conf > minConf)
                    {
                        _candidates[minIdx] = cand;
                    }
                }
            }

            // 2. Sort descending by confidence, apply greedy IoU NMS, and reject non-human dark-curtain/chair
            //    false positives (e.g. a draped black curtain hanging from top of frame with 0% skin/face pixels).
            if (candCount > 1)
            {
                Array.Sort(_candidates, 0, candCount, PersonCandidateComparer.Instance);
            }

            Span<int> keptIndices = stackalloc int[MaxTrackedPersons];
            int keptCount = 0;

            for (int i = 0; i < candCount && keptCount < MaxTrackedPersons; i++)
            {
                bool suppressed = false;
                for (int k = 0; k < keptCount; k++)
                {
                    if (IsOverlappingDuplicate(_candidates[i], _candidates[keptIndices[k]]))
                    {
                        suppressed = true;
                        break;
                    }
                }

                if (suppressed)
                {
                    continue;
                }

                PersonCandidate cand = _candidates[i];
                if (keptCount == 0)
                {
                    // Primary candidate: only reject if it's a low-confidence top-hanging featureless dark drape
                    // (e.g. empty room with a black curtain when the user steps away)
                    if (cand.Conf < 0.68f && cand.Y1 <= 12f && !HasHumanHeadSkinSignature(bgra640x480, cand, primaryExclusion: null))
                    {
                        continue;
                    }
                }
                else
                {
                    // Secondary candidate: must be a strong real-person detection (>=0.62) outside primary overlap
                    // so draped curtains, dark coats, and office chairs (~0.30..0.60) are rejected cleanly
                    if (cand.Conf < 0.62f || !HasHumanHeadSkinSignature(bgra640x480, cand, primaryExclusion: _candidates[keptIndices[0]]))
                    {
                        continue;
                    }
                }

                keptIndices[keptCount++] = i;
            }

            // 3. Reconstruct combined sigmoid mask from YOLO11n-seg prototypes within each person box
            float* rawMaskPtr = (float*)_rawMask120x160.Data;
            const float scaleToProtoX = (float)ProtoWidth / InputWidth;
            const float scaleToProtoY = (float)ProtoHeight / InputHeight;

            for (int k = 0; k < keptCount; k++)
            {
                PersonCandidate person = _candidates[keptIndices[k]];
                int a = person.AnchorIndex;

                for (int c = 0; c < NumMaskCoeffs; c++)
                {
                    _coeffsScratch[c] = detSpan[(MaskCoeffStartRow + c) * NumAnchors + a];
                }

                int ix1 = Math.Clamp((int)MathF.Floor(person.X1 * scaleToProtoX), 0, ProtoWidth - 1);
                int iy1 = Math.Clamp((int)MathF.Floor(person.Y1 * scaleToProtoY), 0, ProtoHeight - 1);
                int ix2 = Math.Clamp((int)MathF.Ceiling(person.X2 * scaleToProtoX), 0, ProtoWidth - 1);
                int iy2 = Math.Clamp((int)MathF.Ceiling(person.Y2 * scaleToProtoY), 0, ProtoHeight - 1);

                for (int y = iy1; y <= iy2; y++)
                {
                    int rowBase = y * ProtoWidth;
                    for (int x = ix1; x <= ix2; x++)
                    {
                        int idx = rowBase + x;
                        float dot = 0f;
                        for (int c = 0; c < NumMaskCoeffs; c++)
                        {
                            dot += _coeffsScratch[c] * protoSpan[c * ProtoPlane + idx];
                        }

                        float prob = 1.0f / (1.0f + MathF.Exp(-dot));

                        // Clean probability ramp: drop uncertain spill (<0.35 -> 0.0), saturate confident person (>=0.68 -> 1.0)
                        float clean = Math.Clamp((prob - 0.35f) * (1.0f / 0.33f), 0.0f, 1.0f);
                        if (clean > rawMaskPtr[idx])
                        {
                            rawMaskPtr[idx] = clean;
                        }
                    }
                }
            }
        }

        // 4. Upscale to 320x192 FIRST, then apply a tight 3x3 hair-only dilation (~6px at 1080p) + 3x3 feather
        //    so adjacent black curtains/chairs stay strictly outside the gate while fine hair is preserved!
        Cv2.Resize(_rawMask120x160, _rawMaskAtRvmRes, new Size(targetW, targetH), 0, 0, InterpolationFlags.Linear);
        Cv2.Dilate(_rawMaskAtRvmRes, _dilatedAtRvmRes, _dilateKernel);
        Cv2.GaussianBlur(_dilatedAtRvmRes, _gateAtRvmRes, new Size(3, 3), 0.85, 0.85);

        // 5. Per-pixel Motion-Adaptive EMA: instant 1.0 snap on real body/arm movement (|diff| >= 0.22),
        //    fast 0.90 tracking on moderate motion (> 0.08), smooth 0.62 anti-jitter only on quiet pixels!
        if (!_hasTemporalEma || _emaGateAtRvmRes.Rows != targetH || _emaGateAtRvmRes.Cols != targetW)
        {
            _gateAtRvmRes.CopyTo(_emaGateAtRvmRes);
            _hasTemporalEma = true;
        }
        else
        {
            ApplyMotionAdaptiveEma(_gateAtRvmRes, _emaGateAtRvmRes);
        }
    }

    private static unsafe void ApplyMotionAdaptiveEma(Mat currGate, Mat emaGate)
    {
        int total = currGate.Rows * currGate.Cols;
        float* currPtr = (float*)currGate.Data;
        float* emaPtr = (float*)emaGate.Data;

        for (int i = 0; i < total; i++)
        {
            float c = currPtr[i];
            float p = emaPtr[i];
            float diff = MathF.Abs(c - p);

            if (diff >= 0.22f)
            {
                // Instant snap on fast body/head/arm motion (0-frame lag!)
                emaPtr[i] = c;
            }
            else if (diff > 0.08f)
            {
                emaPtr[i] = c * 0.90f + p * 0.10f;
            }
            else
            {
                emaPtr[i] = c * 0.62f + p * 0.38f;
            }
        }
    }

    /// <summary>
    /// Fast subsampled YCrCb human-skin verification in the upper half of a candidate person box
    /// (excluding pixels already covered by the primary speaker). Distinguishes real 2nd people
    /// from black curtains, dark coats, and office chairs in &lt;0.05ms.
    /// </summary>
    private static unsafe bool HasHumanHeadSkinSignature(Mat bgra640x480, in PersonCandidate cand, PersonCandidate? primaryExclusion)
    {
        int x1 = Math.Clamp((int)cand.X1, 0, InputWidth - 1);
        int y1 = Math.Clamp((int)cand.Y1, 0, InputHeight - 1);
        int x2 = Math.Clamp((int)cand.X2, x1 + 1, InputWidth);
        int y2 = Math.Clamp((int)(cand.Y1 + (cand.Y2 - cand.Y1) * 0.55f), y1 + 1, InputHeight);

        int ex1 = primaryExclusion.HasValue ? (int)primaryExclusion.Value.X1 : int.MaxValue;
        int ey1 = primaryExclusion.HasValue ? (int)primaryExclusion.Value.Y1 : int.MaxValue;
        int ex2 = primaryExclusion.HasValue ? (int)primaryExclusion.Value.X2 : int.MinValue;
        int ey2 = primaryExclusion.HasValue ? (int)primaryExclusion.Value.Y2 : int.MinValue;

        long step = bgra640x480.Step();
        byte* basePtr = (byte*)bgra640x480.Data;

        int sampled = 0;
        int skinHits = 0;

        for (int y = y1; y < y2; y += 4)
        {
            byte* row = basePtr + y * step;
            bool inExY = y >= ey1 && y <= ey2;

            for (int x = x1; x < x2; x += 4)
            {
                if (inExY && x >= ex1 && x <= ex2)
                {
                    continue;
                }

                sampled++;
                int px = x * 4;
                int b = row[px];
                int g = row[px + 1];
                int r = row[px + 2];

                // BT.601 YCrCb skin-tone range (robust across diverse skin tones & indoor lighting)
                int luma = (29 * b + 150 * g + 77 * r) >> 8;
                if (luma <= 42)
                {
                    continue;
                }

                int cr = ((128 * r - 107 * g - 21 * b) >> 8) + 128;
                int cb = ((-43 * r - 85 * g + 128 * b) >> 8) + 128;

                if (cr >= 131 && cr <= 180 && cb >= 75 && cb <= 130)
                {
                    skinHits++;
                }
            }
        }

        return sampled > 0 && (skinHits * 100.0 / sampled) >= 1.2;
    }

    /// <summary>
    /// Fuses RVM's fine alpha matte with YOLO's semantic person gate, applying a Dark-Background
    /// Confidence Guard on outer fringe pixels (undilated YOLO &lt; 0.55 &amp; dark luma &lt; 52) so black
    /// curtains/shadows directly touching the user's head or arms cannot bleed unblurred edges.
    /// </summary>
    private static unsafe void MultiplyGateIntoAlpha(Mat rvmPha, Mat emaGate, Mat rawYoloAtRvmRes, Mat bgra640x480)
    {
        int h = rvmPha.Rows;
        int w = rvmPha.Cols;
        float* alphaPtr = (float*)rvmPha.Data;
        float* gatePtr = (float*)emaGate.Data;
        float* rawPtr = (float*)rawYoloAtRvmRes.Data;

        int srcW = bgra640x480.Cols;
        int srcH = bgra640x480.Rows;
        long srcStep = bgra640x480.Step();
        byte* srcBase = (byte*)bgra640x480.Data;

        float scaleX = (float)srcW / w;
        float scaleY = (float)srcH / h;

        for (int y = 0; y < h; y++)
        {
            int sy = Math.Clamp((int)((y + 0.5f) * scaleY), 0, srcH - 1);
            byte* bgraRow = srcBase + sy * srcStep;
            int rowBase = y * w;

            for (int x = 0; x < w; x++)
            {
                int i = rowBase + x;
                float g = gatePtr[i];
                if (g <= 0.001f)
                {
                    alphaPtr[i] = 0.0f;
                    continue;
                }

                float rawP = rawPtr[i];
                if (rawP < 0.55f)
                {
                    int sx = Math.Clamp((int)((x + 0.5f) * scaleX), 0, srcW - 1) * 4;
                    int luma = (29 * bgraRow[sx] + 150 * bgraRow[sx + 1] + 77 * bgraRow[sx + 2]) >> 8;
                    if (luma < 52)
                    {
                        // Outer fringe pixel that is dark (black curtain / dark shadow) and weak in YOLO:
                        // suppress aggressively so dark background objects never bleed unblurred edges!
                        float darkWeight = Math.Clamp(rawP * (1.0f / 0.55f), 0.0f, 1.0f);
                        g *= darkWeight * darkWeight;
                    }
                }

                alphaPtr[i] *= g;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsOverlappingDuplicate(in PersonCandidate a, in PersonCandidate b)
    {
        float interX1 = MathF.Max(a.X1, b.X1);
        float interY1 = MathF.Max(a.Y1, b.Y1);
        float interX2 = MathF.Min(a.X2, b.X2);
        float interY2 = MathF.Min(a.Y2, b.Y2);

        float interW = MathF.Max(0f, interX2 - interX1);
        float interH = MathF.Max(0f, interY2 - interY1);
        float interArea = interW * interH;
        if (interArea <= 0f)
        {
            return false;
        }

        float areaA = MathF.Max(0f, a.X2 - a.X1) * MathF.Max(0f, a.Y2 - a.Y1);
        float areaB = MathF.Max(0f, b.X2 - b.X1) * MathF.Max(0f, b.Y2 - b.Y1);
        float union = areaA + areaB - interArea;
        float minArea = MathF.Min(areaA, areaB);

        float iou = union > 1e-5f ? interArea / union : 0f;
        float ioa = minArea > 1e-5f ? interArea / minArea : 0f;
        return iou > NmsIoUThreshold || ioa > NmsIoAThreshold;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session?.Dispose();
        _session = null;
        _rawMask120x160.Dispose();
        _rawMaskAtRvmRes.Dispose();
        _dilatedAtRvmRes.Dispose();
        _gateAtRvmRes.Dispose();
        _emaGateAtRvmRes.Dispose();
        _dilateKernel.Dispose();
    }

    private readonly record struct PersonCandidate(int AnchorIndex, float Conf, float X1, float Y1, float X2, float Y2);

    private sealed class PersonCandidateComparer : IComparer<PersonCandidate>
    {
        public static readonly PersonCandidateComparer Instance = new();
        public int Compare(PersonCandidate x, PersonCandidate y) => y.Conf.CompareTo(x.Conf);
    }
}
