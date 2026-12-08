namespace MirrorCamera.Core.Models;

public sealed record StudioProfile(
    string Id,
    string Name,
    string IconKey,
    bool IsBuiltIn,
    TransformSettings Transform,
    BackgroundSettings Background,
    VideoDenoiseSettings VideoDenoise,
    ColorLightingSettings ColorLighting,
    AudioDenoiseSettings AudioDenoise,
    DateTimeOffset UpdatedAtUtc);

public sealed record AppPreferences(
    string? SelectedCameraId = null,
    int PreferredWidth = 1280,
    int PreferredHeight = 720,
    int PreferredFps = 30,
    string ActiveProfileId = "builtin-studio-default",
    bool AutoStartVirtualCamera = true,
    bool MinimizeToTrayOnClose = true,
    bool StartMinimizedToTray = false,
    AudioDenoiseSettings? Audio = null)
{
    public AudioDenoiseSettings EffectiveAudio => Audio ?? new AudioDenoiseSettings();

    public static AppPreferences CreateDefault() => new(Audio: new AudioDenoiseSettings());
}
