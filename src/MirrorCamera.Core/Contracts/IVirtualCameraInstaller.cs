using MirrorCamera.Core.Models;

namespace MirrorCamera.Core.Contracts;

public interface IVirtualCameraInstaller
{
    string FilterDllPath { get; }
    VirtualCameraStatus GetStatus();
    Task<VirtualCameraDiagnosticsReport> RunDiagnosticsAsync(CancellationToken ct = default);
    Task<(bool Success, string Message)> RegisterVirtualCameraAsync(
        VirtualCameraRegistrationScope scope = VirtualCameraRegistrationScope.CurrentUserNoAdmin,
        CancellationToken ct = default);
    Task<(bool Success, string Message)> UnregisterVirtualCameraAsync(
        bool includeSystemWideIfElevated = true,
        CancellationToken ct = default);
}
