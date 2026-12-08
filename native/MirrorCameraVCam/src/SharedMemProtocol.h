#pragma once

#include <windows.h>
#include <stdint.h>

// {D4E8F1A2-7B3C-4E91-9A5D-6C2F8E1B4099}
static const GUID CLSID_MirrorCameraVirtualCam = {
    0xD4E8F1A2, 0x7B3C, 0x4E91, { 0x9A, 0x5D, 0x6C, 0x2F, 0x8E, 0x1B, 0x40, 0x99 }
};

static const wchar_t* const kMirrorCamFriendlyName  = L"MirrorCamera Virtual Camera";
static const wchar_t* const kMirrorCamClsidString   = L"{D4E8F1A2-7B3C-4E91-9A5D-6C2F8E1B4099}";
static const wchar_t* const kVideoInputCategoryStr  = L"{860BB310-5D01-11d0-BD3B-00A0C911CE86}";
static const wchar_t* const kMirrorCamShmName       = L"Local\\MirrorCamera_VideoShm_v1";
static const wchar_t* const kMirrorCamEventName     = L"Local\\MirrorCamera_FrameEvent_v1";

static const uint32_t kMirrorCamMagic               = 0x4D435631u; // 'MCV1'
static const uint32_t kMirrorCamVersion             = 1u;
static const uint32_t kMirrorCamHeaderBytes         = 128u;
static const uint32_t kMirrorCamMaxWidth            = 1920u;
static const uint32_t kMirrorCamMaxHeight           = 1080u;
static const uint32_t kMirrorCamSlotCapacityBytes   = 8294400u;    // 1920 * 1080 * 4
static const uint32_t kMirrorCamSlot0Offset         = 128u;
static const uint32_t kMirrorCamSlot1Offset         = 8294528u;    // 128 + 8294400
static const uint32_t kMirrorCamTotalMappingBytes   = 16588928u;   // 128 + 2 * 8294400
static const uint64_t kMirrorCamStaleTimeoutMs      = 1500ull;

enum MirrorCamPixelFormat : uint32_t
{
    MirrorCamPixelFormat_BGRA32 = 1u,
    MirrorCamPixelFormat_RGB24  = 2u,
    MirrorCamPixelFormat_NV12   = 3u,
    MirrorCamPixelFormat_YUY2   = 4u
};

enum MirrorCamProducerState : int32_t
{
    MirrorCamProducerState_Stopped   = 0,
    MirrorCamProducerState_Streaming = 1
};

#pragma pack(push, 1)
struct MirrorCamShmHeader
{
    uint32_t Magic;                  // Offset 0:   0x4D435631 ('MCV1')
    uint32_t Version;                // Offset 4:   1
    uint32_t HeaderBytes;            // Offset 8:   128
    uint32_t SlotCapacityBytes;      // Offset 12:  8294400
    uint32_t Slot0Offset;            // Offset 16:  128
    uint32_t Slot1Offset;            // Offset 20:  8294528
    volatile LONG ActiveSlot;        // Offset 24:  0 or 1
    volatile LONG ProducerState;     // Offset 28:  0 = Stopped, 1 = Streaming
    uint32_t Width;                  // Offset 32:  Active frame width (<= 1920)
    uint32_t Height;                 // Offset 36:  Active frame height (<= 1080)
    uint32_t Stride;                 // Offset 40:  Bytes per row
    uint32_t PixelFormat;            // Offset 44:  1=BGRA32, 2=RGB24, 3=NV12, 4=YUY2
    uint32_t FpsNumerator;           // Offset 48:  e.g. 30
    uint32_t FpsDenominator;         // Offset 52:  e.g. 1
    volatile uint64_t FrameCounter;  // Offset 56:  Monotonic frame index
    volatile int64_t  Timestamp100ns;// Offset 64:  100ns timestamp
    volatile uint64_t HeartbeatTickMs;// Offset 72: GetTickCount64() ms
    volatile LONG     ReaderCount;   // Offset 80:  Active consumer streams
    uint8_t  Reserved[44];           // Offset 84..127
};
#pragma pack(pop)

static_assert(sizeof(MirrorCamShmHeader) == 128, "MirrorCamShmHeader must be exactly 128 bytes");
