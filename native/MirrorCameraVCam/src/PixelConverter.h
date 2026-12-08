#pragma once

#include <windows.h>
#include <stdint.h>

enum OutputVideoFormat
{
    OutputFormat_NV12 = 0,
    OutputFormat_YUY2 = 1,
    OutputFormat_RGB24 = 2
};

uint32_t CalculateOutputFrameBytes(OutputVideoFormat fmt, int width, int height);

// Converts a top-down source frame (BGRA32 primary, plus RGB24/NV12/YUY2 support)
// to the negotiated DirectShow output format & dimensions (scaling cleanly if src != dst).
// Note: For OutputFormat_RGB24, bottomUp=true flips rows vertically per DirectShow BI_RGB convention.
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
    bool rgbBottomUp);

// Synthesizes a crisp dark-studio Standby Card with animated status indicator bar
// into a scratch BGRA32 buffer (dstWidth * dstHeight * 4 bytes) and converts to dstData.
void RenderStandbyFrame(
    uint8_t* scratchBgra,
    uint8_t* dstData,
    int dstWidth,
    int dstHeight,
    OutputVideoFormat dstFormat,
    bool rgbBottomUp,
    uint64_t tickFrameIndex);
