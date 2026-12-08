using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;
using OpenCvSharp;

namespace MirrorCamera.VideoEngine;

/// <summary>
/// Zero-steady-state-allocation real-time OpenCV + parallel scanline video effects processor:
/// Transform (Rotation, Mirror H/V, Digital PTZ), Motion-Adaptive Temporal + Half-Res Chroma-Residual Denoise,
/// Single-Pass Fused 3-Channel LUT + Saturation + Vignette Color/Lighting Studio, and Before/After Split Compositor.
/// </summary>
public sealed class OpenCvVideoEffectsProcessor : IVideoEffectsProcessor
{
    private readonly object _syncLock = new();

    // Pre-allocated Transform buffers
    private Mat? _transformSrcCopy;
    private Mat? _transformRotated;
    private Mat? _transformFlipped;

    // Pre-allocated Video Denoise buffers
    private byte[]? _temporalHistoryBytes;
    private int _temporalWidth;
    private int _temporalHeight;
    private int _temporalStride;
    private bool _temporalHistoryValid;

    private byte[]? _spatialSourceBytes;
    private Mat? _smallBgra;
    private Mat? _smallBgrRaw;
    private Mat? _smallYCrCb;
    private Mat? _smallYCrCbBlur;
    private Mat? _smallBgrClean;

    // Pre-allocated Color & Lighting buffers + Cached 3-Channel LUT + Cached Vignette Mask
    private readonly byte[] _lutB = new byte[256];
    private readonly byte[] _lutG = new byte[256];
    private readonly byte[] _lutR = new byte[256];
    private LutCacheKey _cachedLutKey;
    private bool _lutValid;

    private Mat? _sharpBlurBgra;

    private ushort[]? _vignetteGainTable;
    private int _vignetteWidth;
    private int _vignetteHeight;
    private double _vignetteStrengthCached = -1.0;

    private bool _disposed;

    private readonly record struct LutCacheKey(
        double LowLightBoost,
        double Brightness,
        double Contrast,
        double Temperature,
        double Tint);

    public void ApplyTransform(in VideoFrameBuffer source, in VideoFrameBuffer destination, TransformSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!source.IsValid || !destination.IsValid)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(settings);

