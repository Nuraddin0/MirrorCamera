using MirrorCamera.Core.Models;

namespace MirrorCamera.Core.Contracts;

public interface IAudioNoiseSuppressionService : IDisposable
{
    bool IsRunning { get; }
    AudioDenoiseSettings CurrentSettings { get; }
    event EventHandler<AudioMeterReading>? MeterUpdated;

    IReadOnlyList<AudioDeviceInfo> EnumerateInputDevices();
    IReadOnlyList<AudioDeviceInfo> EnumerateOutputDevices();
    void ApplySettings(AudioDenoiseSettings settings);
    void Start();
    void Stop();
    Task PlayTestMonitorLoopbackAsync(TimeSpan duration, CancellationToken ct = default);
}
