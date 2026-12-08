using MirrorCamera.Core.Models;

namespace MirrorCamera.Core.Contracts;

public interface IVirtualCameraPublisher : IDisposable
{
    bool IsPublishing { get; }
    int ActiveConsumerCount { get; }

    void StartPublishing(int width, int height, int fps);
    void PublishFrame(in VideoFrameBuffer cleanProcessedBgraFrame);
    void StopPublishing();
}
