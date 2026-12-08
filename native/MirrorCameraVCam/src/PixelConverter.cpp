#include "PixelConverter.h"
#include "SharedMemProtocol.h"
#include <string.h>

static inline uint8_t ClampByte(int v)
{
    return (v < 0) ? 0u : ((v > 255) ? 255u : (uint8_t)v);
}

static inline uint8_t RgbToY(int r, int g, int b)
{
    return (uint8_t)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
}

static inline uint8_t RgbToU(int r, int g, int b)
{
    return (uint8_t)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
}

static inline uint8_t RgbToV(int r, int g, int b)
{
    return (uint8_t)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
}

static inline void YuvToBgr(int y, int u, int v, uint8_t& b, uint8_t& g, uint8_t& r)
{
    int c = y - 16;
    if (c < 0) c = 0;
    int d = u - 128;
    int e = v - 128;
    r = ClampByte((298 * c + 409 * e + 128) >> 8);
    g = ClampByte((298 * c - 100 * d - 208 * e + 128) >> 8);
    b = ClampByte((298 * c + 516 * d + 128) >> 8);
}

uint32_t CalculateOutputFrameBytes(OutputVideoFormat fmt, int width, int height)
{
    if (width <= 0 || height <= 0) return 0;
    switch (fmt)
    {
        case OutputFormat_NV12:  return (uint32_t)(width * height * 3 / 2);
        case OutputFormat_YUY2:  return (uint32_t)(width * height * 2);
        case OutputFormat_RGB24: return (uint32_t)(width * height * 3);
        default:                 return 0;
    }
}

static inline void SampleSourceBgr(
    const uint8_t* srcData,
    int srcW,
    int srcH,
    int srcStride,
    uint32_t srcFmt,
    int sx,
    int sy,
    uint8_t& outB,
    uint8_t& outG,
    uint8_t& outR)
{
    if (srcFmt == MirrorCamPixelFormat_BGRA32)
    {
        const uint8_t* p = srcData + (size_t)sy * srcStride + (size_t)sx * 4;
        outB = p[0];
        outG = p[1];
        outR = p[2];
    }
    else if (srcFmt == MirrorCamPixelFormat_RGB24)
    {
        const uint8_t* p = srcData + (size_t)sy * srcStride + (size_t)sx * 3;
        outB = p[0];
        outG = p[1];
        outR = p[2];
    }
    else if (srcFmt == MirrorCamPixelFormat_YUY2)
    {
        int pairX = sx & ~1;
        const uint8_t* p = srcData + (size_t)sy * srcStride + (size_t)pairX * 2;
        int y = (sx & 1) ? p[2] : p[0];
        int u = p[1];
        int v = p[3];
        YuvToBgr(y, u, v, outB, outG, outR);
    }
    else if (srcFmt == MirrorCamPixelFormat_NV12)
    {
        int stride = (srcStride >= srcW) ? srcStride : srcW;
        const uint8_t* yPlane = srcData + (size_t)sy * stride;
        const uint8_t* uvPlane = srcData + (size_t)srcH * stride + (size_t)(sy / 2) * stride;
        int y = yPlane[sx];
        int uvIdx = sx & ~1;
        int u = uvPlane[uvIdx];
        int v = uvPlane[uvIdx + 1];
        YuvToBgr(y, u, v, outB, outG, outR);
    }
    else
    {
        outB = 0; outG = 0; outR = 0;
    }
}

