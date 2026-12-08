using MirrorCamera.Core.Models;

namespace MirrorCamera.Core.Contracts;

public interface ICameraCaptureService : IAsyncDisposable, IDisposable
{
    bool IsCapturing { get; }
    CameraDeviceInfo? ActiveDevice { get; }
    CameraCapability? ActiveCapability { get; }

    /// <summary>
    /// Raised synchronously on the capture thread with a valid BGRA32 frame buffer.
    /// </summary>
    event EventHandler<VideoFrameBuffer>? RawFrameArrived;
    event EventHandler<string>? CaptureError;

    Task<IReadOnlyList<CameraDeviceInfo>> EnumerateCamerasAsync(CancellationToken ct = default);
    Task StartCaptureAsync(string deviceId, CameraCapability capability, CancellationToken ct = default);
    Task StopCaptureAsync(CancellationToken ct = default);
}
