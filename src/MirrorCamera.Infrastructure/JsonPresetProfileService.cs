using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;

namespace MirrorCamera.Infrastructure;

/// <summary>
/// Manages the 6 curated built-in studio presets plus custom user profiles persisted atomically
/// in %LOCALAPPDATA%\MirrorCamera\profiles.json.
/// </summary>
public sealed class JsonPresetProfileService : IPresetProfileService
{
    public const string StudioDefaultId = "builtin-studio-default";
    public const string ZoomTeamsProId = "builtin-zoom-teams-pro";
    public const string PortraitBokehId = "builtin-portrait-bokeh";
    public const string LowLightRescueId = "builtin-low-light-rescue";
    public const string MirrorViewId = "builtin-mirror-view";
    public const string CleanBypassId = "builtin-clean-bypass";

    private static readonly DateTimeOffset BuiltInTimestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlyList<StudioProfile> BuiltInProfiles = CreateBuiltInProfiles();

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly string _storageFilePath;

    public JsonPresetProfileService()
        : this(Path.Combine(AtomicJsonFileStore.GetAppDataDirectory(), "profiles.json"))
    {
    }

    internal JsonPresetProfileService(string storageFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageFilePath);
        _storageFilePath = Path.GetFullPath(storageFilePath);
    }

    public string StorageFilePath => _storageFilePath;

    public static JsonPresetProfileService CreateForPath(string storageFilePath)
        => new(storageFilePath);

    public async Task<IReadOnlyList<StudioProfile>> GetProfilesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<StudioProfile> customProfiles = await LoadCustomProfilesUnlockedAsync(ct).ConfigureAwait(false);
            var combined = new List<StudioProfile>(BuiltInProfiles.Count + customProfiles.Count);
            combined.AddRange(BuiltInProfiles);
            combined.AddRange(customProfiles);
            return combined;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<StudioProfile> SaveUserProfileAsync(
        string name,
        StudioEffectState videoState,
        AudioDenoiseSettings audioState,
        string? existingId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(videoState);
        ArgumentNullException.ThrowIfNull(audioState);
        ct.ThrowIfCancellationRequested();

        string sanitizedName = string.IsNullOrWhiteSpace(name) ? "Custom Profile" : name.Trim();
        if (sanitizedName.Length > 80)
        {
            sanitizedName = sanitizedName[..80];
        }

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<StudioProfile> customProfiles = await LoadCustomProfilesUnlockedAsync(ct).ConfigureAwait(false);

            bool canReuseId = !string.IsNullOrWhiteSpace(existingId) && !IsBuiltInProfileId(existingId);
            string targetId = canReuseId ? existingId!.Trim() : $"user-{Guid.NewGuid():N}";

            var savedProfile = new StudioProfile(
                Id: targetId,
                Name: sanitizedName,
                IconKey: "IconSparkleAi",
                IsBuiltIn: false,
                Transform: videoState.Transform ?? new TransformSettings(),
                Background: videoState.Background ?? new BackgroundSettings(),
                VideoDenoise: videoState.VideoDenoise ?? new VideoDenoiseSettings(),
                ColorLighting: videoState.ColorLighting ?? new ColorLightingSettings(),
                AudioDenoise: audioState,
                UpdatedAtUtc: DateTimeOffset.UtcNow);

            int existingIndex = customProfiles.FindIndex(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                customProfiles[existingIndex] = savedProfile;
            }
            else
            {
                customProfiles.Add(savedProfile);
            }

            await AtomicJsonFileStore.WriteAtomicallyAsync(_storageFilePath, customProfiles, ct).ConfigureAwait(false);
            return savedProfile;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteUserProfileAsync(string profileId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(profileId) || IsBuiltInProfileId(profileId))
        {
            return;
        }

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<StudioProfile> customProfiles = await LoadCustomProfilesUnlockedAsync(ct).ConfigureAwait(false);
            int removed = customProfiles.RemoveAll(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                await AtomicJsonFileStore.WriteAtomicallyAsync(_storageFilePath, customProfiles, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<List<StudioProfile>> LoadCustomProfilesUnlockedAsync(CancellationToken ct)
    {
        List<StudioProfile>? rawList = await AtomicJsonFileStore
            .TryReadAsync<List<StudioProfile>>(_storageFilePath, ct)
            .ConfigureAwait(false);

        if (rawList is null || rawList.Count == 0)
        {
            return [];
        }

        var valid = new List<StudioProfile>(rawList.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (StudioProfile? item in rawList)
        {
            if (item is null
                || string.IsNullOrWhiteSpace(item.Id)
                || IsBuiltInProfileId(item.Id)
                || !seenIds.Add(item.Id))
            {
                continue;
            }

            valid.Add(item with
            {
                Name = string.IsNullOrWhiteSpace(item.Name) ? "Custom Profile" : item.Name.Trim(),
                IconKey = string.IsNullOrWhiteSpace(item.IconKey) ? "IconSparkleAi" : item.IconKey,
                IsBuiltIn = false,
                Transform = item.Transform ?? new TransformSettings(),
                Background = item.Background ?? new BackgroundSettings(),
                VideoDenoise = item.VideoDenoise ?? new VideoDenoiseSettings(),
                ColorLighting = item.ColorLighting ?? new ColorLightingSettings(),
                AudioDenoise = item.AudioDenoise ?? new AudioDenoiseSettings()
            });
        }

        return valid;
    }

    private static bool IsBuiltInProfileId(string id)
    {
        for (int i = 0; i < BuiltInProfiles.Count; i++)
        {
            if (string.Equals(BuiltInProfiles[i].Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<StudioProfile> CreateBuiltInProfiles()
    {
        return
        [
            // 1. Studio Default — Balanced natural studio look & clean voice
            new StudioProfile(
                Id: StudioDefaultId,
                Name: "Studio Default",
                IconKey: "IconCamera",
                IsBuiltIn: true,
                Transform: new TransformSettings(
                    MirrorHorizontal: true,
                    MirrorVertical: false,
                    Rotation: RotationAngle.Deg0,
                    Zoom: 1.0,
                    PanX: 0.0,
                    PanY: 0.0),
                Background: new BackgroundSettings(
                    Mode: BackgroundEffectMode.Off,
                    BlurStrength: 55.0,
                    EdgeSoftness: 35.0,
                    DimStrength: 50.0,
                    SolidColorHex: "#1E293B"),
                VideoDenoise: new VideoDenoiseSettings(
                    Enabled: true,
                    Preset: VideoDenoisePreset.Light,
                    TemporalStrength: 30.0,
                    SpatialStrength: 20.0),
                ColorLighting: new ColorLightingSettings(
                    Enabled: true,
                    Brightness: 4.0,
                    Contrast: 6.0,
                    Saturation: 5.0,
                    Temperature: 4.0,
                    Tint: 0.0,
                    LowLightBoost: 8.0,
                    Sharpness: 15.0,
                    Vignette: 0.0),
                AudioDenoise: new AudioDenoiseSettings(
                    Enabled: true,
                    SuppressionStrength: 75.0,
                    VoiceGateEnabled: true,
                    VoiceGateThresholdDb: -45.0,
                    HighPassFilterEnabled: true,
                    MakeupGainDb: 1.5,
                    MonitorLoopbackEnabled: false),
                UpdatedAtUtc: BuiltInTimestamp),

            // 2. Zoom / Teams Pro — Unmirrored readable text, optical blur, strong mic AI suppression
            new StudioProfile(
                Id: ZoomTeamsProId,
                Name: "Zoom / Teams Pro",
                IconKey: "IconVCam",
                IsBuiltIn: true,
                Transform: new TransformSettings(
                    MirrorHorizontal: false,
                    MirrorVertical: false,
                    Rotation: RotationAngle.Deg0,
                    Zoom: 1.08,
                    PanX: 0.0,
                    PanY: 0.0),
                Background: new BackgroundSettings(
                    Mode: BackgroundEffectMode.Blur,
                    BlurStrength: 62.0,
                    EdgeSoftness: 40.0,
                    DimStrength: 50.0,
                    SolidColorHex: "#1E293B"),
                VideoDenoise: new VideoDenoiseSettings(
                    Enabled: true,
                    Preset: VideoDenoisePreset.Balanced,
                    TemporalStrength: 45.0,
                    SpatialStrength: 32.0),
                ColorLighting: new ColorLightingSettings(
                    Enabled: true,
                    Brightness: 6.0,
                    Contrast: 10.0,
                    Saturation: 6.0,
                    Temperature: 6.0,
                    Tint: 0.0,
                    LowLightBoost: 15.0,
                    Sharpness: 22.0,
                    Vignette: 8.0),
                AudioDenoise: new AudioDenoiseSettings(
                    Enabled: true,
                    SuppressionStrength: 85.0,
                    VoiceGateEnabled: true,
                    VoiceGateThresholdDb: -42.0,
                    HighPassFilterEnabled: true,
                    MakeupGainDb: 2.0,
                    MonitorLoopbackEnabled: false),
                UpdatedAtUtc: BuiltInTimestamp),

            // 3. Portrait Bokeh — Cinematic shallow depth-of-field, warm skin tone, subtle vignette
            new StudioProfile(
                Id: PortraitBokehId,
                Name: "Portrait Bokeh",
                IconKey: "IconSparkleAi",
                IsBuiltIn: true,
                Transform: new TransformSettings(
                    MirrorHorizontal: true,
                    MirrorVertical: false,
                    Rotation: RotationAngle.Deg0,
                    Zoom: 1.15,
                    PanX: 0.0,
                    PanY: -0.04),
                Background: new BackgroundSettings(
                    Mode: BackgroundEffectMode.PortraitBokeh,
                    BlurStrength: 78.0,
                    EdgeSoftness: 45.0,
                    DimStrength: 28.0,
                    SolidColorHex: "#182232"),
                VideoDenoise: new VideoDenoiseSettings(
                    Enabled: true,
                    Preset: VideoDenoisePreset.Light,
                    TemporalStrength: 35.0,
                    SpatialStrength: 25.0),
                ColorLighting: new ColorLightingSettings(
                    Enabled: true,
                    Brightness: 5.0,
                    Contrast: 12.0,
                    Saturation: 8.0,
                    Temperature: 12.0,
                    Tint: 2.0,
                    LowLightBoost: 12.0,
                    Sharpness: 24.0,
                    Vignette: 22.0),
                AudioDenoise: new AudioDenoiseSettings(
                    Enabled: true,
                    SuppressionStrength: 80.0,
                    VoiceGateEnabled: true,
                    VoiceGateThresholdDb: -45.0,
                    HighPassFilterEnabled: true,
                    MakeupGainDb: 1.5,
                    MonitorLoopbackEnabled: false),
                UpdatedAtUtc: BuiltInTimestamp),

            // 4. Low-Light Rescue — Aggressive CMOS anti-grain + adaptive shadow gamma lift
            new StudioProfile(
                Id: LowLightRescueId,
                Name: "Low-Light Rescue",
                IconKey: "IconSliders",
                IsBuiltIn: true,
                Transform: new TransformSettings(
                    MirrorHorizontal: true,
                    MirrorVertical: false,
                    Rotation: RotationAngle.Deg0,
                    Zoom: 1.0,
                    PanX: 0.0,
                    PanY: 0.0),
                Background: new BackgroundSettings(
                    Mode: BackgroundEffectMode.Dim,
                    BlurStrength: 48.0,
                    EdgeSoftness: 42.0,
                    DimStrength: 45.0,
                    SolidColorHex: "#0F172A"),
                VideoDenoise: new VideoDenoiseSettings(
                    Enabled: true,
                    Preset: VideoDenoisePreset.AggressiveLowLight,
                    TemporalStrength: 78.0,
                    SpatialStrength: 65.0),
                ColorLighting: new ColorLightingSettings(
                    Enabled: true,
                    Brightness: 18.0,
                    Contrast: 14.0,
                    Saturation: 8.0,
                    Temperature: 10.0,
                    Tint: 0.0,
                    LowLightBoost: 68.0,
                    Sharpness: 12.0,
                    Vignette: 10.0),
                AudioDenoise: new AudioDenoiseSettings(
                    Enabled: true,
                    SuppressionStrength: 80.0,
                    VoiceGateEnabled: true,
                    VoiceGateThresholdDb: -44.0,
                    HighPassFilterEnabled: true,
                    MakeupGainDb: 2.0,
                    MonitorLoopbackEnabled: false),
                UpdatedAtUtc: BuiltInTimestamp),

            // 5. Mirror View — Personal vanity/check mirror with true horizontal flip & crisp detail
            new StudioProfile(
                Id: MirrorViewId,
                Name: "Mirror View",
                IconKey: "IconMirrorH",
                IsBuiltIn: true,
                Transform: new TransformSettings(
                    MirrorHorizontal: true,
                    MirrorVertical: false,
                    Rotation: RotationAngle.Deg0,
                    Zoom: 1.0,
                    PanX: 0.0,
                    PanY: 0.0),
                Background: new BackgroundSettings(
                    Mode: BackgroundEffectMode.Off,
                    BlurStrength: 50.0,
                    EdgeSoftness: 35.0,
                    DimStrength: 50.0,
                    SolidColorHex: "#1E293B"),
                VideoDenoise: new VideoDenoiseSettings(
                    Enabled: true,
                    Preset: VideoDenoisePreset.Light,
                    TemporalStrength: 25.0,
                    SpatialStrength: 15.0),
                ColorLighting: new ColorLightingSettings(
                    Enabled: true,
                    Brightness: 2.0,
                    Contrast: 4.0,
                    Saturation: 2.0,
                    Temperature: 0.0,
                    Tint: 0.0,
                    LowLightBoost: 0.0,
                    Sharpness: 18.0,
                    Vignette: 0.0),
                AudioDenoise: new AudioDenoiseSettings(
                    Enabled: false,
                    SuppressionStrength: 70.0,
                    VoiceGateEnabled: true,
                    VoiceGateThresholdDb: -45.0,
                    HighPassFilterEnabled: true,
                    MakeupGainDb: 0.0,
                    MonitorLoopbackEnabled: false),
                UpdatedAtUtc: BuiltInTimestamp),

            // 6. Clean Bypass — Zero processing bit-clean reference pass-through
            new StudioProfile(
                Id: CleanBypassId,
                Name: "Clean Bypass",
                IconKey: "IconCheckCircle",
                IsBuiltIn: true,
                Transform: new TransformSettings(
                    MirrorHorizontal: false,
                    MirrorVertical: false,
                    Rotation: RotationAngle.Deg0,
                    Zoom: 1.0,
                    PanX: 0.0,
                    PanY: 0.0),
                Background: new BackgroundSettings(
                    Mode: BackgroundEffectMode.Off,
                    BlurStrength: 0.0,
                    EdgeSoftness: 35.0,
                    DimStrength: 0.0,
                    SolidColorHex: "#1E293B"),
                VideoDenoise: new VideoDenoiseSettings(
                    Enabled: false,
                    Preset: VideoDenoisePreset.Off,
                    TemporalStrength: 0.0,
                    SpatialStrength: 0.0),
                ColorLighting: new ColorLightingSettings(
                    Enabled: false,
                    Brightness: 0.0,
                    Contrast: 0.0,
                    Saturation: 0.0,
                    Temperature: 0.0,
                    Tint: 0.0,
                    LowLightBoost: 0.0,
                    Sharpness: 0.0,
                    Vignette: 0.0),
                AudioDenoise: new AudioDenoiseSettings(
                    Enabled: false,
                    SuppressionStrength: 0.0,
                    VoiceGateEnabled: false,
                    VoiceGateThresholdDb: -45.0,
                    HighPassFilterEnabled: false,
                    MakeupGainDb: 0.0,
                    MonitorLoopbackEnabled: false),
                UpdatedAtUtc: BuiltInTimestamp)
        ];
    }
}
