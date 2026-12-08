namespace MirrorCamera.Core.Contracts;

public interface ISystemTrayService : IDisposable
{
    event EventHandler? ShowStudioRequested;
    event EventHandler? ToggleVirtualCameraRequested;
    event EventHandler? ToggleMirrorRequested;
    event EventHandler? ToggleBlurRequested;
    event EventHandler? ToggleAudioDenoiseRequested;
    event EventHandler? ExitApplicationRequested;

    void Initialize();
    void UpdateTrayState(
        bool isVirtualCamStreaming,
        bool isMirrorOn,
        bool isBlurOn,
        bool isAudioDenoiseOn,
        string statusTooltip);
    void ShowNotification(string title, string message);
}
