namespace MirrorCamera.Core.Models;

public sealed record CameraCapability(int Width, int Height, int Fps)
{
    public string DisplayLabel => $"{Width}×{Height} @ {Fps} FPS";
}

public sealed record CameraDeviceInfo(
    string DeviceId,
    int DeviceIndex,
    string Name,
    IReadOnlyList<CameraCapability> Capabilities);

public sealed record AudioDeviceInfo(
    string DeviceId,
    string Name,
    bool IsInput,
    bool IsVirtualCableHint);

public sealed record AudioMeterReading(
    double InputRmsDb,
    double InputPeakDb,
    double OutputRmsDb,
    double OutputPeakDb,
    double NoiseAttenuationDb,
    bool IsVoiceDetected);

public enum VirtualCameraRegistrationScope
{
    CurrentUserNoAdmin = 0,
    SystemWideAdmin = 1
}

public enum VirtualCameraState
{
    NotRegistered = 0,
    RegisteredIdle = 1,
    Streaming = 2,
    Error = 3
}

public sealed record VirtualCameraStatus(
    VirtualCameraState State,
    bool IsFilterBinaryPresent,
    bool IsRegisteredInDirectShow,
    string RegistrationScope,          // "HKLM", "HKCU", or "None"
    int ActiveConsumerCount,           // # of external apps (Zoom/Teams/OBS) reading SharedMem
    string StatusMessage);

public enum DiagnosticCheckSeverity
{
    Pass = 0,
    Warning = 1,
    Fail = 2
}

public sealed record DiagnosticCheckItem(
    string Id,
    string Title,
    DiagnosticCheckSeverity Severity,
    string Detail,
    string? RemediationHint = null);

public sealed record VirtualCameraDiagnosticsReport(
    DateTimeOffset CheckedAtUtc,
    VirtualCameraStatus Status,
    IReadOnlyList<DiagnosticCheckItem> Checks,
    bool IsZoomRunning,
    bool IsTeamsRunning);
