using System.Runtime.InteropServices;

namespace MirrorCamera.Core.Models;

/// <summary>
/// Shared Memory, synchronization event, and DirectShow COM constants shared between
/// MirrorCamera.VirtualCam (.NET producer) and MirrorCameraVCam.dll (64-bit C++ consumer).
/// </summary>
public static class MirrorCamShmConstants
{
    public const string SharedMemoryName = @"Local\MirrorCamera_VideoShm_v1";
    public const string FrameEventName = @"Local\MirrorCamera_FrameEvent_v1";

    public const uint Magic = 0x4D435631u; // 'MCV1' little-endian
    public const uint Version = 1u;

    public const int HeaderBytes = 128;
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;
    public const int BytesPerPixelBgra32 = 4;

    public const int SlotCapacityBytes = MaxWidth * MaxHeight * BytesPerPixelBgra32; // 8,294,400
    public const int Slot0Offset = HeaderBytes;                                      // 128
    public const int Slot1Offset = HeaderBytes + SlotCapacityBytes;                  // 8,294,528
    public const int TotalMappingBytes = HeaderBytes + (2 * SlotCapacityBytes);      // 16,588,928

    public const int StaleHeartbeatTimeoutMs = 1500;

    // Exact 128-byte header field byte offsets
    public const int OffsetMagic = 0;
    public const int OffsetVersion = 4;
    public const int OffsetHeaderBytes = 8;
    public const int OffsetSlotCapacityBytes = 12;
    public const int OffsetSlot0Offset = 16;
    public const int OffsetSlot1Offset = 20;
    public const int OffsetActiveSlot = 24;
    public const int OffsetProducerState = 28;
    public const int OffsetWidth = 32;
    public const int OffsetHeight = 36;
    public const int OffsetStride = 40;
    public const int OffsetPixelFormat = 44;
    public const int OffsetFpsNumerator = 48;
    public const int OffsetFpsDenominator = 52;
    public const int OffsetFrameCounter = 56;
    public const int OffsetTimestamp100ns = 64;
    public const int OffsetHeartbeatTickMs = 72;
    public const int OffsetReaderCount = 80;
    public const int OffsetReserved = 84;

    // Shared memory pixel format codes
    public const uint ShmPixelFormatBgra32 = 1u;
    public const uint ShmPixelFormatRgb24 = 2u;
    public const uint ShmPixelFormatNv12 = 3u;
    public const uint ShmPixelFormatYuy2 = 4u;

    // Producer states
    public const int ProducerStateStopped = 0;
    public const int ProducerStateStreaming = 1;

    // DirectShow Virtual Camera COM registration constants
    public const string FilterClsidString = "{D4E8F1A2-7B3C-4E91-9A5D-6C2F8E1B4099}";
    public static readonly Guid FilterClsid = new("D4E8F1A2-7B3C-4E91-9A5D-6C2F8E1B4099");

    public const string VideoInputDeviceCategoryClsidString = "{860BB310-5D01-11D0-BD3B-00A0C911CE86}";
    public static readonly Guid VideoInputDeviceCategoryClsid = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");

    public const string FilterFriendlyName = "MirrorCamera Virtual Camera";
    public const string FilterDllFileName = "MirrorCameraVCam.dll";
    public const string StagingSubdirectory = @"MirrorCamera\VirtualCam";
}

/// <summary>
/// Binary-exact 128-byte header matching the native C++ MirrorCamShmHeader struct.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = MirrorCamShmConstants.HeaderBytes, Pack = 1)]
public unsafe struct MirrorCamShmHeader
{
    [FieldOffset(MirrorCamShmConstants.OffsetMagic)]
    public uint Magic;

    [FieldOffset(MirrorCamShmConstants.OffsetVersion)]
    public uint Version;

    [FieldOffset(MirrorCamShmConstants.OffsetHeaderBytes)]
    public uint HeaderBytes;

    [FieldOffset(MirrorCamShmConstants.OffsetSlotCapacityBytes)]
    public uint SlotCapacityBytes;

    [FieldOffset(MirrorCamShmConstants.OffsetSlot0Offset)]
    public uint Slot0Offset;

    [FieldOffset(MirrorCamShmConstants.OffsetSlot1Offset)]
    public uint Slot1Offset;

    [FieldOffset(MirrorCamShmConstants.OffsetActiveSlot)]
    public int ActiveSlot;

    [FieldOffset(MirrorCamShmConstants.OffsetProducerState)]
    public int ProducerState;

    [FieldOffset(MirrorCamShmConstants.OffsetWidth)]
    public uint Width;

    [FieldOffset(MirrorCamShmConstants.OffsetHeight)]
    public uint Height;

    [FieldOffset(MirrorCamShmConstants.OffsetStride)]
    public uint Stride;

    [FieldOffset(MirrorCamShmConstants.OffsetPixelFormat)]
    public uint PixelFormat;

    [FieldOffset(MirrorCamShmConstants.OffsetFpsNumerator)]
    public uint FpsNumerator;

    [FieldOffset(MirrorCamShmConstants.OffsetFpsDenominator)]
    public uint FpsDenominator;

    [FieldOffset(MirrorCamShmConstants.OffsetFrameCounter)]
    public ulong FrameCounter;

    [FieldOffset(MirrorCamShmConstants.OffsetTimestamp100ns)]
    public long Timestamp100ns;

    [FieldOffset(MirrorCamShmConstants.OffsetHeartbeatTickMs)]
    public ulong HeartbeatTickMs;

    [FieldOffset(MirrorCamShmConstants.OffsetReaderCount)]
    public int ReaderCount;

    [FieldOffset(MirrorCamShmConstants.OffsetReserved)]
    public fixed byte Reserved[44];
}
