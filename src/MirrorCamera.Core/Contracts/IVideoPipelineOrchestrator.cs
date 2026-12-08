using MirrorCamera.Core.Models;

namespace MirrorCamera.Core.Contracts;

public interface IVideoPipelineOrchestrator : IAsyncDisposable, IDisposable
{
    bool IsRunning { get; }
    bool IsVirtualCameraEnabled { get; set; }
    StudioEffectState CurrentEffectState { get; }
    FrameMetrics LatestMetrics { get; }

    event EventHandler<FrameRenderedEventArgs>? FrameRendered;
    event EventHandler<string>? PipelineStatusChanged;

    void UpdateEffectState(StudioEffectState newState);
    Task StartAsync(string cameraDeviceId, CameraCapability capability, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    Task<string> SaveSnapshotAsync(string directoryPath, CancellationToken ct = default);
}
