namespace MirrorCamera.Core.Models;

public enum RotationAngle
{
    Deg0 = 0,
    Deg90 = 90,
    Deg180 = 180,
    Deg270 = 270
}

public sealed record TransformSettings(
    bool MirrorHorizontal = true,
    bool MirrorVertical = false,
    RotationAngle Rotation = RotationAngle.Deg0,
    double Zoom = 1.0,       // 1.0 .. 4.0
    double PanX = 0.0,       // -1.0 .. +1.0
    double PanY = 0.0        // -1.0 .. +1.0
);

public enum BackgroundEffectMode
{
    Off = 0,
    Blur = 1,
    PortraitBokeh = 2,
    Dim = 3,
    SolidColor = 4,
    CustomImage = 5
}

public sealed record BackgroundSettings(
    BackgroundEffectMode Mode = BackgroundEffectMode.Off,
    double BlurStrength = 55.0,        // 0 .. 100
    double EdgeSoftness = 35.0,        // 0 .. 100
    double DimStrength = 60.0,         // 0 .. 100
    string SolidColorHex = "#1E293B",  // #RRGGBB
    string? CustomImagePath = null
);

public enum VideoDenoisePreset
{
    Off = 0,
    Light = 1,
    Balanced = 2,
    AggressiveLowLight = 3,
    Custom = 4
}

public sealed record VideoDenoiseSettings(
    bool Enabled = false,
    VideoDenoisePreset Preset = VideoDenoisePreset.Balanced,
    double TemporalStrength = 45.0,    // 0 .. 100 (motion-adaptive EMA anti-grain)
    double SpatialStrength = 35.0      // 0 .. 100 (chroma/luma spatial denoise)
);

public sealed record ColorLightingSettings(
    bool Enabled = true,
    double Brightness = 0.0,           // -100 .. +100
    double Contrast = 0.0,             // -100 .. +100
    double Saturation = 0.0,           // -100 .. +100
    double Temperature = 0.0,          // -100 (Cool) .. +100 (Warm)
    double Tint = 0.0,                 // -100 (Green) .. +100 (Magenta)
    double LowLightBoost = 0.0,        // 0 .. 100 (adaptive shadow gamma lift)
    double Sharpness = 0.0,            // 0 .. 100 (unsharp mask)
    double Vignette = 0.0              // 0 .. 100 (radial corner falloff)
);

public sealed record AudioDenoiseSettings(
    bool Enabled = false,
    string? InputDeviceId = null,
    string? OutputDeviceId = null,
    double SuppressionStrength = 75.0,   // 0 .. 100
    bool VoiceGateEnabled = true,
    double VoiceGateThresholdDb = -45.0, // -60 .. -10 dBFS
    bool HighPassFilterEnabled = true,   // 80Hz rumble cut
    double MakeupGainDb = 0.0,           // -12 .. +12 dB
    bool MonitorLoopbackEnabled = false
);

public sealed record PreviewComparisonSettings(
    bool IsSplitEnabled = false,
    double SplitRatio = 0.5,           // 0.05 .. 0.95 (Left = Raw, Right = Processed)
    bool IsPeekRawActive = false
);

public sealed record StudioEffectState(
    TransformSettings Transform,
    BackgroundSettings Background,
    VideoDenoiseSettings VideoDenoise,
    ColorLightingSettings ColorLighting,
    PreviewComparisonSettings PreviewComparison)
{
    public static StudioEffectState Default { get; } = new(
        new TransformSettings(),
        new BackgroundSettings(),
        new VideoDenoiseSettings(),
        new ColorLightingSettings(),
        new PreviewComparisonSettings());
}
