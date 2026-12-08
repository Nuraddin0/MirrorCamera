using System.Runtime.InteropServices;
using MirrorCamera.Core.Models;

namespace MirrorCamera.VideoEngine.Internal;

/// <summary>
/// Reusable pinned top-down BGRA32 pixel buffer with zero per-frame allocations in steady state.
/// </summary>
internal sealed class PinnedFrameBuffer : IDisposable
{
    private byte[]? _array;
    private GCHandle _handle;
    private IntPtr _pointer;
    private int _width;
    private int _height;
    private int _stride;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;
    public int Stride => _stride;
    public int ByteLength => _stride * _height;
    public IntPtr Data => _pointer;
    public byte[]? RawArray => _array;

    public VideoFrameBuffer EnsureCapacity(int width, int height, long timestampTicks = 0, long frameIndex = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        int requiredStride = width * 4;
        int requiredBytes = requiredStride * height;

        if (_array is null || _array.Length < requiredBytes || _width != width || _height != height)
        {
            ReleasePinnedArray();
            _array = GC.AllocateArray<byte>(requiredBytes, pinned: true);
            _handle = GCHandle.Alloc(_array, GCHandleType.Pinned);
            _pointer = _handle.AddrOfPinnedObject();
            _width = width;
            _height = height;
            _stride = requiredStride;
        }

        return new VideoFrameBuffer
        {
            Data = _pointer,
            Width = _width,
            Height = _height,
            Stride = _stride,
            Format = PixelFormatType.Bgra32,
            TimestampTicks = timestampTicks,
            FrameIndex = frameIndex
        };
    }

    public VideoFrameBuffer AsFrameBuffer(long timestampTicks = 0, long frameIndex = 0)
    {
        if (_pointer == IntPtr.Zero || _width <= 0 || _height <= 0)
        {
            return default;
        }

        return new VideoFrameBuffer
        {
            Data = _pointer,
            Width = _width,
            Height = _height,
            Stride = _stride,
            Format = PixelFormatType.Bgra32,
            TimestampTicks = timestampTicks,
            FrameIndex = frameIndex
        };
    }

    public unsafe void CopyFrom(in VideoFrameBuffer source)
    {
        if (!source.IsValid)
        {
            return;
        }

        EnsureCapacity(source.Width, source.Height, source.TimestampTicks, source.FrameIndex);

        int rowBytes = _width * 4;
        byte* srcBase = (byte*)source.Data;
        byte* dstBase = (byte*)_pointer;

        if (source.Stride == _stride && _stride == rowBytes)
        {
            long totalBytes = (long)_stride * _height;
            Buffer.MemoryCopy(srcBase, dstBase, totalBytes, totalBytes);
        }
        else
        {
            for (int y = 0; y < _height; y++)
            {
                Buffer.MemoryCopy(
                    srcBase + (long)y * source.Stride,
                    dstBase + (long)y * _stride,
                    rowBytes,
                    rowBytes);
            }
        }
    }

    private void ReleasePinnedArray()
    {
        if (_handle.IsAllocated)
        {
            _handle.Free();
        }

        _pointer = IntPtr.Zero;
        _array = null;
        _width = 0;
        _height = 0;
        _stride = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleasePinnedArray();
    }
}
