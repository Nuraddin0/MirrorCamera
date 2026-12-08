using MirrorCamera.Core.Models;

namespace MirrorCamera.Core.Contracts;

public interface IVideoEffectsProcessor : IDisposable
{
    void ApplyTransform(in VideoFrameBuffer source, in VideoFrameBuffer destination, TransformSettings settings);
    void ApplyVideoDenoise(in VideoFrameBuffer frameInPlace, VideoDenoiseSettings settings);
    void ApplyColorAndLighting(in VideoFrameBuffer frameInPlace, ColorLightingSettings settings);
    void ComposeSplitPreview(
        in VideoFrameBuffer rawAlignedFrame,
        in VideoFrameBuffer processedFrame,
        in VideoFrameBuffer previewDestination,
        PreviewComparisonSettings comparison);
    void ResetTemporalHistory();
}
