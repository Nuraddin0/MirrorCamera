using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;

namespace MirrorCamera.VirtualCam;

/// <summary>
/// Publishes clean processed top-down BGRA32 video frames into the double-buffered lock-free
/// shared memory section (<see cref="MirrorCamShmConstants.SharedMemoryName"/>) consumed by
/// the 64-bit DirectShow filter (<c>MirrorCameraVCam.dll</c>).
/// </summary>
public sealed unsafe class VirtualCameraPublisher : IVirtualCameraPublisher
{
    private readonly object _syncRoot = new();
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private EventWaitHandle? _frameEvent;
    private byte* _basePtr;
    private MirrorCamShmHeader* _headerPtr;
    private int _configuredFps = 30;
    private volatile bool _isPublishing;
    private bool _disposed;

    public bool IsPublishing => _isPublishing;

    public int ActiveConsumerCount
    {
        get
        {
            lock (_syncRoot)
            {
                if (_headerPtr == null || _disposed)
                {
                    return 0;
                }

                int count = Volatile.Read(ref _headerPtr->ReaderCount);
                return count < 0 ? 0 : count;
            }
        }
    }

    public void StartPublishing(int width, int height, int fps)
    {
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int clampedW = ClampEvenDimension(width, 16, MirrorCamShmConstants.MaxWidth, 1280);
            int clampedH = ClampEvenDimension(height, 16, MirrorCamShmConstants.MaxHeight, 720);
            int clampedFps = fps is >= 1 and <= 120 ? fps : 30;
            _configuredFps = clampedFps;

            EnsureSharedMemoryInitialized(clampedW, clampedH, clampedFps);
            _isPublishing = true;
        }
    }

    public void PublishFrame(in VideoFrameBuffer cleanProcessedBgraFrame)
    {
        if (!cleanProcessedBgraFrame.IsValid)
        {
            return;
        }

        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            if (!_isPublishing || _basePtr == null || _headerPtr == null)
            {
                EnsureSharedMemoryInitialized(
                    ClampEvenDimension(cleanProcessedBgraFrame.Width, 16, MirrorCamShmConstants.MaxWidth, 1280),
                    ClampEvenDimension(cleanProcessedBgraFrame.Height, 16, MirrorCamShmConstants.MaxHeight, 720),
                    _configuredFps);
                _isPublishing = true;
            }

            if (_basePtr == null || _headerPtr == null)
            {
                return;
            }

            int srcW = cleanProcessedBgraFrame.Width;
            int srcH = cleanProcessedBgraFrame.Height;
            int srcStride = cleanProcessedBgraFrame.Stride;
            byte* srcPtr = (byte*)cleanProcessedBgraFrame.Data;

            if (srcW < 16 || srcH < 16 || srcPtr == null)
            {
                return;
            }

            // Fit into MaxWidth x MaxHeight (even dimensions) if an upstream camera exceeds 1080p
            int dstW = srcW;
            int dstH = srcH;
            if (dstW > MirrorCamShmConstants.MaxWidth || dstH > MirrorCamShmConstants.MaxHeight)
            {
                double scale = Math.Min(
                    (double)MirrorCamShmConstants.MaxWidth / dstW,
                    (double)MirrorCamShmConstants.MaxHeight / dstH);
                dstW = Math.Max(16, (int)Math.Round(dstW * scale));
                dstH = Math.Max(16, (int)Math.Round(dstH * scale));
            }

            dstW &= ~1;
            dstH &= ~1;
            if (dstW < 16 || dstH < 16)
            {
                return;
            }

            int dstStride = dstW * MirrorCamShmConstants.BytesPerPixelBgra32;
            long dstTotalBytes = (long)dstStride * dstH;
            if (dstTotalBytes <= 0 || dstTotalBytes > MirrorCamShmConstants.SlotCapacityBytes)
            {
                return;
            }

            int currentSlot = Volatile.Read(ref _headerPtr->ActiveSlot);
            int nextSlot = currentSlot == 0 ? 1 : 0;
            uint slotOffset = nextSlot == 1
                ? (uint)MirrorCamShmConstants.Slot1Offset
                : (uint)MirrorCamShmConstants.Slot0Offset;

            byte* dstPtr = _basePtr + slotOffset;

            if (srcW == dstW && srcH == dstH)
            {
                if (srcStride == dstStride)
                {
                    Buffer.MemoryCopy(srcPtr, dstPtr, MirrorCamShmConstants.SlotCapacityBytes, dstTotalBytes);
                }
                else
                {
                    for (int y = 0; y < dstH; y++)
                    {
                        Buffer.MemoryCopy(
                            srcPtr + ((long)y * srcStride),
                            dstPtr + ((long)y * dstStride),
                            dstStride,
                            dstStride);
                    }
                }
            }
            else
            {
                // Nearest-neighbor BGRA32 downscale for >1080p inputs
                for (int y = 0; y < dstH; y++)
                {
                    int sy = (int)(((long)y * srcH) / dstH);
                    uint* srcRow = (uint*)(srcPtr + ((long)sy * srcStride));
                    uint* dstRow = (uint*)(dstPtr + ((long)y * dstStride));
                    for (int x = 0; x < dstW; x++)
                    {
                        int sx = (int)(((long)x * srcW) / dstW);
                        dstRow[x] = srcRow[sx];
                    }
                }
            }

            long rawTicks = cleanProcessedBgraFrame.TimestampTicks > 0
                ? cleanProcessedBgraFrame.TimestampTicks
                : Stopwatch.GetTimestamp();
            long timestamp100ns = (long)((double)rawTicks * 10_000_000.0 / Stopwatch.Frequency);

            _headerPtr->Width = (uint)dstW;
            _headerPtr->Height = (uint)dstH;
            _headerPtr->Stride = (uint)dstStride;
            _headerPtr->PixelFormat = MirrorCamShmConstants.ShmPixelFormatBgra32;
            _headerPtr->FpsNumerator = (uint)_configuredFps;
            _headerPtr->FpsDenominator = 1u;

            ulong nextCounter = Volatile.Read(ref _headerPtr->FrameCounter) + 1UL;
            Volatile.Write(ref _headerPtr->Timestamp100ns, timestamp100ns);
            Volatile.Write(ref _headerPtr->HeartbeatTickMs, (ulong)Environment.TickCount64);
            Volatile.Write(ref _headerPtr->FrameCounter, nextCounter);

            Interlocked.Exchange(ref _headerPtr->ActiveSlot, nextSlot);
            Interlocked.Exchange(ref _headerPtr->ProducerState, MirrorCamShmConstants.ProducerStateStreaming);

            _frameEvent?.Set();
        }
    }

    public void StopPublishing()
    {
        lock (_syncRoot)
        {
            _isPublishing = false;
            if (_headerPtr != null)
            {
                Interlocked.Exchange(ref _headerPtr->ProducerState, MirrorCamShmConstants.ProducerStateStopped);
            }

            try
            {
                _frameEvent?.Reset();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            _isPublishing = false;
            _disposed = true;

            if (_headerPtr != null)
            {
                Interlocked.Exchange(ref _headerPtr->ProducerState, MirrorCamShmConstants.ProducerStateStopped);
            }

            ReleaseResourcesCore();
        }
    }

    private void EnsureSharedMemoryInitialized(int width, int height, int fps)
    {
        if (_mmf == null || _accessor == null || _basePtr == null || _headerPtr == null)
        {
            ReleaseResourcesCore();

            _mmf = MemoryMappedFile.CreateOrOpen(
                MirrorCamShmConstants.SharedMemoryName,
                MirrorCamShmConstants.TotalMappingBytes,
                MemoryMappedFileAccess.ReadWrite);

            _accessor = _mmf.CreateViewAccessor(
                0,
                MirrorCamShmConstants.TotalMappingBytes,
                MemoryMappedFileAccess.ReadWrite);

            byte* ptr = null;
            _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            _basePtr = ptr;
            _headerPtr = (MirrorCamShmHeader*)ptr;

            _frameEvent = new EventWaitHandle(
                initialState: false,
                mode: EventResetMode.ManualReset,
                name: MirrorCamShmConstants.FrameEventName);
        }

        // Preserve ReaderCount & FrameCounter if an existing consumer (Zoom/Teams/OBS) already attached
        bool wasInitialized = _headerPtr->Magic == MirrorCamShmConstants.Magic
                              && _headerPtr->Version == MirrorCamShmConstants.Version;
        int existingReaders = wasInitialized ? Volatile.Read(ref _headerPtr->ReaderCount) : 0;
        ulong existingCounter = wasInitialized ? Volatile.Read(ref _headerPtr->FrameCounter) : 0UL;
        int existingSlot = wasInitialized ? Volatile.Read(ref _headerPtr->ActiveSlot) : 0;

        if (!wasInitialized)
        {
            new Span<byte>(_basePtr, MirrorCamShmConstants.HeaderBytes).Clear();
        }

        _headerPtr->Magic = MirrorCamShmConstants.Magic;
        _headerPtr->Version = MirrorCamShmConstants.Version;
        _headerPtr->HeaderBytes = MirrorCamShmConstants.HeaderBytes;
        _headerPtr->SlotCapacityBytes = MirrorCamShmConstants.SlotCapacityBytes;
        _headerPtr->Slot0Offset = MirrorCamShmConstants.Slot0Offset;
        _headerPtr->Slot1Offset = MirrorCamShmConstants.Slot1Offset;
        _headerPtr->Width = (uint)width;
        _headerPtr->Height = (uint)height;
        _headerPtr->Stride = (uint)(width * MirrorCamShmConstants.BytesPerPixelBgra32);
        _headerPtr->PixelFormat = MirrorCamShmConstants.ShmPixelFormatBgra32;
        _headerPtr->FpsNumerator = (uint)fps;
        _headerPtr->FpsDenominator = 1u;

        Volatile.Write(ref _headerPtr->FrameCounter, existingCounter);
        Volatile.Write(ref _headerPtr->HeartbeatTickMs, (ulong)Environment.TickCount64);
        Interlocked.Exchange(ref _headerPtr->ActiveSlot, existingSlot == 1 ? 1 : 0);
        if (existingReaders > 0)
        {
            Interlocked.Exchange(ref _headerPtr->ReaderCount, existingReaders);
        }

        Interlocked.Exchange(ref _headerPtr->ProducerState, MirrorCamShmConstants.ProducerStateStreaming);
    }

    private void ReleaseResourcesCore()
    {
        if (_accessor != null && _basePtr != null)
        {
            try
            {
                _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            }
            catch
            {
            }
        }

        _basePtr = null;
        _headerPtr = null;

        _accessor?.Dispose();
        _accessor = null;

        _mmf?.Dispose();
        _mmf = null;

        _frameEvent?.Dispose();
        _frameEvent = null;
    }

    private static int ClampEvenDimension(int value, int min, int max, int fallback)
    {
        if (value <= 0)
        {
            return fallback;
        }

        int clamped = Math.Clamp(value, min, max) & ~1;
        return clamped < min ? min : clamped;
    }
}