static void ConvertBgra1To1ToNV12(const uint8_t* srcBgra, int srcStride, uint8_t* dstNv12, int w, int h)
{
    uint8_t* yPlane = dstNv12;
    uint8_t* uvPlane = dstNv12 + (size_t)w * h;

    for (int y = 0; y < h; y += 2)
    {
        const uint8_t* row0 = srcBgra + (size_t)y * srcStride;
        const uint8_t* row1 = srcBgra + (size_t)(y + 1 < h ? y + 1 : y) * srcStride;
        uint8_t* dstY0 = yPlane + (size_t)y * w;
        uint8_t* dstY1 = (y + 1 < h) ? (yPlane + (size_t)(y + 1) * w) : nullptr;
        uint8_t* dstUV = uvPlane + (size_t)(y / 2) * w;

        for (int x = 0; x < w; x += 2)
        {
            int x1 = (x + 1 < w) ? (x + 1) : x;
            const uint8_t* p00 = row0 + x * 4;
            const uint8_t* p01 = row0 + x1 * 4;
            const uint8_t* p10 = row1 + x * 4;
            const uint8_t* p11 = row1 + x1 * 4;

            int b00 = p00[0], g00 = p00[1], r00 = p00[2];
            int b01 = p01[0], g01 = p01[1], r01 = p01[2];
            int b10 = p10[0], g10 = p10[1], r10 = p10[2];
            int b11 = p11[0], g11 = p11[1], r11 = p11[2];

            dstY0[x] = RgbToY(r00, g00, b00);
            if (x + 1 < w) dstY0[x + 1] = RgbToY(r01, g01, b01);
            if (dstY1)
            {
                dstY1[x] = RgbToY(r10, g10, b10);
                if (x + 1 < w) dstY1[x + 1] = RgbToY(r11, g11, b11);
            }

            int rAvg = (r00 + r01 + r10 + r11 + 2) >> 2;
            int gAvg = (g00 + g01 + g10 + g11 + 2) >> 2;
            int bAvg = (b00 + b01 + b10 + b11 + 2) >> 2;
            dstUV[x] = RgbToU(rAvg, gAvg, bAvg);
            if (x + 1 < w) dstUV[x + 1] = RgbToV(rAvg, gAvg, bAvg);
        }
    }
}

static void ConvertBgra1To1ToYUY2(const uint8_t* srcBgra, int srcStride, uint8_t* dstYuy2, int w, int h)
{
    int dstStride = w * 2;
    for (int y = 0; y < h; ++y)
    {
        const uint8_t* row = srcBgra + (size_t)y * srcStride;
        uint8_t* dst = dstYuy2 + (size_t)y * dstStride;
        for (int x = 0; x < w; x += 2)
        {
            int x1 = (x + 1 < w) ? (x + 1) : x;
            const uint8_t* p0 = row + x * 4;
            const uint8_t* p1 = row + x1 * 4;
            int b0 = p0[0], g0 = p0[1], r0 = p0[2];
            int b1 = p1[0], g1 = p1[1], r1 = p1[2];
            int rAvg = (r0 + r1 + 1) >> 1;
            int gAvg = (g0 + g1 + 1) >> 1;
            int bAvg = (b0 + b1 + 1) >> 1;

            dst[x * 2 + 0] = RgbToY(r0, g0, b0);
            dst[x * 2 + 1] = RgbToU(rAvg, gAvg, bAvg);
            dst[x * 2 + 2] = RgbToY(r1, g1, b1);
            dst[x * 2 + 3] = RgbToV(rAvg, gAvg, bAvg);
        }
    }
}

static void ConvertBgra1To1ToRGB24(const uint8_t* srcBgra, int srcStride, uint8_t* dstRgb24, int w, int h, bool bottomUp)
{
    int dstStride = w * 3;
    for (int y = 0; y < h; ++y)
    {
        int dstY = bottomUp ? (h - 1 - y) : y;
        const uint8_t* row = srcBgra + (size_t)y * srcStride;
        uint8_t* dst = dstRgb24 + (size_t)dstY * dstStride;
        for (int x = 0; x < w; ++x)
        {
            dst[x * 3 + 0] = row[x * 4 + 0]; // B
            dst[x * 3 + 1] = row[x * 4 + 1]; // G
            dst[x * 3 + 2] = row[x * 4 + 2]; // R
        }
    }
}

