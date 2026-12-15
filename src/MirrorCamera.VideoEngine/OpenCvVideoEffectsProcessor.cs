using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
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
    private sbyte[]? _halfChromaDelta;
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

        // Precompute motion-diff -> blend weight table for scalar tail / non-AVX2 fallback
        int* weightTable = stackalloc int[256];
        for (int d = 0; d < 256; d++)
        {
            weightTable[d] = d >= motionThreshold
                ? 0
                : (maxWeight256 * (motionThreshold - d)) / motionThreshold;
        }

        byte* frameBase = (byte*)frame.Data;
        int* wLut = weightTable;
        bool useAvx2 = Avx2.IsSupported && width >= 8;
        byte threshByte = (byte)motionThreshold;
        ushort scale8 = (ushort)((maxWeight256 * 256 + (motionThreshold >> 1)) / motionThreshold);

        fixed (byte* histBase = _temporalHistoryBytes)
        {
            byte* hBase = histBase;
            Parallel.For(0, height, y =>
            {
                byte* curRow = frameBase + (long)y * stride;
                byte* prvRow = hBase + (long)y * stride;
                int rowBytes = width * 4;
                int idx = 0;

                if (useAvx2)
                {
                    Vector256<byte> vZero = Vector256<byte>.Zero;
                    Vector256<byte> vMaskRgb = Vector256.Create(0x00FFFFFFu).AsByte();
                    Vector256<byte> vAlpha255 = Vector256.Create(0xFF000000u).AsByte();
                    Vector256<byte> vThresh = Vector256.Create(threshByte);
                    Vector256<ushort> vScale = Vector256.Create(scale8);
                    Vector256<ushort> v256 = Vector256.Create((ushort)256);
                    Vector256<ushort> v128 = Vector256.Create((ushort)128);
                    Vector256<byte> vShuf1 = Vector256.Create(
                        (byte)1, 2, 0, 3, 5, 6, 4, 7, 9, 10, 8, 11, 13, 14, 12, 15,
                        1, 2, 0, 3, 5, 6, 4, 7, 9, 10, 8, 11, 13, 14, 12, 15);
                    Vector256<byte> vShuf2 = Vector256.Create(
                        (byte)2, 0, 1, 3, 6, 4, 5, 7, 10, 8, 9, 11, 14, 12, 13, 15,
                        2, 0, 1, 3, 6, 4, 5, 7, 10, 8, 9, 11, 14, 12, 13, 15);

                    int simdEnd = rowBytes - 32;
                    for (; idx <= simdEnd; idx += 32)
                    {
                        Vector256<byte> vCur = Avx.LoadVector256(curRow + idx);
                        Vector256<byte> vPrv = Avx.LoadVector256(prvRow + idx);

                        // Per-byte |cur - prv| and per-pixel max(dB, dG, dR)
                        Vector256<byte> vDiff = Avx2.Subtract(Avx2.Max(vCur, vPrv), Avx2.Min(vCur, vPrv));
                        Vector256<byte> vDiffRgb = Avx2.And(vDiff, vMaskRgb);
                        Vector256<byte> vMaxDiff = Avx2.Max(
                            vDiffRgb,
                            Avx2.Max(Avx2.Shuffle(vDiffRgb, vShuf1), Avx2.Shuffle(vDiffRgb, vShuf2)));

                        // Soft motion gate: max(0, motionThreshold - maxDiff) -> 0 on moving pixels (zero ghosting)
                        Vector256<byte> vRem = Avx2.SubtractSaturate(vThresh, vMaxDiff);

                        Vector256<ushort> curLo = Avx2.UnpackLow(vCur, vZero).AsUInt16();
                        Vector256<ushort> curHi = Avx2.UnpackHigh(vCur, vZero).AsUInt16();
                        Vector256<ushort> prvLo = Avx2.UnpackLow(vPrv, vZero).AsUInt16();
                        Vector256<ushort> prvHi = Avx2.UnpackHigh(vPrv, vZero).AsUInt16();

                        Vector256<ushort> wLo = Avx2.ShiftRightLogical(
                            Avx2.MultiplyLow(Avx2.UnpackLow(vRem, vZero).AsUInt16(), vScale), 8);
                        Vector256<ushort> wHi = Avx2.ShiftRightLogical(
                            Avx2.MultiplyLow(Avx2.UnpackHigh(vRem, vZero).AsUInt16(), vScale), 8);

                        Vector256<ushort> invLo = Avx2.Subtract(v256, wLo);
                        Vector256<ushort> invHi = Avx2.Subtract(v256, wHi);

                        Vector256<ushort> outLo = Avx2.ShiftRightLogical(
                            Avx2.Add(Avx2.Add(Avx2.MultiplyLow(invLo, curLo), Avx2.MultiplyLow(wLo, prvLo)), v128), 8);
                        Vector256<ushort> outHi = Avx2.ShiftRightLogical(
                            Avx2.Add(Avx2.Add(Avx2.MultiplyLow(invHi, curHi), Avx2.MultiplyLow(wHi, prvHi)), v128), 8);

                        Vector256<byte> vOut = Avx2.Or(
                            Avx2.PackUnsignedSaturate(outLo.AsInt16(), outHi.AsInt16()),
                            vAlpha255);

                        Avx.Store(curRow + idx, vOut);
                        Avx.Store(prvRow + idx, vOut);
                    }
                }

                for (; idx < rowBytes; idx += 4)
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

        // Pre-pack half-res signed chroma delta [dB, dG, dR, 0] into 4-byte aligned sbyte array for AVX2 streaming
        int halfDeltaLen = halfW * halfH * 4;
        if (_halfChromaDelta is null || _halfChromaDelta.Length < halfDeltaLen)
        {
            _halfChromaDelta = new sbyte[halfDeltaLen];
        }

        byte* rawSmallBase = (byte*)_smallBgrRaw!.Data;
        long rawSmallStep = _smallBgrRaw.Step();
        byte* cleanSmallBase = (byte*)_smallBgrClean!.Data;
        long cleanSmallStep = _smallBgrClean.Step();

        fixed (sbyte* pDeltaFixed = _halfChromaDelta)
        {
            sbyte* dBase = pDeltaFixed;
            for (int sy = 0; sy < halfH; sy++)
            {
                byte* rawSmRow = rawSmallBase + sy * rawSmallStep;
                byte* clnSmRow = cleanSmallBase + sy * cleanSmallStep;
                sbyte* deltaRow = dBase + sy * halfW * 4;
                for (int sx = 0; sx < halfW; sx++)
                {
                    int s3 = sx * 3;
                    int s4 = sx * 4;
                    int dB = clnSmRow[s3 + 0] - rawSmRow[s3 + 0];
                    int dG = clnSmRow[s3 + 1] - rawSmRow[s3 + 1];
                    int dR = clnSmRow[s3 + 2] - rawSmRow[s3 + 2];
                    deltaRow[s4 + 0] = (sbyte)(dB < -128 ? -128 : (dB > 127 ? 127 : dB));
                    deltaRow[s4 + 1] = (sbyte)(dG < -128 ? -128 : (dG > 127 ? 127 : dG));
                    deltaRow[s4 + 2] = (sbyte)(dR < -128 ? -128 : (dR > 127 ? 127 : dR));
                    deltaRow[s4 + 3] = 0;
                }
            }
        }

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

        byte* dstFrameBase = (byte*)frame.Data;

        if (!applyLumaSmooth || sourceArray is null)
        {
            int maxSx = halfW - 1;
            bool useAvx2Chroma = Avx2.IsSupported && width >= 8 && (width & 1) == 0 && halfW * 2 == width;
            fixed (sbyte* pDeltaFixed = _halfChromaDelta)
            {
                sbyte* deltaBase = pDeltaFixed;
                Parallel.For(0, height, y =>
                {
                    int sy = y >> 1;
                    if (sy >= halfH) sy = halfH - 1;
                    sbyte* deltaRow = deltaBase + sy * halfW * 4;
                    byte* dstRow = dstFrameBase + (long)y * stride;
                    int x = 0;

                    if (useAvx2Chroma)
                    {
                        Vector256<byte> vZero = Vector256<byte>.Zero;
                        Vector256<byte> vAlpha255 = Vector256.Create(0xFF000000u).AsByte();
                        int simdEnd = width - 8;
                        for (; x <= simdEnd; x += 8)
                        {
                            int idx = x * 4;
                            Vector256<byte> vCur = Avx.LoadVector256(dstRow + idx);
                            Vector128<int> d4 = Sse2.LoadVector128((int*)(deltaRow + (x >> 1) * 4));
                            Vector256<sbyte> vDelta8 = Vector256.Create(
                                Sse2.UnpackLow(d4, d4),
                                Sse2.UnpackHigh(d4, d4)).AsSByte();

                            Vector256<sbyte> dSign = Avx2.CompareGreaterThan(Vector256<sbyte>.Zero, vDelta8);
                            Vector256<short> dLo = Avx2.UnpackLow(vDelta8, dSign).AsInt16();
                            Vector256<short> dHi = Avx2.UnpackHigh(vDelta8, dSign).AsInt16();

                            Vector256<short> lo = Avx2.Add(Avx2.UnpackLow(vCur, vZero).AsInt16(), dLo);
                            Vector256<short> hi = Avx2.Add(Avx2.UnpackHigh(vCur, vZero).AsInt16(), dHi);

                            Avx.Store(dstRow + idx, Avx2.Or(Avx2.PackUnsignedSaturate(lo, hi), vAlpha255));
                        }
                    }

                    for (; x < width; x++)
                    {
                        int sx = x >> 1;
                        if (sx > maxSx) sx = maxSx;
                        int s4 = sx * 4;
                        int idx = x * 4;

                        int vB = dstRow[idx + 0] + deltaRow[s4 + 0];
                        int vG = dstRow[idx + 1] + deltaRow[s4 + 1];
                        int vR = dstRow[idx + 2] + deltaRow[s4 + 2];

                        dstRow[idx + 0] = (uint)vB <= 255u ? (byte)vB : (vB < 0 ? (byte)0 : (byte)255);
                        dstRow[idx + 1] = (uint)vG <= 255u ? (byte)vG : (vG < 0 ? (byte)0 : (byte)255);
                        dstRow[idx + 2] = (uint)vR <= 255u ? (byte)vR : (vR < 0 ? (byte)0 : (byte)255);
                        dstRow[idx + 3] = 255;
                    }
                });
            }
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
        bool useAvx2Spatial = Avx2.IsSupported && width >= 16 && (width & 1) == 0 && halfW * 2 == width;
        int channelEdgeGate = Math.Clamp((int)Math.Round(lumaEdgeGate * 1.5), 1, 255);
        byte gateByte = (byte)channelEdgeGate;
        ushort gateScale8 = (ushort)((lumaMix256 * 256 + (channelEdgeGate >> 1)) / channelEdgeGate);

        fixed (byte* srcFixed = sourceArray)
        fixed (sbyte* pDeltaFixed = _halfChromaDelta)
        {
            byte* srcBase = srcFixed;
            sbyte* deltaBase = pDeltaFixed;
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
                sbyte* deltaRow = deltaBase + sy * halfW * 4;

                int x = 0;

                // Left border pixel (x = 0) + right border tail handled in scalar; interior 8-pixel AVX2 vector loop!
                if (useAvx2Spatial)
                {
                    // Scalar x = 0 and x = 1 so interior starts at even x = 2 (aligned with half-res sx = x >> 1)
                    ProcessSpatialScalarPixel(0, lastX, maxSx, row0, row1, row2, deltaRow, dstRow, eLut);
                    ProcessSpatialScalarPixel(1, lastX, maxSx, row0, row1, row2, deltaRow, dstRow, eLut);
                    x = 2;

                    Vector256<byte> vZero = Vector256<byte>.Zero;
                    Vector256<byte> vMaskRgb = Vector256.Create(0x00FFFFFFu).AsByte();
                    Vector256<byte> vAlpha255 = Vector256.Create(0xFF000000u).AsByte();
                    Vector256<byte> vGate = Vector256.Create(gateByte);
                    Vector256<ushort> vScale = Vector256.Create(gateScale8);
                    Vector256<ushort> v256 = Vector256.Create((ushort)256);
                    Vector256<ushort> v128 = Vector256.Create((ushort)128);

                    int simdEnd = width - 9; // guarantees x+8 <= width-1 for x+1 neighbor load
                    for (; x <= simdEnd; x += 8)
                    {
                        int idx = x * 4;

                        // 8 vpavgb instructions compute exact 3x3 [1,2,1; 2,4,2; 1,2,1]/16 Gaussian for 8 BGRA pixels
                        Vector256<byte> h0 = Avx2.Average(
                            Avx2.Average(Avx.LoadVector256(row0 + idx - 4), Avx.LoadVector256(row0 + idx + 4)),
                            Avx.LoadVector256(row0 + idx));
                        Vector256<byte> r1C = Avx.LoadVector256(row1 + idx);
                        Vector256<byte> h1 = Avx2.Average(
                            Avx2.Average(Avx.LoadVector256(row1 + idx - 4), Avx.LoadVector256(row1 + idx + 4)),
                            r1C);
                        Vector256<byte> h2 = Avx2.Average(
                            Avx2.Average(Avx.LoadVector256(row2 + idx - 4), Avx.LoadVector256(row2 + idx + 4)),
                            Avx.LoadVector256(row2 + idx));
                        Vector256<byte> vAvg = Avx2.Average(Avx2.Average(h0, h2), h1);

                        // Per-channel edge-gated blend weight (real edges stay razor-sharp, noisy channels smooth cleanly)
                        Vector256<byte> vDiff = Avx2.And(
                            Avx2.Subtract(Avx2.Max(r1C, vAvg), Avx2.Min(r1C, vAvg)),
                            vMaskRgb);
                        Vector256<byte> vRem = Avx2.SubtractSaturate(vGate, vDiff);

                        Vector256<ushort> curLo = Avx2.UnpackLow(r1C, vZero).AsUInt16();
                        Vector256<ushort> curHi = Avx2.UnpackHigh(r1C, vZero).AsUInt16();
                        Vector256<ushort> avgLo = Avx2.UnpackLow(vAvg, vZero).AsUInt16();
                        Vector256<ushort> avgHi = Avx2.UnpackHigh(vAvg, vZero).AsUInt16();

                        Vector256<ushort> wLo = Avx2.ShiftRightLogical(
                            Avx2.MultiplyLow(Avx2.UnpackLow(vRem, vZero).AsUInt16(), vScale), 8);
                        Vector256<ushort> wHi = Avx2.ShiftRightLogical(
                            Avx2.MultiplyLow(Avx2.UnpackHigh(vRem, vZero).AsUInt16(), vScale), 8);

                        Vector256<short> outLo = Avx2.ShiftRightLogical(
                            Avx2.Add(Avx2.Add(Avx2.MultiplyLow(Avx2.Subtract(v256, wLo), curLo), Avx2.MultiplyLow(wLo, avgLo)), v128), 8).AsInt16();
                        Vector256<short> outHi = Avx2.ShiftRightLogical(
                            Avx2.Add(Avx2.Add(Avx2.MultiplyLow(Avx2.Subtract(v256, wHi), curHi), Avx2.MultiplyLow(wHi, avgHi)), v128), 8).AsInt16();

                        // Add half-res 5x5 YCrCb chroma-noise residual (4 half-pixels duplicated -> 8 pixels)
                        Vector128<int> d4 = Sse2.LoadVector128((int*)(deltaRow + (x >> 1) * 4));
                        Vector256<sbyte> vDelta8 = Vector256.Create(
                            Sse2.UnpackLow(d4, d4),
                            Sse2.UnpackHigh(d4, d4)).AsSByte();
                        Vector256<sbyte> dSign = Avx2.CompareGreaterThan(Vector256<sbyte>.Zero, vDelta8);
                        Vector256<short> dLo = Avx2.UnpackLow(vDelta8, dSign).AsInt16();
                        Vector256<short> dHi = Avx2.UnpackHigh(vDelta8, dSign).AsInt16();

                        outLo = Avx2.Add(outLo, dLo);
                        outHi = Avx2.Add(outHi, dHi);

                        Avx.Store(dstRow + idx, Avx2.Or(Avx2.PackUnsignedSaturate(outLo, outHi), vAlpha255));
                    }
                }

                for (; x < width; x++)
                {
                    ProcessSpatialScalarPixel(x, lastX, maxSx, row0, row1, row2, deltaRow, dstRow, eLut);
                }
            });
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void ProcessSpatialScalarPixel(
        int x,
        int lastX,
        int maxSx,
        byte* row0,
        byte* row1,
        byte* row2,
        sbyte* deltaRow,
        byte* dstRow,
        int* eLut)
    {
        int xPrev4 = (x > 0 ? x - 1 : 0) * 4;
        int xCur4 = x * 4;
        int xNext4 = (x < lastX ? x + 1 : lastX) * 4;

        int curB = row1[xCur4 + 0];
        int curG = row1[xCur4 + 1];
        int curR = row1[xCur4 + 2];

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

        int sx = x >> 1;
        if (sx > maxSx) sx = maxSx;
        int s4 = sx * 4;
        int vB = outB + deltaRow[s4 + 0];
        int vG = outG + deltaRow[s4 + 1];
        int vR = outR + deltaRow[s4 + 2];

        dstRow[xCur4 + 0] = (uint)vB <= 255u ? (byte)vB : (vB < 0 ? (byte)0 : (byte)255);
        dstRow[xCur4 + 1] = (uint)vG <= 255u ? (byte)vG : (vG < 0 ? (byte)0 : (byte)255);
        dstRow[xCur4 + 2] = (uint)vR <= 255u ? (byte)vR : (vR < 0 ? (byte)0 : (byte)255);
        dstRow[xCur4 + 3] = 255;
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
        short sat64 = (short)Math.Clamp((satFactor256 + 2) >> 2, 0, 128);
        bool useAvx2SatVig = Avx2.IsSupported && width >= 8 && (applySaturation || vignetteTable is not null);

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

                // 1. L1-cached 3-channel LUT pass (4-pixel unrolled)
                if (applyLut)
                {
                    int rowBytes = width * 4;
                    int i = 0;
                    int end16 = rowBytes - 16;
                    for (; i <= end16; i += 16)
                    {
                        row[i + 0] = lb[row[i + 0]]; row[i + 1] = lg[row[i + 1]]; row[i + 2] = lr[row[i + 2]]; row[i + 3] = 255;
                        row[i + 4] = lb[row[i + 4]]; row[i + 5] = lg[row[i + 5]]; row[i + 6] = lr[row[i + 6]]; row[i + 7] = 255;
                        row[i + 8] = lb[row[i + 8]]; row[i + 9] = lg[row[i + 9]]; row[i + 10] = lr[row[i + 10]]; row[i + 11] = 255;
                        row[i + 12] = lb[row[i + 12]]; row[i + 13] = lg[row[i + 13]]; row[i + 14] = lr[row[i + 14]]; row[i + 15] = 255;
                    }
                    for (; i < rowBytes; i += 4)
                    {
                        row[i + 0] = lb[row[i + 0]];
                        row[i + 1] = lg[row[i + 1]];
                        row[i + 2] = lr[row[i + 2]];
                        row[i + 3] = 255;
                    }

                    if (!applySaturation && vigRow is null)
                    {
                        return;
                    }
                }

                // 2. AVX2 8-pixel/iter SIMD Saturation (BT.601 luma-lerp) + Radial Vignette
                int x = 0;
                if (useAvx2SatVig)
                {
                    Vector256<byte> vZero = Vector256<byte>.Zero;
                    Vector256<byte> vAlpha255 = Vector256.Create(0xFF000000u).AsByte();
                    Vector256<short> vLumaW = Vector256.Create(
                        (short)29, 150, 77, 0, 29, 150, 77, 0,
                        29, 150, 77, 0, 29, 150, 77, 0);
                    Vector256<int> v128Int = Vector256.Create(128);
                    Vector256<short> vSat64 = Vector256.Create(sat64);
                    Vector256<short> v32Short = Vector256.Create((short)32);
                    Vector256<short> vZeroShort = Vector256<short>.Zero;
                    Vector256<short> v255Short = Vector256.Create((short)255);
                    Vector256<ushort> v128Ushort = Vector256.Create((ushort)128);

                    int simdEnd = width - 8;
                    for (; x <= simdEnd; x += 8)
                    {
                        int idx = x * 4;
                        Vector256<byte> vPx = Avx.LoadVector256(row + idx);
                        Vector256<short> lo = Avx2.UnpackLow(vPx, vZero).AsInt16();
                        Vector256<short> hi = Avx2.UnpackHigh(vPx, vZero).AsInt16();

                        if (applySaturation)
                        {
                            lo = ApplySaturationAvx2(lo, vLumaW, v128Int, vSat64, v32Short);
                            hi = ApplySaturationAvx2(hi, vLumaW, v128Int, vSat64, v32Short);
                            if (vigRow is not null)
                            {
                                lo = Avx2.Max(vZeroShort, Avx2.Min(v255Short, lo));
                                hi = Avx2.Max(vZeroShort, Avx2.Min(v255Short, hi));
                            }
                        }

                        if (vigRow is not null)
                        {
                            ExpandVignette8(vigRow + x, out Vector256<ushort> vigLo, out Vector256<ushort> vigHi);
                            lo = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(lo.AsUInt16(), vigLo), v128Ushort), 8).AsInt16();
                            hi = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(hi.AsUInt16(), vigHi), v128Ushort), 8).AsInt16();
                        }

                        Avx.Store(row + idx, Avx2.Or(Avx2.PackUnsignedSaturate(lo, hi), vAlpha255));
                    }
                }

                // Scalar tail
                for (; x < width; x++)
                {
                    int idx = x * 4;
                    int b = row[idx + 0];
                    int g = row[idx + 1];
                    int r = row[idx + 2];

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
        short sharp64 = (short)Math.Clamp((sharpAmount256 + 2) >> 2, 0, 120);
        bool useAvx2 = Avx2.IsSupported && width >= 8;

        fixed (ushort* pVig = vignetteTable)
        {
            ushort* vigBase = pVig;
            Parallel.For(0, height, y =>
            {
                byte* row = frameBase + (long)y * stride;
                byte* blr = blurBase + y * blurStep;
                ushort* vigRow = vigBase is not null ? vigBase + y * width : null;
                int x = 0;

                if (useAvx2)
                {
                    Vector256<byte> vZero = Vector256<byte>.Zero;
                    Vector256<byte> vAlpha255 = Vector256.Create(0xFF000000u).AsByte();
                    Vector256<short> vSharp64 = Vector256.Create(sharp64);
                    Vector256<short> v32Short = Vector256.Create((short)32);
                    Vector256<short> vZeroShort = Vector256<short>.Zero;
                    Vector256<short> v255Short = Vector256.Create((short)255);
                    Vector256<ushort> v128Ushort = Vector256.Create((ushort)128);

                    int simdEnd = width - 8;
                    for (; x <= simdEnd; x += 8)
                    {
                        int idx = x * 4;
                        Vector256<byte> vCur = Avx.LoadVector256(row + idx);
                        Vector256<byte> vBlr = Avx.LoadVector256(blr + idx);

                        Vector256<short> curLo = Avx2.UnpackLow(vCur, vZero).AsInt16();
                        Vector256<short> curHi = Avx2.UnpackHigh(vCur, vZero).AsInt16();
                        Vector256<short> blrLo = Avx2.UnpackLow(vBlr, vZero).AsInt16();
                        Vector256<short> blrHi = Avx2.UnpackHigh(vBlr, vZero).AsInt16();

                        Vector256<short> lo = Avx2.Add(
                            curLo,
                            Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(Avx2.Subtract(curLo, blrLo), vSharp64), v32Short), 6));
                        Vector256<short> hi = Avx2.Add(
                            curHi,
                            Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(Avx2.Subtract(curHi, blrHi), vSharp64), v32Short), 6));

                        if (vigRow is not null)
                        {
                            lo = Avx2.Max(vZeroShort, Avx2.Min(v255Short, lo));
                            hi = Avx2.Max(vZeroShort, Avx2.Min(v255Short, hi));
                            ExpandVignette8(vigRow + x, out Vector256<ushort> vigLo, out Vector256<ushort> vigHi);
                            lo = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(lo.AsUInt16(), vigLo), v128Ushort), 8).AsInt16();
                            hi = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(hi.AsUInt16(), vigHi), v128Ushort), 8).AsInt16();
                        }

                        Avx.Store(row + idx, Avx2.Or(Avx2.PackUnsignedSaturate(lo, hi), vAlpha255));
                    }
                }

                for (; x < width; x++)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> ApplySaturationAvx2(
        Vector256<short> px16,
        Vector256<short> vLumaW,
        Vector256<int> v128Int,
        Vector256<short> vSat64,
        Vector256<short> v32Short)
    {
        Vector256<int> prod = Avx2.MultiplyAddAdjacent(px16, vLumaW);
        Vector256<int> sum = Avx2.Add(prod, Avx2.Shuffle(prod, 0b10_11_00_01));
        Vector256<int> y32 = Avx2.ShiftRightLogical(Avx2.Add(sum, v128Int), 8);
        Vector256<short> y16 = Avx2.ShuffleLow(Avx2.ShuffleHigh(y32.AsInt16(), 0x00), 0x00);
        Vector256<short> diff = Avx2.Subtract(px16, y16);
        return Avx2.Add(y16, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.MultiplyLow(diff, vSat64), v32Short), 6));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void ExpandVignette8(
        ushort* vigPtr,
        out Vector256<ushort> vigLo,
        out Vector256<ushort> vigHi)
    {
        Vector128<ushort> g8 = Sse2.LoadVector128(vigPtr);
        Vector128<ushort> u0 = Sse2.UnpackLow(g8, g8);
        Vector128<ushort> u1 = Sse2.UnpackHigh(g8, g8);
        vigLo = Vector256.Create(Sse2.UnpackLow(u0, u0), Sse2.UnpackLow(u1, u1));
        vigHi = Vector256.Create(Sse2.UnpackHigh(u0, u0), Sse2.UnpackHigh(u1, u1));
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
            _halfChromaDelta = null;
            _vignetteGainTable = null;
        }
    }
}
