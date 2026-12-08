using MirrorCamera.Core.Models;

namespace MirrorCamera.Core.Contracts;

public interface IBackgroundSegmentationService : IDisposable
{
    bool IsModelReady { get; }
    bool IsAiModelDownloaded { get; }
    string ExecutionProviderName { get; }
    string EngineStatusText { get; }
    double LastInferenceMs { get; }

    Task InitializeAsync(CancellationToken ct = default);
    Task<bool> DownloadModelAsync(IProgress<double>? progress = null, CancellationToken ct = default);
    void ApplyBackgroundEffect(in VideoFrameBuffer frameInPlace, BackgroundSettings settings);
    void ResetTemporalState();
}
