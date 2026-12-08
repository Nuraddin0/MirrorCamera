using OpenCvSharp;

namespace MirrorCamera.AiSegmentation;

/// <summary>
/// Zero-file offline portrait segmentation fallback combining BackgroundSubtractorMOG2,
/// YCrCb skin-seeded head/torso centroid tracking, elliptical portrait silhouette prior,
/// and temporal EMA smoothing at 320x180 (<1.2ms per frame).
/// </summary>
internal sealed class AdaptivePortraitFallbackSegmenter : IDisposable
{
    public const int FallbackWidth = 320;
    public const int FallbackHeight = 180;

    private BackgroundSubtractorMOG2 _mog2;
    private readonly Mat _smallBgra = new(FallbackHeight, FallbackWidth, MatType.CV_8UC4);
    private readonly Mat _smallBgr = new(FallbackHeight, FallbackWidth, MatType.CV_8UC3);
    private readonly Mat _smallYCrCb = new(FallbackHeight, FallbackWidth, MatType.CV_8UC3);
    private readonly Mat _mogMask = new(FallbackHeight, FallbackWidth, MatType.CV_8UC1);
    private readonly Mat _currFloat = new(FallbackHeight, FallbackWidth, MatType.CV_32FC1);
    private readonly Mat _smoothedFloat = new(FallbackHeight, FallbackWidth, MatType.CV_32FC1);
    private readonly Mat _emaFloat = new(FallbackHeight, FallbackWidth, MatType.CV_32FC1);

    private float _anchorNormX = 0.50f;
    private float _anchorNormY = 0.36f;
    private long _frameCount;
    private bool _hasTemporalHistory;
    private bool _disposed;

    public AdaptivePortraitFallbackSegmenter()
    {
        _mog2 = BackgroundSubtractorMOG2.Create(history: 300, varThreshold: 20.0, detectShadows: false);
    }