void ConvertFrameToOutput(
    const uint8_t* srcData,
    int srcWidth,
    int srcHeight,
    int srcStride,
    uint32_t srcPixelFormat,
    uint8_t* dstData,
    int dstWidth,
    int dstHeight,
    OutputVideoFormat dstFormat,
    bool rgbBottomUp)
{
    if (!srcData || !dstData || srcWidth <= 0 || srcHeight <= 0 || dstWidth <= 0 || dstHeight <= 0)
        return;

    // Fast unscaled 1:1 path for primary BGRA32 producer format
    if (srcPixelFormat == MirrorCamPixelFormat_BGRA32 && srcWidth == dstWidth && srcHeight == dstHeight)
    {
        if (dstFormat == OutputFormat_NV12)
        {
            ConvertBgra1To1ToNV12(srcData, srcStride, dstData, dstWidth, dstHeight);
            return;
        }
        if (dstFormat == OutputFormat_YUY2)
        {
            ConvertBgra1To1ToYUY2(srcData, srcStride, dstData, dstWidth, dstHeight);
            return;
        }
        if (dstFormat == OutputFormat_RGB24)
        {
            ConvertBgra1To1ToRGB24(srcData, srcStride, dstData, dstWidth, dstHeight, rgbBottomUp);
            return;
        }
    }

    // General scaled + multi-format conversion path
    if (dstFormat == OutputFormat_NV12)
    {
        uint8_t* yPlane = dstData;
        uint8_t* uvPlane = dstData + (size_t)dstWidth * dstHeight;

        for (int dy = 0; dy < dstHeight; dy += 2)
        {
            int sy0 = (int)(((int64_t)dy * srcHeight) / dstHeight);
            int sy1 = (int)(((int64_t)(dy + 1 < dstHeight ? dy + 1 : dy) * srcHeight) / dstHeight);
            uint8_t* dstY0 = yPlane + (size_t)dy * dstWidth;
            uint8_t* dstY1 = (dy + 1 < dstHeight) ? (yPlane + (size_t)(dy + 1) * dstWidth) : nullptr;
            uint8_t* dstUV = uvPlane + (size_t)(dy / 2) * dstWidth;

            for (int dx = 0; dx < dstWidth; dx += 2)
            {
                int sx0 = (int)(((int64_t)dx * srcWidth) / dstWidth);
                int sx1 = (int)(((int64_t)(dx + 1 < dstWidth ? dx + 1 : dx) * srcWidth) / dstWidth);

                uint8_t b00, g00, r00, b01, g01, r01, b10, g10, r10, b11, g11, r11;
                SampleSourceBgr(srcData, srcWidth, srcHeight, srcStride, srcPixelFormat, sx0, sy0, b00, g00, r00);
                SampleSourceBgr(srcData, srcWidth, srcHeight, srcStride, srcPixelFormat, sx1, sy0, b01, g01, r01);
                SampleSourceBgr(srcData, srcWidth, srcHeight, srcStride, srcPixelFormat, sx0, sy1, b10, g10, r10);
                SampleSourceBgr(srcData, srcWidth, srcHeight, srcStride, srcPixelFormat, sx1, sy1, b11, g11, r11);

                dstY0[dx] = RgbToY(r00, g00, b00);
                if (dx + 1 < dstWidth) dstY0[dx + 1] = RgbToY(r01, g01, b01);
                if (dstY1)
                {
                    dstY1[dx] = RgbToY(r10, g10, b10);
                    if (dx + 1 < dstWidth) dstY1[dx + 1] = RgbToY(r11, g11, b11);
                }

                int rAvg = ((int)r00 + r01 + r10 + r11 + 2) >> 2;
                int gAvg = ((int)g00 + g01 + g10 + g11 + 2) >> 2;
                int bAvg = ((int)b00 + b01 + b10 + b11 + 2) >> 2;
                dstUV[dx] = RgbToU(rAvg, gAvg, bAvg);
                if (dx + 1 < dstWidth) dstUV[dx + 1] = RgbToV(rAvg, gAvg, bAvg);
            }
        }
    }
    else if (dstFormat == OutputFormat_YUY2)
    {
        int dstStride = dstWidth * 2;
        for (int dy = 0; dy < dstHeight; ++dy)
        {
            int sy = (int)(((int64_t)dy * srcHeight) / dstHeight);
            uint8_t* dst = dstData + (size_t)dy * dstStride;
            for (int dx = 0; dx < dstWidth; dx += 2)
            {
                int sx0 = (int)(((int64_t)dx * srcWidth) / dstWidth);
                int sx1 = (int)(((int64_t)(dx + 1 < dstWidth ? dx + 1 : dx) * srcWidth) / dstWidth);
                uint8_t b0, g0, r0, b1, g1, r1;
                SampleSourceBgr(srcData, srcWidth, srcHeight, srcStride, srcPixelFormat, sx0, sy, b0, g0, r0);
                SampleSourceBgr(srcData, srcWidth, srcHeight, srcStride, srcPixelFormat, sx1, sy, b1, g1, r1);
                int rAvg = ((int)r0 + r1 + 1) >> 1;
                int gAvg = ((int)g0 + g1 + 1) >> 1;
                int bAvg = ((int)b0 + b1 + 1) >> 1;

                dst[dx * 2 + 0] = RgbToY(r0, g0, b0);
                dst[dx * 2 + 1] = RgbToU(rAvg, gAvg, bAvg);
                dst[dx * 2 + 2] = RgbToY(r1, g1, b1);
                dst[dx * 2 + 3] = RgbToV(rAvg, gAvg, bAvg);
            }
        }
    }
    else if (dstFormat == OutputFormat_RGB24)
    {
        int dstStride = dstWidth * 3;
        for (int dy = 0; dy < dstHeight; ++dy)
        {
            int sy = (int)(((int64_t)dy * srcHeight) / dstHeight);
            int outRow = rgbBottomUp ? (dstHeight - 1 - dy) : dy;
            uint8_t* dst = dstData + (size_t)outRow * dstStride;
            for (int dx = 0; dx < dstWidth; ++dx)
            {
                int sx = (int)(((int64_t)dx * srcWidth) / dstWidth);
                uint8_t b, g, r;
                SampleSourceBgr(srcData, srcWidth, srcHeight, srcStride, srcPixelFormat, sx, sy, b, g, r);
                dst[dx * 3 + 0] = b;
                dst[dx * 3 + 1] = g;
                dst[dx * 3 + 2] = r;
            }
        }
    }
}