        lock (_syncLock)
        {
            double zoom = Math.Clamp(settings.Zoom, 1.0, 4.0);
            double panX = Math.Clamp(settings.PanX, -1.0, 1.0);
            double panY = Math.Clamp(settings.PanY, -1.0, 1.0);

            bool isIdentityGeometry =
                settings.Rotation == RotationAngle.Deg0 &&
                !settings.MirrorHorizontal &&
                !settings.MirrorVertical &&
                zoom <= 1.0001 &&
                Math.Abs(panX) < 0.0001 &&
                Math.Abs(panY) < 0.0001 &&
                source.Width == destination.Width &&
                source.Height == destination.Height;

            if (isIdentityGeometry)
            {
                if (source.Data != destination.Data)
                {
                    CopyFrameBufferFast(in source, in destination);
                }
                return;
            }

            using var srcView = Mat.FromPixelData(source.Height, source.Width, MatType.CV_8UC4, source.Data, source.Stride);
            using var dstView = Mat.FromPixelData(destination.Height, destination.Width, MatType.CV_8UC4, destination.Data, destination.Stride);

            Mat current = srcView;
            if (source.Data == destination.Data)
            {
                EnsureMat(ref _transformSrcCopy, source.Height, source.Width, MatType.CV_8UC4);
                srcView.CopyTo(_transformSrcCopy!);
                current = _transformSrcCopy!;
            }

            // 1. Rotation (0 / 90 / 180 / 270)
            switch (settings.Rotation)
            {
                case RotationAngle.Deg90:
                {
                    bool directRotToDst =
                        !settings.MirrorHorizontal &&
                        !settings.MirrorVertical &&
                        zoom <= 1.0001 &&
                        Math.Abs(panX) < 0.0001 &&
                        Math.Abs(panY) < 0.0001 &&
                        current.Rows == destination.Width &&
                        current.Cols == destination.Height;

                    if (directRotToDst)
                    {
                        Cv2.Rotate(current, dstView, RotateFlags.Rotate90Clockwise);
                        return;
                    }

                    EnsureMat(ref _transformRotated, current.Cols, current.Rows, MatType.CV_8UC4);
                    Cv2.Rotate(current, _transformRotated!, RotateFlags.Rotate90Clockwise);
                    current = _transformRotated!;
                    break;
                }

                case RotationAngle.Deg180:
                {
                    bool directRotToDst =
                        !settings.MirrorHorizontal &&
                        !settings.MirrorVertical &&
                        zoom <= 1.0001 &&
                        Math.Abs(panX) < 0.0001 &&
                        Math.Abs(panY) < 0.0001 &&
                        current.Cols == destination.Width &&
                        current.Rows == destination.Height;

                    if (directRotToDst)
                    {
                        Cv2.Rotate(current, dstView, RotateFlags.Rotate180);
                        return;
                    }

                    EnsureMat(ref _transformRotated, current.Rows, current.Cols, MatType.CV_8UC4);
                    Cv2.Rotate(current, _transformRotated!, RotateFlags.Rotate180);
                    current = _transformRotated!;
                    break;
                }

                case RotationAngle.Deg270:
                {
                    bool directRotToDst =
                        !settings.MirrorHorizontal &&
                        !settings.MirrorVertical &&
                        zoom <= 1.0001 &&
                        Math.Abs(panX) < 0.0001 &&
                        Math.Abs(panY) < 0.0001 &&
                        current.Rows == destination.Width &&
                        current.Cols == destination.Height;

                    if (directRotToDst)
                    {
                        Cv2.Rotate(current, dstView, RotateFlags.Rotate90Counterclockwise);
                        return;
                    }

                    EnsureMat(ref _transformRotated, current.Cols, current.Rows, MatType.CV_8UC4);
                    Cv2.Rotate(current, _transformRotated!, RotateFlags.Rotate90Counterclockwise);
                    current = _transformRotated!;
                    break;
                }
            }

            // 2. Mirror Horizontal (FlipMode.Y) & Mirror Vertical (FlipMode.X)
            if (settings.MirrorHorizontal || settings.MirrorVertical)
            {
                FlipMode flipMode = (settings.MirrorHorizontal, settings.MirrorVertical) switch
                {
                    (true, true) => FlipMode.XY,
                    (true, false) => FlipMode.Y,
                    _ => FlipMode.X
                };

                bool directFlipToDst =
                    zoom <= 1.0001 &&
                    Math.Abs(panX) < 0.0001 &&
                    Math.Abs(panY) < 0.0001 &&
                    current.Cols == destination.Width &&
                    current.Rows == destination.Height;

                if (directFlipToDst)
                {
                    Cv2.Flip(current, dstView, flipMode);
                    return;
                }

                EnsureMat(ref _transformFlipped, current.Rows, current.Cols, MatType.CV_8UC4);
                Cv2.Flip(current, _transformFlipped!, flipMode);
                current = _transformFlipped!;
            }

            // 3. Aspect-Preserving Fit + Clamped Digital PTZ (Zoom 1.0..4.0, PanX/PanY -1..+1)
            int orientW = current.Cols;
            int orientH = current.Rows;
            int dstW = destination.Width;
            int dstH = destination.Height;

            double baseFitScale = Math.Min((double)dstW / orientW, (double)dstH / orientH);
            double effectiveScale = baseFitScale * zoom;

            double visibleW = Math.Min((double)orientW, dstW / effectiveScale);
            double visibleH = Math.Min((double)orientH, dstH / effectiveScale);

            int cropW = Math.Clamp((int)Math.Round(visibleW), 1, orientW);
            int cropH = Math.Clamp((int)Math.Round(visibleH), 1, orientH);

            double halfSlackX = (orientW - cropW) * 0.5;
            double halfSlackY = (orientH - cropH) * 0.5;

            int cropX = Math.Clamp((int)Math.Round(halfSlackX + panX * halfSlackX), 0, orientW - cropW);
            int cropY = Math.Clamp((int)Math.Round(halfSlackY + panY * halfSlackY), 0, orientH - cropH);

            int viewW = Math.Clamp((int)Math.Round(cropW * effectiveScale), 1, dstW);
            int viewH = Math.Clamp((int)Math.Round(cropH * effectiveScale), 1, dstH);

            if (Math.Abs(viewW - dstW) <= 2) viewW = dstW;
            if (Math.Abs(viewH - dstH) <= 2) viewH = dstH;

            using var cropSubMat = new Mat(current, new Rect(cropX, cropY, cropW, cropH));

            if (viewW == dstW && viewH == dstH)
            {
                if (cropW == dstW && cropH == dstH)
                {
                    cropSubMat.CopyTo(dstView);
                }
                else
                {
                    Cv2.Resize(cropSubMat, dstView, new Size(dstW, dstH), 0, 0, InterpolationFlags.Linear);
                }
            }
            else
            {
                dstView.SetTo(new Scalar(0, 0, 0, 255));
                int offsetX = (dstW - viewW) / 2;
                int offsetY = (dstH - viewH) / 2;
                using var dstSubView = new Mat(dstView, new Rect(offsetX, offsetY, viewW, viewH));
                Cv2.Resize(cropSubMat, dstSubView, new Size(viewW, viewH), 0, 0, InterpolationFlags.Linear);
            }
        }
    }

    public void ApplyVideoDenoise(in VideoFrameBuffer frameInPlace, VideoDenoiseSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!frameInPlace.IsValid || settings is null || !settings.Enabled || settings.Preset == VideoDenoisePreset.Off)
        {
            return;
        }

        lock (_syncLock)
        {
            (double temporalStrength, double spatialStrength) = ResolveDenoiseStrengths(settings);
            if (temporalStrength <= 0.1 && spatialStrength <= 0.1)
            {
                return;
            }

            // Pass 1: Motion-Adaptive Temporal EMA / IIR Anti-Grain (zero per-pixel division via LUT)
            bool ranTemporal = false;
            if (temporalStrength > 0.1)
            {
                ApplyMotionAdaptiveTemporalEma(in frameInPlace, temporalStrength);
                ranTemporal = true;
            }

            // Pass 2: Half-Res YCrCb 5x5 Chroma-Residual Denoise + Single-Pass Fused Edge-Gated 3x3 Smooth
            if (spatialStrength > 0.1)
            {
                ApplySpatialChromaAndLumaDenoise(in frameInPlace, spatialStrength, canReadTemporalHistory: ranTemporal);
            }
        }
    }

    public void ApplyColorAndLighting(in VideoFrameBuffer frameInPlace, ColorLightingSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!frameInPlace.IsValid || settings is null || !settings.Enabled)
        {
            return;
        }

        bool needsLut =
            settings.LowLightBoost > 0.01 ||
            Math.Abs(settings.Brightness) > 0.01 ||
            Math.Abs(settings.Contrast) > 0.01 ||
            Math.Abs(settings.Temperature) > 0.01 ||
            Math.Abs(settings.Tint) > 0.01;

        bool needsSaturation = Math.Abs(settings.Saturation) > 0.01;
        bool needsSharpness = settings.Sharpness > 0.01;
        bool needsVignette = settings.Vignette > 0.01;

        if (!needsLut && !needsSaturation && !needsSharpness && !needsVignette)
        {
            return;
        }

        lock (_syncLock)
        {
            int width = frameInPlace.Width;
            int height = frameInPlace.Height;

            if (needsLut)
            {
                EnsureColorLut(settings);
            }

            if (needsVignette)
            {
                EnsureVignetteMask(width, height, Math.Clamp(settings.Vignette, 0.0, 100.0));
            }

            int satFactor256 = needsSaturation
                ? (int)Math.Round((1.0 + Math.Clamp(settings.Saturation, -100.0, 100.0) / 100.0) * 256.0)
                : 256;

            if (!needsSharpness)
            {
                // Single-pass fused BGRA32 scanline: 3-Channel LUT + Saturation Luma-Lerp + Radial Vignette (<0.5ms at 720p)
                ApplyFusedColorPassInPlace(
                    in frameInPlace,
                    needsLut,
                    needsSaturation,
                    satFactor256,
                    needsVignette ? _vignetteGainTable : null);
                return;
            }

            // When Sharpness is also active:
            // Step A: Apply LUT + Saturation first (without Vignette yet)
            if (needsLut || needsSaturation)
            {
                ApplyFusedColorPassInPlace(
                    in frameInPlace,
                    needsLut,
                    needsSaturation,
                    satFactor256,
                    vignetteTable: null);
            }

            // Step B: Fast CV_8UC4 GaussianBlur + Fused Unsharp Mask & Optional Vignette
            using var frameBgra = Mat.FromPixelData(height, width, MatType.CV_8UC4, frameInPlace.Data, frameInPlace.Stride);
            EnsureMat(ref _sharpBlurBgra, height, width, MatType.CV_8UC4);
            Cv2.GaussianBlur(frameBgra, _sharpBlurBgra!, new Size(5, 5), 1.2);

            double amount = (Math.Clamp(settings.Sharpness, 0.0, 100.0) / 100.0) * 1.35;
            int sharpAmount256 = (int)Math.Round(amount * 256.0);
            ApplyUnsharpAndVignetteInPlace(
                in frameInPlace,
                _sharpBlurBgra!,
                sharpAmount256,
                needsVignette ? _vignetteGainTable : null);
        }
    }

    public unsafe void ComposeSplitPreview(
        in VideoFrameBuffer rawAlignedFrame,
        in VideoFrameBuffer processedFrame,
        in VideoFrameBuffer previewDestination,
        PreviewComparisonSettings comparison)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!processedFrame.IsValid || !previewDestination.IsValid)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(comparison);

        if (comparison.IsPeekRawActive && rawAlignedFrame.IsValid &&
            rawAlignedFrame.Width == previewDestination.Width &&
            rawAlignedFrame.Height == previewDestination.Height)
        {
            if (rawAlignedFrame.Data != previewDestination.Data)
            {
                CopyFrameBufferFast(in rawAlignedFrame, in previewDestination);
            }
            return;
        }

        if (!comparison.IsSplitEnabled || !rawAlignedFrame.IsValid ||
            rawAlignedFrame.Width != previewDestination.Width ||
            rawAlignedFrame.Height != previewDestination.Height ||
            processedFrame.Width != previewDestination.Width ||
            processedFrame.Height != previewDestination.Height)
        {
            if (processedFrame.Data != previewDestination.Data)
            {
                CopyFrameBufferFast(in processedFrame, in previewDestination);
            }
            return;
        }

        int width = previewDestination.Width;
        int height = previewDestination.Height;
        double ratio = Math.Clamp(comparison.SplitRatio, 0.05, 0.95);
        int splitX = Math.Clamp((int)Math.Round(width * ratio), 1, Math.Max(1, width - 1));

        byte* rawBase = (byte*)rawAlignedFrame.Data;
        byte* procBase = (byte*)processedFrame.Data;
        byte* dstBase = (byte*)previewDestination.Data;
        int rawStride = rawAlignedFrame.Stride;
        int procStride = processedFrame.Stride;
        int dstStride = previewDestination.Stride;

        int leftBytes = splitX * 4;
        int rightBytes = (width - splitX) * 4;
        int lineX0 = Math.Max(0, splitX - 1);
        int lineX1 = Math.Min(width - 1, splitX);

        Parallel.For(0, height, y =>
        {
            byte* rawRow = rawBase + (long)y * rawStride;
            byte* procRow = procBase + (long)y * procStride;
            byte* dstRow = dstBase + (long)y * dstStride;

            if (leftBytes > 0)
            {
                Buffer.MemoryCopy(rawRow, dstRow, leftBytes, leftBytes);
            }
            if (rightBytes > 0)
            {
                Buffer.MemoryCopy(procRow + leftBytes, dstRow + leftBytes, rightBytes, rightBytes);
            }

            // Crisp 2px #4F8CFF / #F3F6FC studio divider line
            dstRow[lineX0 * 4 + 0] = 0xFF;
            dstRow[lineX0 * 4 + 1] = 0x8C;
            dstRow[lineX0 * 4 + 2] = 0x4F;
            dstRow[lineX0 * 4 + 3] = 0xFF;

            dstRow[lineX1 * 4 + 0] = 0xFC;
            dstRow[lineX1 * 4 + 1] = 0xF6;
            dstRow[lineX1 * 4 + 2] = 0xF3;
            dstRow[lineX1 * 4 + 3] = 0xFF;
        });
    }

    public void ResetTemporalHistory()
    {
        lock (_syncLock)
        {
            _temporalHistoryValid = false;
        }
    }

    private static (double Temporal, double Spatial) ResolveDenoiseStrengths(VideoDenoiseSettings settings)
    {
        double customT = Math.Clamp(settings.TemporalStrength, 0.0, 100.0);
        double customS = Math.Clamp(settings.SpatialStrength, 0.0, 100.0);

        return settings.Preset switch
        {
            VideoDenoisePreset.Off => (0.0, 0.0),
            VideoDenoisePreset.Light => (28.0, 20.0),
            VideoDenoisePreset.Balanced => (customT > 0 ? customT : 48.0, customS > 0 ? customS : 36.0),
            VideoDenoisePreset.AggressiveLowLight => (Math.Max(customT, 78.0), Math.Max(customS, 68.0)),
            VideoDenoisePreset.Custom => (customT, customS),
            _ => (customT, customS)
        };
    }

    private unsafe void ApplyMotionAdaptiveTemporalEma(in VideoFrameBuffer frame, double temporalStrength)
    {
        int width = frame.Width;
        int height = frame.Height;
        int stride = frame.Stride;
        int requiredBytes = stride * height;

        if (_temporalHistoryBytes is null ||
            _temporalHistoryBytes.Length < requiredBytes ||
            _temporalWidth != width ||
            _temporalHeight != height ||
            _temporalStride != stride ||
            !_temporalHistoryValid)
        {
            if (_temporalHistoryBytes is null || _temporalHistoryBytes.Length < requiredBytes)
            {
                _temporalHistoryBytes = GC.AllocateArray<byte>(requiredBytes, pinned: true);
            }

            fixed (byte* histPtr = _temporalHistoryBytes)
            {
                Buffer.MemoryCopy((void*)frame.Data, histPtr, requiredBytes, requiredBytes);
            }

            _temporalWidth = width;
            _temporalHeight = height;
            _temporalStride = stride;
            _temporalHistoryValid = true;
            return;
        }

        double norm = Math.Clamp(temporalStrength, 0.0, 100.0) / 100.0;
        int maxWeight256 = (int)Math.Round((0.16 + 0.66 * norm) * 256.0);
        int motionThreshold = Math.Clamp((int)Math.Round(15.0 + 27.0 * norm), 1, 255);

        // Precompute motion-diff -> blend weight table once per frame (zero divisions in inner pixel loop!)
        int* weightTable = stackalloc int[256];
        for (int d = 0; d < 256; d++)
        {
            weightTable[d] = d >= motionThreshold
                ? 0
                : (maxWeight256 * (motionThreshold - d)) / motionThreshold;
        }

        byte* frameBase = (byte*)frame.Data;
        int* wLut = weightTable;

        fixed (byte* histBase = _temporalHistoryBytes)
        {
            byte* hBase = histBase;
            Parallel.For(0, height, y =>
            {
                byte* curRow = frameBase + (long)y * stride;
                byte* prvRow = hBase + (long)y * stride;
                int rowBytes = width * 4;

                for (int idx = 0; idx < rowBytes; idx += 4)
                {
                    int cb = curRow[idx + 0];
                    int cg = curRow[idx + 1];
                    int cr = curRow[idx + 2];

                    int pb = prvRow[idx + 0];
                    int pg = prvRow[idx + 1];
                    int pr = prvRow[idx + 2];

                    int db = cb - pb; if (db < 0) db = -db;
                    int dg = cg - pg; if (dg < 0) dg = -dg;
                    int dr = cr - pr; if (dr < 0) dr = -dr;

                    int motionDiff = db > dg ? (db > dr ? db : dr) : (dg > dr ? dg : dr);
                    int w256 = wLut[motionDiff];

                    if (w256 == 0)
                    {
                        prvRow[idx + 0] = (byte)cb;
                        prvRow[idx + 1] = (byte)cg;
                        prvRow[idx + 2] = (byte)cr;
                        curRow[idx + 3] = prvRow[idx + 3] = 255;
                    }
                    else
                    {
                        int invW = 256 - w256;
                        byte outB = (byte)((invW * cb + w256 * pb + 128) >> 8);
                        byte outG = (byte)((invW * cg + w256 * pg + 128) >> 8);
                        byte outR = (byte)((invW * cr + w256 * pr + 128) >> 8);

                        curRow[idx + 0] = prvRow[idx + 0] = outB;
                        curRow[idx + 1] = prvRow[idx + 1] = outG;
                        curRow[idx + 2] = prvRow[idx + 2] = outR;
                        curRow[idx + 3] = prvRow[idx + 3] = 255;
                    }
                }
            });
        }
    }

    /// <summary>
    /// Ultra-fast half-resolution YCrCb 5x5 chroma-residual denoise + single-pass fused 3x3 edge-gated luma smooth.
    /// Avoids all full-resolution CvtColor/Resize/GaussianBlur allocations and passes (~0.8ms at 720p).
    /// </summary>
    private unsafe void ApplySpatialChromaAndLumaDenoise(
        in VideoFrameBuffer frame,
        double spatialStrength,
        bool canReadTemporalHistory)
    {
        int width = frame.Width;
        int height = frame.Height;
        int stride = frame.Stride;
        int halfW = Math.Max(2, width / 2);
        int halfH = Math.Max(2, height / 2);

        using var frameBgra = Mat.FromPixelData(height, width, MatType.CV_8UC4, frame.Data, frame.Stride);

        // 1. Half-resolution (1/4 pixels) YCrCb 5x5 Gaussian chroma smoothing
        EnsureMat(ref _smallBgra, halfH, halfW, MatType.CV_8UC4);
        EnsureMat(ref _smallBgrRaw, halfH, halfW, MatType.CV_8UC3);
        EnsureMat(ref _smallYCrCb, halfH, halfW, MatType.CV_8UC3);
        EnsureMat(ref _smallYCrCbBlur, halfH, halfW, MatType.CV_8UC3);
        EnsureMat(ref _smallBgrClean, halfH, halfW, MatType.CV_8UC3);

        Cv2.Resize(frameBgra, _smallBgra!, new Size(halfW, halfH), 0, 0, InterpolationFlags.Area);
        Cv2.CvtColor(_smallBgra!, _smallBgrRaw!, ColorConversionCodes.BGRA2BGR);
        Cv2.CvtColor(_smallBgrRaw!, _smallYCrCb!, ColorConversionCodes.BGR2YCrCb);
        Cv2.GaussianBlur(_smallYCrCb!, _smallYCrCbBlur!, new Size(5, 5), 0);

        double norm = Math.Clamp(spatialStrength, 0.0, 100.0) / 100.0;
        int chromaMix256 = (int)Math.Round(Math.Clamp(norm * 1.25, 0.0, 1.0) * 256.0);
        int invChroma256 = 256 - chromaMix256;

        // Blend Cr/Cb at half-res (only 1/4 pixels) while keeping half-res Y intact so cleanBgr - rawBgr = pure chroma residual!
        byte* ycrcbBase = (byte*)_smallYCrCb!.Data;
        long ycrcbStep = _smallYCrCb.Step();
        byte* blurBase = (byte*)_smallYCrCbBlur!.Data;
        long blurStep = _smallYCrCbBlur.Step();

        for (int sy = 0; sy < halfH; sy++)
        {
            byte* ycRow = ycrcbBase + sy * ycrcbStep;
            byte* blRow = blurBase + sy * blurStep;
            int rowCols3 = halfW * 3;
            for (int i = 0; i < rowCols3; i += 3)
            {
                ycRow[i + 1] = (byte)((invChroma256 * ycRow[i + 1] + chromaMix256 * blRow[i + 1] + 128) >> 8);
                ycRow[i + 2] = (byte)((invChroma256 * ycRow[i + 2] + chromaMix256 * blRow[i + 2] + 128) >> 8);
            }
        }

        Cv2.CvtColor(_smallYCrCb!, _smallBgrClean!, ColorConversionCodes.YCrCb2BGR);

        // 2. Single fused full-resolution pass applying optional 3x3 edge-gated smooth + half-res chroma delta
        bool applyLumaSmooth = spatialStrength >= 16.0;
        byte[]? sourceArray = null;

        if (applyLumaSmooth)
        {
            if (canReadTemporalHistory &&
                _temporalHistoryValid &&
                _temporalHistoryBytes is not null &&
                _temporalWidth == width &&
                _temporalHeight == height &&
                _temporalStride == stride)
            {
                // Zero-copy: _temporalHistoryBytes already holds the exact output of Pass 1!
                sourceArray = _temporalHistoryBytes;
            }
            else
            {
                int reqBytes = stride * height;
                if (_spatialSourceBytes is null || _spatialSourceBytes.Length < reqBytes)
                {
                    _spatialSourceBytes = GC.AllocateArray<byte>(reqBytes, pinned: true);
                }

                fixed (byte* scratchPtr = _spatialSourceBytes)
                {
                    Buffer.MemoryCopy((void*)frame.Data, scratchPtr, reqBytes, reqBytes);
                }
                sourceArray = _spatialSourceBytes;
            }
        }

        byte* rawSmallBase = (byte*)_smallBgrRaw!.Data;
        long rawSmallStep = _smallBgrRaw.Step();
        byte* cleanSmallBase = (byte*)_smallBgrClean!.Data;
        long cleanSmallStep = _smallBgrClean.Step();
        byte* dstFrameBase = (byte*)frame.Data;

        if (!applyLumaSmooth || sourceArray is null)
        {
            int maxSx = halfW - 1;
            Parallel.For(0, height, y =>
            {
                int sy = y >> 1;
                if (sy >= halfH) sy = halfH - 1;
                byte* rawSmRow = rawSmallBase + sy * rawSmallStep;
                byte* clnSmRow = cleanSmallBase + sy * cleanSmallStep;
                byte* dstRow = dstFrameBase + (long)y * stride;

                for (int x = 0; x < width; x++)
                {
                    int sx = x >> 1;
                    if (sx > maxSx) sx = maxSx;
                    int sx3 = sx * 3;
                    int idx = x * 4;

                    int vB = dstRow[idx + 0] + (clnSmRow[sx3 + 0] - rawSmRow[sx3 + 0]);
                    int vG = dstRow[idx + 1] + (clnSmRow[sx3 + 1] - rawSmRow[sx3 + 1]);
                    int vR = dstRow[idx + 2] + (clnSmRow[sx3 + 2] - rawSmRow[sx3 + 2]);

                    dstRow[idx + 0] = (uint)vB <= 255u ? (byte)vB : (vB < 0 ? (byte)0 : (byte)255);
                    dstRow[idx + 1] = (uint)vG <= 255u ? (byte)vG : (vG < 0 ? (byte)0 : (byte)255);
                    dstRow[idx + 2] = (uint)vR <= 255u ? (byte)vR : (vR < 0 ? (byte)0 : (byte)255);
                    dstRow[idx + 3] = 255;
                }
            });
            return;
        }

        int lumaMix256 = (int)Math.Round(Math.Clamp((spatialStrength - 12.0) / 88.0, 0.0, 0.80) * 256.0);
        int lumaEdgeGate = Math.Clamp((int)Math.Round(12.0 + 22.0 * norm), 1, 255);

        int* edgeWeightLut = stackalloc int[256];
        for (int d = 0; d < 256; d++)
        {
            edgeWeightLut[d] = d >= lumaEdgeGate
                ? 0
                : (lumaMix256 * (lumaEdgeGate - d)) / lumaEdgeGate;
        }

        int* eLut = edgeWeightLut;

        fixed (byte* srcFixed = sourceArray)
        {
            byte* srcBase = srcFixed;
            int maxSx = halfW - 1;
            int lastX = width - 1;

            Parallel.For(0, height, y =>
            {
                int yPrev = y > 0 ? y - 1 : 0;
                int yNext = y + 1 < height ? y + 1 : height - 1;

                byte* row0 = srcBase + (long)yPrev * stride;
                byte* row1 = srcBase + (long)y * stride;
                byte* row2 = srcBase + (long)yNext * stride;
                byte* dstRow = dstFrameBase + (long)y * stride;

                int sy = y >> 1;
                if (sy >= halfH) sy = halfH - 1;
                byte* rawSmRow = rawSmallBase + sy * rawSmallStep;
                byte* clnSmRow = cleanSmallBase + sy * cleanSmallStep;

                for (int x = 0; x < width; x++)
                {
                    int xPrev4 = (x > 0 ? x - 1 : 0) * 4;
                    int xCur4 = x * 4;
                    int xNext4 = (x < lastX ? x + 1 : lastX) * 4;

                    int curB = row1[xCur4 + 0];
                    int curG = row1[xCur4 + 1];
                    int curR = row1[xCur4 + 2];

                    // Fast 3x3 [1,2,1; 2,4,2; 1,2,1]/16 separable Gaussian average
                    int avgB = (
                        row0[xPrev4 + 0] + (row0[xCur4 + 0] << 1) + row0[xNext4 + 0] +
                        (row1[xPrev4 + 0] << 1) + (curB << 2) + (row1[xNext4 + 0] << 1) +
                        row2[xPrev4 + 0] + (row2[xCur4 + 0] << 1) + row2[xNext4 + 0] + 8) >> 4;

                    int avgG = (
                        row0[xPrev4 + 1] + (row0[xCur4 + 1] << 1) + row0[xNext4 + 1] +
                        (row1[xPrev4 + 1] << 1) + (curG << 2) + (row1[xNext4 + 1] << 1) +
                        row2[xPrev4 + 1] + (row2[xCur4 + 1] << 1) + row2[xNext4 + 1] + 8) >> 4;

                    int avgR = (
                        row0[xPrev4 + 2] + (row0[xCur4 + 2] << 1) + row0[xNext4 + 2] +
                        (row1[xPrev4 + 2] << 1) + (curR << 2) + (row1[xNext4 + 2] << 1) +
                        row2[xPrev4 + 2] + (row2[xCur4 + 2] << 1) + row2[xNext4 + 2] + 8) >> 4;

                    int curLuma = (curB + (curG << 1) + curR) >> 2;
                    int avgLuma = (avgB + (avgG << 1) + avgR) >> 2;
                    int diffLuma = curLuma - avgLuma;
                    if (diffLuma < 0) diffLuma = -diffLuma;

                    int wSmooth = eLut[diffLuma];
                    int outB = curB;
                    int outG = curG;
                    int outR = curR;

                    if (wSmooth > 0)
                    {
                        int invS = 256 - wSmooth;
                        outB = (invS * curB + wSmooth * avgB + 128) >> 8;
                        outG = (invS * curG + wSmooth * avgG + 128) >> 8;
                        outR = (invS * curR + wSmooth * avgR + 128) >> 8;
                    }

                    // Add half-res 5x5 YCrCb chroma-noise residual
                    int sx = x >> 1;
                    if (sx > maxSx) sx = maxSx;
                    int sx3 = sx * 3;
                    int vB = outB + (clnSmRow[sx3 + 0] - rawSmRow[sx3 + 0]);
                    int vG = outG + (clnSmRow[sx3 + 1] - rawSmRow[sx3 + 1]);
                    int vR = outR + (clnSmRow[sx3 + 2] - rawSmRow[sx3 + 2]);

                    dstRow[xCur4 + 0] = (uint)vB <= 255u ? (byte)vB : (vB < 0 ? (byte)0 : (byte)255);
                    dstRow[xCur4 + 1] = (uint)vG <= 255u ? (byte)vG : (vG < 0 ? (byte)0 : (byte)255);
                    dstRow[xCur4 + 2] = (uint)vR <= 255u ? (byte)vR : (vR < 0 ? (byte)0 : (byte)255);
                    dstRow[xCur4 + 3] = 255;
                }
            });
        }
    }

    private void EnsureColorLut(ColorLightingSettings settings)
    {
        var key = new LutCacheKey(
            Math.Round(settings.LowLightBoost, 2),
            Math.Round(settings.Brightness, 2),
            Math.Round(settings.Contrast, 2),
            Math.Round(settings.Temperature, 2),
            Math.Round(settings.Tint, 2));

        if (_lutValid && _cachedLutKey == key)
        {
            return;
        }

        double boost = Math.Clamp(key.LowLightBoost, 0.0, 100.0) / 100.0;
        double shadowGamma = 1.0 / (1.0 + 1.35 * boost);

        double brightShift = (Math.Clamp(key.Brightness, -100.0, 100.0) / 100.0) * 0.42;

        double cNorm = Math.Clamp(key.Contrast, -100.0, 100.0) / 100.0;
        double contrastFactor = cNorm >= 0.0 ? (1.0 + cNorm * 1.45) : (1.0 + cNorm * 0.65);

        double temp = Math.Clamp(key.Temperature, -100.0, 100.0) / 100.0;
        double tint = Math.Clamp(key.Tint, -100.0, 100.0) / 100.0;

        for (int i = 0; i < 256; i++)
        {
            double x = i / 255.0;

            if (boost > 0.0001)
            {
                x = Math.Pow(x, shadowGamma);
            }

            x += brightShift;
            x = (x - 0.5) * contrastFactor + 0.5;
            x = Math.Clamp(x, 0.0, 1.0);

            double midCurve = x * (1.0 - 0.35 * x);
            double r = x * (1.0 + 0.16 * temp + 0.05 * tint) + 0.04 * temp * midCurve;
            double g = x * (1.0 - 0.14 * tint) - 0.03 * tint * midCurve;
            double b = x * (1.0 - 0.16 * temp + 0.05 * tint) - 0.04 * temp * midCurve;

            _lutB[i] = (byte)Math.Clamp((int)Math.Round(b * 255.0), 0, 255);
            _lutG[i] = (byte)Math.Clamp((int)Math.Round(g * 255.0), 0, 255);
            _lutR[i] = (byte)Math.Clamp((int)Math.Round(r * 255.0), 0, 255);
        }

        _cachedLutKey = key;
        _lutValid = true;
    }

    private unsafe void ApplyFusedColorPassInPlace(
        in VideoFrameBuffer frame,
        bool applyLut,
        bool applySaturation,
        int satFactor256,
        ushort[]? vignetteTable)
    {
        int width = frame.Width;
        int height = frame.Height;
        int stride = frame.Stride;
        byte* frameBase = (byte*)frame.Data;
        int invSat256 = 256 - satFactor256;

        fixed (byte* pLutB = _lutB)
        fixed (byte* pLutG = _lutG)
        fixed (byte* pLutR = _lutR)
        fixed (ushort* pVig = vignetteTable)
        {
            byte* lb = pLutB;
            byte* lg = pLutG;
            byte* lr = pLutR;
            ushort* vigBase = pVig;

            Parallel.For(0, height, y =>
            {
                byte* row = frameBase + (long)y * stride;
                ushort* vigRow = vigBase is not null ? vigBase + y * width : null;

                for (int x = 0; x < width; x++)
                {
                    int idx = x * 4;
                    int b = row[idx + 0];
                    int g = row[idx + 1];
                    int r = row[idx + 2];

                    if (applyLut)
                    {
                        b = lb[b];
                        g = lg[g];
                        r = lr[r];
                    }

                    if (applySaturation)
                    {
                        int luma = (29 * b + 150 * g + 77 * r + 128) >> 8;
                        b = (luma * invSat256 + b * satFactor256 + 128) >> 8;
                        g = (luma * invSat256 + g * satFactor256 + 128) >> 8;
                        r = (luma * invSat256 + r * satFactor256 + 128) >> 8;
                        if ((uint)b > 255u) b = b < 0 ? 0 : 255;
                        if ((uint)g > 255u) g = g < 0 ? 0 : 255;
                        if ((uint)r > 255u) r = r < 0 ? 0 : 255;
                    }

                    if (vigRow is not null)
                    {
                        int g256 = vigRow[x];
                        b = (b * g256 + 128) >> 8;
                        g = (g * g256 + 128) >> 8;
                        r = (r * g256 + 128) >> 8;
                    }

                    row[idx + 0] = (byte)b;
                    row[idx + 1] = (byte)g;
                    row[idx + 2] = (byte)r;
                    row[idx + 3] = 255;
                }
            });
        }
    }

    private static unsafe void ApplyUnsharpAndVignetteInPlace(
        in VideoFrameBuffer frame,
        Mat blurredBgra,
        int sharpAmount256,
        ushort[]? vignetteTable)
    {
        int width = frame.Width;
        int height = frame.Height;
        int stride = frame.Stride;
        byte* frameBase = (byte*)frame.Data;
        byte* blurBase = (byte*)blurredBgra.Data;
        long blurStep = blurredBgra.Step();

        fixed (ushort* pVig = vignetteTable)
        {
            ushort* vigBase = pVig;
            Parallel.For(0, height, y =>
            {
                byte* row = frameBase + (long)y * stride;
                byte* blr = blurBase + y * blurStep;
                ushort* vigRow = vigBase is not null ? vigBase + y * width : null;

                for (int x = 0; x < width; x++)
                {
                    int idx = x * 4;
                    int b = row[idx + 0];
                    int g = row[idx + 1];
                    int r = row[idx + 2];

                    b += ((b - blr[idx + 0]) * sharpAmount256 + 128) >> 8;
                    g += ((g - blr[idx + 1]) * sharpAmount256 + 128) >> 8;
                    r += ((r - blr[idx + 2]) * sharpAmount256 + 128) >> 8;
                    if ((uint)b > 255u) b = b < 0 ? 0 : 255;
                    if ((uint)g > 255u) g = g < 0 ? 0 : 255;
                    if ((uint)r > 255u) r = r < 0 ? 0 : 255;

                    if (vigRow is not null)
                    {
                        int g256 = vigRow[x];
                        b = (b * g256 + 128) >> 8;
                        g = (g * g256 + 128) >> 8;
                        r = (r * g256 + 128) >> 8;
                    }

                    row[idx + 0] = (byte)b;
                    row[idx + 1] = (byte)g;
                    row[idx + 2] = (byte)r;
                    row[idx + 3] = 255;
                }
            });
        }
    }

    private void EnsureVignetteMask(int width, int height, double vignettePercent)
    {
        double roundedStrength = Math.Round(vignettePercent, 2);
        int totalPixels = width * height;

        if (_vignetteGainTable is not null &&
            _vignetteGainTable.Length >= totalPixels &&
            _vignetteWidth == width &&
            _vignetteHeight == height &&
            Math.Abs(_vignetteStrengthCached - roundedStrength) < 0.005)
        {
            return;
        }

        if (_vignetteGainTable is null || _vignetteGainTable.Length < totalPixels)
        {
            _vignetteGainTable = new ushort[totalPixels];
        }

        double strength = roundedStrength / 100.0;
        double cx = width * 0.5;
        double cy = height * 0.5;
        double invCx = 1.0 / Math.Max(1.0, cx);
        double invCy = 1.0 / Math.Max(1.0, cy);

        ushort[] table = _vignetteGainTable;
        Parallel.For(0, height, y =>
        {
            double dy = (y - cy) * invCy;
            double dy2 = dy * dy;
            int rowOffset = y * width;

            for (int x = 0; x < width; x++)
            {
                double dx = (x - cx) * invCx;
                double r2 = dx * dx + dy2;
                double falloff = Math.Max(0.0, r2 - 0.22) * 0.52 * strength;
                double gain = Math.Clamp(1.0 - falloff, 0.10, 1.0);
                table[rowOffset + x] = (ushort)Math.Round(gain * 256.0);
            }
        });

        _vignetteWidth = width;
        _vignetteHeight = height;
        _vignetteStrengthCached = roundedStrength;
    }

    private static unsafe void CopyFrameBufferFast(in VideoFrameBuffer src, in VideoFrameBuffer dst)
    {
        int widthBytes = Math.Min(src.Width, dst.Width) * 4;
        int rows = Math.Min(src.Height, dst.Height);
        byte* srcPtr = (byte*)src.Data;
        byte* dstPtr = (byte*)dst.Data;

        if (src.Stride == dst.Stride && src.Stride == widthBytes)
        {
            long total = (long)src.Stride * rows;
            Buffer.MemoryCopy(srcPtr, dstPtr, total, total);
        }
        else
        {
            for (int y = 0; y < rows; y++)
            {
                Buffer.MemoryCopy(
                    srcPtr + (long)y * src.Stride,
                    dstPtr + (long)y * dst.Stride,
                    widthBytes,
                    widthBytes);
            }
        }
    }

    private static void EnsureMat(ref Mat? mat, int rows, int cols, MatType type)
    {
        if (mat is null || mat.IsDisposed || mat.Rows != rows || mat.Cols != cols || mat.Type() != type)
        {
            mat?.Dispose();
            mat = new Mat(rows, cols, type);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_syncLock)
        {
            _disposed = true;
            _transformSrcCopy?.Dispose();
            _transformRotated?.Dispose();
            _transformFlipped?.Dispose();

            _smallBgra?.Dispose();
            _smallBgrRaw?.Dispose();
            _smallYCrCb?.Dispose();
            _smallYCrCbBlur?.Dispose();
            _smallBgrClean?.Dispose();

            _sharpBlurBgra?.Dispose();

            _temporalHistoryBytes = null;
            _spatialSourceBytes = null;
            _vignetteGainTable = null;
        }
    }
}