    public unsafe Mat ComputeAlphaMask(Mat fullBgraFrame)
    {
        Cv2.Resize(fullBgraFrame, _smallBgra, new Size(FallbackWidth, FallbackHeight), 0, 0, InterpolationFlags.Area);
        Cv2.CvtColor(_smallBgra, _smallBgr, ColorConversionCodes.BGRA2BGR);
        Cv2.CvtColor(_smallBgr, _smallYCrCb, ColorConversionCodes.BGR2YCrCb);

        double learningRate = _frameCount < 12 ? 0.06 : 0.002;
        _mog2.Apply(_smallBgr, _mogMask, learningRate);
        _frameCount++;

        // 1. Estimate head/face centroid in upper-middle frame using YCrCb skin likelihood
        long sumX = 0;
        long sumY = 0;
        int skinCount = 0;

        int minX = (int)(FallbackWidth * 0.12f);
        int maxX = (int)(FallbackWidth * 0.88f);
        int minY = (int)(FallbackHeight * 0.05f);
        int maxY = (int)(FallbackHeight * 0.78f);

        long ycrcbStep = _smallYCrCb.Step();
        byte* ycrcbBase = (byte*)_smallYCrCb.Data;

        for (int y = minY; y < maxY; y++)
        {
            byte* row = ycrcbBase + y * ycrcbStep;
            for (int x = minX; x < maxX; x++)
            {
                int idx = x * 3;
                byte lum = row[idx];
                byte cr = row[idx + 1];
                byte cb = row[idx + 2];

                if (lum > 35 && cr >= 133 && cr <= 178 && cb >= 77 && cb <= 128)
                {
                    sumX += x;
                    sumY += y;
                    skinCount++;
                }
            }
        }

        if (skinCount >= 90)
        {
            float targetX = Math.Clamp((float)sumX / (skinCount * FallbackWidth), 0.22f, 0.78f);
            float targetY = Math.Clamp((float)sumY / (skinCount * FallbackHeight), 0.18f, 0.56f);
            _anchorNormX = _anchorNormX * 0.86f + targetX * 0.14f;
            _anchorNormY = _anchorNormY * 0.86f + targetY * 0.14f;
        }
        else
        {
            // Gently drift back toward natural center-portrait framing when no strong skin region is visible
            _anchorNormX = _anchorNormX * 0.95f + 0.50f * 0.05f;
            _anchorNormY = _anchorNormY * 0.95f + 0.36f * 0.05f;
        }

        // 2. Fuse portrait head-and-shoulders prior + MOG2 motion + skin confidence
        float headCx = _anchorNormX * FallbackWidth;
        float headCy = _anchorNormY * FallbackHeight;
        float invHeadRx2 = 1.0f / MathF.Pow(FallbackWidth * 0.145f, 2.0f);
        float invHeadRy2 = 1.0f / MathF.Pow(FallbackHeight * 0.235f, 2.0f);

        float torsoCx = headCx;
        float torsoCy = Math.Min(FallbackHeight * 0.96f, headCy + FallbackHeight * 0.40f);
        float invTorsoRx2 = 1.0f / MathF.Pow(FallbackWidth * 0.31f, 2.0f);
        float invTorsoRy2 = 1.0f / MathF.Pow(FallbackHeight * 0.44f, 2.0f);

        long mogStep = _mogMask.Step();
        byte* mogBase = (byte*)_mogMask.Data;
        long currStep = _currFloat.Step();
        byte* currBase = (byte*)_currFloat.Data;

        for (int y = 0; y < FallbackHeight; y++)
        {
            byte* ycrcbRow = ycrcbBase + y * ycrcbStep;
            byte* mogRow = mogBase + y * mogStep;
            float* outRow = (float*)(currBase + y * currStep);

            float dyHead2 = (y - headCy) * (y - headCy) * invHeadRy2;
            float dyTorso2 = (y - torsoCy) * (y - torsoCy) * invTorsoRy2;

            for (int x = 0; x < FallbackWidth; x++)
            {
                float dHead = (x - headCx) * (x - headCx) * invHeadRx2 + dyHead2;
                float dTorso = (x - torsoCx) * (x - torsoCx) * invTorsoRx2 + dyTorso2;
                float dMin = MathF.Min(dHead, dTorso);

                // Smooth radial falloff: 1.0 inside silhouette core (dMin <= 0.72), tapering to 0.0 by dMin = 1.45
                float prior = Math.Clamp((1.45f - dMin) / (1.45f - 0.72f), 0.0f, 1.0f);

                // Motion boost within plausible portrait region (dMin < 2.4)
                float motionBoost = (mogRow[x] > 127 && dMin < 2.4f) ? 0.40f : 0.0f;

                int cIdx = x * 3;
                byte lum = ycrcbRow[cIdx];
                byte cr = ycrcbRow[cIdx + 1];
                byte cb = ycrcbRow[cIdx + 2];
                float skinBoost = (lum > 35 && cr >= 133 && cr <= 178 && cb >= 77 && cb <= 128 && dMin < 2.1f)
                    ? 0.35f
                    : 0.0f;

                outRow[x] = Math.Clamp(prior * 0.85f + motionBoost + skinBoost, 0.0f, 1.0f);
            }
        }

        Cv2.GaussianBlur(_currFloat, _smoothedFloat, new Size(15, 15), 4.0);

        if (!_hasTemporalHistory)
        {
            _smoothedFloat.CopyTo(_emaFloat);
            _hasTemporalHistory = true;
        }
        else
        {
            Cv2.AddWeighted(_smoothedFloat, 0.72, _emaFloat, 0.28, 0.0, _emaFloat);
        }

        return _emaFloat;
    }

    public void Reset()
    {
        _hasTemporalHistory = false;
        _frameCount = 0;
        _anchorNormX = 0.50f;
        _anchorNormY = 0.36f;

        _mog2.Dispose();
        _mog2 = BackgroundSubtractorMOG2.Create(history: 300, varThreshold: 20.0, detectShadows: false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _mog2.Dispose();
        _smallBgra.Dispose();
        _smallBgr.Dispose();
        _smallYCrCb.Dispose();
        _mogMask.Dispose();
        _currFloat.Dispose();
        _smoothedFloat.Dispose();
        _emaFloat.Dispose();
    }
}