// Minimal crisp 5x7 uppercase bitmap font for standby card title & status text
struct Glyph5x7 { char ch; uint8_t rows[7]; };
static const Glyph5x7 kStandbyFont[] = {
    { ' ', { 0x00,0x00,0x00,0x00,0x00,0x00,0x00 } },
    { '-', { 0x00,0x00,0x00,0x1F,0x00,0x00,0x00 } },
    { '.', { 0x00,0x00,0x00,0x00,0x00,0x0C,0x0C } },
    { 'A', { 0x0E,0x11,0x11,0x1F,0x11,0x11,0x11 } },
    { 'B', { 0x1E,0x11,0x11,0x1E,0x11,0x11,0x1E } },
    { 'C', { 0x0E,0x11,0x10,0x10,0x10,0x11,0x0E } },
    { 'D', { 0x1C,0x12,0x11,0x11,0x11,0x12,0x1C } },
    { 'E', { 0x1F,0x10,0x10,0x1E,0x10,0x10,0x1F } },
    { 'F', { 0x1F,0x10,0x10,0x1E,0x10,0x10,0x10 } },
    { 'G', { 0x0E,0x11,0x10,0x17,0x11,0x11,0x0F } },
    { 'I', { 0x0E,0x04,0x04,0x04,0x04,0x04,0x0E } },
    { 'L', { 0x10,0x10,0x10,0x10,0x10,0x10,0x1F } },
    { 'M', { 0x11,0x1B,0x15,0x15,0x11,0x11,0x11 } },
    { 'N', { 0x11,0x19,0x15,0x13,0x11,0x11,0x11 } },
    { 'O', { 0x0E,0x11,0x11,0x11,0x11,0x11,0x0E } },
    { 'P', { 0x1E,0x11,0x11,0x1E,0x10,0x10,0x10 } },
    { 'R', { 0x1E,0x11,0x11,0x1E,0x14,0x12,0x11 } },
    { 'S', { 0x0F,0x10,0x10,0x0E,0x01,0x01,0x1E } },
    { 'T', { 0x1F,0x04,0x04,0x04,0x04,0x04,0x04 } },
    { 'U', { 0x11,0x11,0x11,0x11,0x11,0x11,0x0E } },
    { 'V', { 0x11,0x11,0x11,0x11,0x11,0x0A,0x04 } },
    { 'W', { 0x11,0x11,0x11,0x15,0x15,0x1B,0x11 } },
    { 'Y', { 0x11,0x11,0x0A,0x04,0x04,0x04,0x04 } }
};

