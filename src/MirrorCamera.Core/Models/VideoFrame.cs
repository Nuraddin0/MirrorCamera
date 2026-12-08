namespace MirrorCamera.Core.Models;

public enum PixelFormatType
{
    Bgra32 = 0,
    Bgr24 = 1,
    Nv12 = 2,
    Yuy2 = 3
}

public readonly struct VideoFrameBuffer
{
    public IntPtr Data { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Stride { get; init; }
    public int ByteLength => Stride * Height;
    public PixelFormatType Format { get; init; }
    public long TimestampTicks { get; init; }
    public long FrameIndex { get; init; }
    public bool IsValid => Data != IntPtr.Zero && Width > 0 && Height > 0 && Stride >= Width * 4;
}

public sealed record FrameMetrics(
    double CaptureFps,
    double OutputFps,
    double TotalFrameTimeMs,
    double SegmentationTimeMs,
    double EffectsTimeMs,
    int Width,
    int Height,
    long DroppedFrames,
    string AiExecutionProvider = "CPU");

public sealed class FrameRenderedEventArgs : EventArgs
{
    public required ReadOnlyMemory<byte> BgraPixels { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Stride { get; init; }
    public required FrameMetrics Metrics { get; init; }
}