static const uint8_t* LookupGlyph(char c)
{
    for (size_t i = 0; i < sizeof(kStandbyFont) / sizeof(kStandbyFont[0]); ++i)
    {
        if (kStandbyFont[i].ch == c) return kStandbyFont[i].rows;
    }
    return kStandbyFont[0].rows;
}

static void DrawRectBgra(uint8_t* buf, int w, int h, int x0, int y0, int rw, int rh, uint8_t b, uint8_t g, uint8_t r)
{
    int x1 = x0 + rw;
    int y1 = y0 + rh;
    if (x0 < 0) x0 = 0;
    if (y0 < 0) y0 = 0;
    if (x1 > w) x1 = w;
    if (y1 > h) y1 = h;
    for (int y = y0; y < y1; ++y)
    {
        uint8_t* row = buf + (size_t)y * w * 4;
        for (int x = x0; x < x1; ++x)
        {
            row[x * 4 + 0] = b;
            row[x * 4 + 1] = g;
            row[x * 4 + 2] = r;
            row[x * 4 + 3] = 255;
        }
    }
}

static void DrawCenteredTextBgra(
    uint8_t* buf, int w, int h, const char* text, int centerY, int scale, uint8_t b, uint8_t g, uint8_t r)
{
    int len = (int)strlen(text);
    if (len <= 0 || scale <= 0) return;
    int charAdvance = 6 * scale;
    int totalW = len * charAdvance - scale;
    int startX = (w - totalW) / 2;
    int startY = centerY - (7 * scale) / 2;

    for (int i = 0; i < len; ++i)
    {
        const uint8_t* rows = LookupGlyph(text[i]);
        int gx = startX + i * charAdvance;
        for (int ry = 0; ry < 7; ++ry)
        {
            uint8_t mask = rows[ry];
            for (int rx = 0; rx < 5; ++rx)
            {
                if (mask & (1u << (4 - rx)))
                {
                    DrawRectBgra(buf, w, h, gx + rx * scale, startY + ry * scale, scale, scale, b, g, r);
                }
            }
        }
    }
}

void RenderStandbyFrame(
    uint8_t* scratchBgra,
    uint8_t* dstData,
    int dstWidth,
    int dstHeight,
    OutputVideoFormat dstFormat,
    bool rgbBottomUp,
    uint64_t tickFrameIndex)
{
    if (!scratchBgra || !dstData || dstWidth <= 0 || dstHeight <= 0) return;

    // 1. Dark studio vertical slate gradient (#0B0F19 -> #141E30)
    for (int y = 0; y < dstHeight; ++y)
    {
        uint8_t r = (uint8_t)(11 + (9 * y) / dstHeight);
        uint8_t g = (uint8_t)(15 + (15 * y) / dstHeight);
        uint8_t b = (uint8_t)(25 + (23 * y) / dstHeight);
        uint8_t* row = scratchBgra + (size_t)y * dstWidth * 4;
        for (int x = 0; x < dstWidth; ++x)
        {
            row[x * 4 + 0] = b;
            row[x * 4 + 1] = g;
            row[x * 4 + 2] = r;
            row[x * 4 + 3] = 255;
        }
    }

    // 2. Central studio card panel (#182235 with #2B3B59 border)
    int cardW = (dstWidth * 56) / 100;
    int cardH = (dstHeight * 42) / 100;
    if (cardW < 260) cardW = (dstWidth > 260) ? 260 : dstWidth - 16;
    if (cardH < 140) cardH = (dstHeight > 140) ? 140 : dstHeight - 16;
    int cardX = (dstWidth - cardW) / 2;
    int cardY = (dstHeight - cardH) / 2;

    DrawRectBgra(scratchBgra, dstWidth, dstHeight, cardX - 2, cardY - 2, cardW + 4, cardH + 4, 89, 59, 43);
    DrawRectBgra(scratchBgra, dstWidth, dstHeight, cardX, cardY, cardW, cardH, 53, 34, 24);

    // 3. Camera icon badge above title
    int iconW = (dstHeight >= 720) ? 44 : 28;
    int iconH = (dstHeight >= 720) ? 30 : 20;
    int iconX = (dstWidth - iconW - iconH / 2) / 2;
    int iconY = cardY + cardH / 5;
    DrawRectBgra(scratchBgra, dstWidth, dstHeight, iconX, iconY, iconW, iconH, 255, 140, 79); // #4F8CFF
    DrawRectBgra(scratchBgra, dstWidth, dstHeight, iconX + iconW + 3, iconY + iconH / 4, iconH / 2, iconH / 2, 185, 129, 16);

    // 4. Title & Standby Status Text
    int titleScale = (dstHeight >= 1000) ? 4 : ((dstHeight >= 600) ? 3 : 2);
    int subScale   = (dstHeight >= 1000) ? 2 : ((dstHeight >= 600) ? 2 : 1);
    DrawCenteredTextBgra(
        scratchBgra, dstWidth, dstHeight,
        "MIRRORCAMERA VIRTUAL CAM",
        cardY + (cardH * 52) / 100,
        titleScale,
        248, 242, 236);

    DrawCenteredTextBgra(
        scratchBgra, dstWidth, dstHeight,
        "STANDBY - START STUDIO APP",
        cardY + (cardH * 72) / 100,
        subScale,
        195, 165, 145);

    // 5. Animated pulsing studio indicator bar at bottom of card
    int barTrackW = (cardW * 65) / 100;
    int barTrackH = (dstHeight >= 720) ? 6 : 4;
    int barTrackX = (dstWidth - barTrackW) / 2;
    int barTrackY = cardY + (cardH * 87) / 100;
    DrawRectBgra(scratchBgra, dstWidth, dstHeight, barTrackX, barTrackY, barTrackW, barTrackH, 72, 48, 34);

    int pillW = barTrackW / 3;
    int travel = barTrackW - pillW;
    uint64_t cycle = tickFrameIndex % 90ull; // 3-second smooth bounce at 30fps
    uint64_t pos = (cycle < 45ull) ? cycle : (90ull - cycle);
    int pillX = barTrackX + (travel > 0 ? (int)((pos * (uint64_t)travel) / 45ull) : 0);
    DrawRectBgra(scratchBgra, dstWidth, dstHeight, pillX, barTrackY, pillW, barTrackH, 255, 140, 79); // #4F8CFF

    ConvertFrameToOutput(
        scratchBgra, dstWidth, dstHeight, dstWidth * 4, MirrorCamPixelFormat_BGRA32,
        dstData, dstWidth, dstHeight, dstFormat, rgbBottomUp);
}
