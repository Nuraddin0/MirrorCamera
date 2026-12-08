using MirrorCamera.AudioEngine;
using MirrorCamera.Core.Models;
using MirrorCamera.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace MirrorCamera.Tests;

public sealed class AudioAndInfrastructureTests
{
    private readonly ITestOutputHelper _output;

    public AudioAndInfrastructureTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void AudioNoiseSuppression_ImprovesSnrOnNoisy48kHzSpeechBandPcm()
    {
        using var service = new AudioNoiseSuppressionService();
        _output.WriteLine($"Audio Engine IsUsingNeuralEngine={service.IsUsingNeuralEngine}");

        const int sampleRate = AudioNoiseSuppressionService.SampleRate; // 48,000 Hz
        const int totalFrames = 100; // 1.0 second (100 * 480 samples)
        const int totalSamples = totalFrames * AudioNoiseSuppressionService.FrameSamples;

        var rng = new Random(12345);
        float[] clean = new float[totalSamples];
        float[] noise = new float[totalSamples];
        float[] noisy = new float[totalSamples];

        // Speech-band harmonic signal (440 Hz + 880 Hz) present across frames 40..99; noise-only frames 0..39 for noise floor adaptation
        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / sampleRate;
            float n = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.08); // broadband white noise
            noise[i] = n;

            float s = i >= 40 * 480
                ? (float)(0.28 * Math.Sin(2.0 * Math.PI * 440.0 * t) + 0.14 * Math.Sin(2.0 * Math.PI * 880.0 * t))
                : 0.0f;
            clean[i] = s;
            noisy[i] = s + n;
        }

        float[] processed = (float[])noisy.Clone();
        var settings = new AudioDenoiseSettings(
            Enabled: true,
            SuppressionStrength: 80.0,
            VoiceGateEnabled: false,
            HighPassFilterEnabled: true,
            MakeupGainDb: 0.0);

        service.ProcessPcmFrame(processed.AsSpan(), settings);

        // Compare noise-floor power during stationary noise segment (frames 25..38) vs speech power (frames 60..95)
        double inNoiseRms = ComputeRms(noisy, 25 * 480, 38 * 480);
        double outNoiseRms = ComputeRms(processed, 25 * 480, 38 * 480);
        double inSpeechRms = ComputeRms(noisy, 60 * 480, 95 * 480);
        double outSpeechRms = ComputeRms(processed, 60 * 480, 95 * 480);

        double inSnrDb = 20.0 * Math.Log10((inSpeechRms + 1e-9) / (inNoiseRms + 1e-9));
        double outSnrDb = 20.0 * Math.Log10((outSpeechRms + 1e-9) / (outNoiseRms + 1e-9));
        double snrGainDb = outSnrDb - inSnrDb;
        double noiseDropDb = 20.0 * Math.Log10((outNoiseRms + 1e-9) / (inNoiseRms + 1e-9));

        _output.WriteLine($"Audio SNR: in={inSnrDb:F2} dB, out={outSnrDb:F2} dB, gain=+{snrGainDb:F2} dB | noiseDrop={noiseDropDb:F2} dB");
        Assert.True(snrGainDb >= 4.0, $"Expected >= +4 dB SNR improvement, got {snrGainDb:F2} dB");
        Assert.True(noiseDropDb <= -6.0, $"Expected >= 6 dB stationary noise suppression, got {noiseDropDb:F2} dB");
    }

    [Fact]
    public void AudioNoiseSuppression_HighPassFilter80Hz_AttenuatesLowFrequencyRumble()
    {
        const int sampleRate = AudioNoiseSuppressionService.SampleRate;
        const int totalSamples = 60 * 480; // 600 ms

        float[] rumbleWithHpf = new float[totalSamples];
        float[] rumbleWithoutHpf = new float[totalSamples];

        // 35 Hz sub-bass HVAC/desk rumble
        for (int i = 0; i < totalSamples; i++)
        {
            float sample = (float)(0.4 * Math.Sin(2.0 * Math.PI * 35.0 * i / sampleRate));
            rumbleWithHpf[i] = sample;
            rumbleWithoutHpf[i] = sample;
        }

        using var svcWithHpf = new AudioNoiseSuppressionService();
        using var svcWithoutHpf = new AudioNoiseSuppressionService();

        var baseSettings = new AudioDenoiseSettings(
            Enabled: true,
            SuppressionStrength: 0.0,
            VoiceGateEnabled: false,
            MakeupGainDb: 0.0);

        svcWithHpf.ProcessPcmFrame(rumbleWithHpf, baseSettings with { HighPassFilterEnabled = true });
        svcWithoutHpf.ProcessPcmFrame(rumbleWithoutHpf, baseSettings with { HighPassFilterEnabled = false });

        double rmsWith = ComputeRms(rumbleWithHpf, 20 * 480, totalSamples);
        double rmsWithout = ComputeRms(rumbleWithoutHpf, 20 * 480, totalSamples);
        double attenDb = 20.0 * Math.Log10((rmsWith + 1e-9) / (rmsWithout + 1e-9));

        _output.WriteLine($"80Hz HPF @ 35Hz rumble: with={rmsWith:F4}, without={rmsWithout:F4}, attenuation={attenDb:F2} dB");
        Assert.True(attenDb <= -10.0, $"Expected >= 10 dB attenuation at 35 Hz, got {attenDb:F2} dB");
    }

    [Fact]
    public void AudioNoiseSuppression_VoiceGate_AttenuatesQuietFloorBelowThreshold()
    {
        const int totalSamples = 50 * 480; // 500 ms
        var rng = new Random(7);
        float[] quietWithGate = new float[totalSamples];
        float[] quietNoGate = new float[totalSamples];

        // Quiet -48 dBFS background hum/hiss (~0.004 amplitude)
        for (int i = 0; i < totalSamples; i++)
        {
            float sample = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.005);
            quietWithGate[i] = sample;
            quietNoGate[i] = sample;
        }

        using var svcGated = new AudioNoiseSuppressionService();
        using var svcUngated = new AudioNoiseSuppressionService();

        var baseSettings = new AudioDenoiseSettings(
            Enabled: true,
            SuppressionStrength: 0.0,
            HighPassFilterEnabled: false,
            VoiceGateThresholdDb: -30.0,
            MakeupGainDb: 0.0);

        svcGated.ProcessPcmFrame(quietWithGate, baseSettings with { VoiceGateEnabled = true });
        svcUngated.ProcessPcmFrame(quietNoGate, baseSettings with { VoiceGateEnabled = false });

        double rmsGated = ComputeRms(quietWithGate, 25 * 480, totalSamples);
        double rmsUngated = ComputeRms(quietNoGate, 25 * 480, totalSamples);
        double gateAttenDb = 20.0 * Math.Log10((rmsGated + 1e-9) / (rmsUngated + 1e-9));

        _output.WriteLine($"Voice Gate attenuation: gated={rmsGated:F6}, ungated={rmsUngated:F6}, drop={gateAttenDb:F2} dB");
        Assert.True(gateAttenDb <= -12.0, $"Expected >= 12 dB Voice Gate attenuation, got {gateAttenDb:F2} dB");
    }

    [Fact]
    public void AudioNoiseSuppression_WasapiEnumeration_SucceedsGracefully()
    {
        using var service = new AudioNoiseSuppressionService();
        var inputs = service.EnumerateInputDevices();
        var outputs = service.EnumerateOutputDevices();

        Assert.NotNull(inputs);
        Assert.NotNull(outputs);
        Assert.All(inputs, d => Assert.True(d.IsInput));
        Assert.All(outputs, d => Assert.False(d.IsInput));
        _output.WriteLine($"WASAPI endpoints: {inputs.Count} input(s), {outputs.Count} output(s)");
    }

    [Fact]
    public async Task JsonPresetProfileService_Contains6BuiltInPresets_AndSupportsCustomCrud()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"MirrorCamera_ProfilesTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string profilesFile = Path.Combine(tempDir, "profiles.json");

        try
        {
            var svc = JsonPresetProfileService.CreateForPath(profilesFile);

            var initial = await svc.GetProfilesAsync();
            Assert.Equal(6, initial.Count);
            Assert.All(initial, p => Assert.True(p.IsBuiltIn));
            Assert.Contains(initial, p => p.Id == JsonPresetProfileService.StudioDefaultId);
            Assert.Contains(initial, p => p.Id == JsonPresetProfileService.ZoomTeamsProId);
            Assert.Contains(initial, p => p.Id == JsonPresetProfileService.PortraitBokehId);
            Assert.Contains(initial, p => p.Id == JsonPresetProfileService.LowLightRescueId);
            Assert.Contains(initial, p => p.Id == JsonPresetProfileService.MirrorViewId);
            Assert.Contains(initial, p => p.Id == JsonPresetProfileService.CleanBypassId);

            // Create custom profile
            var customState = StudioEffectState.Default with
            {
                Transform = new TransformSettings(MirrorHorizontal: false, Zoom: 1.75, PanX: 0.2, PanY: -0.1),
                Background = new BackgroundSettings(Mode: BackgroundEffectMode.PortraitBokeh, BlurStrength: 72)
            };
            var customAudio = new AudioDenoiseSettings(Enabled: true, SuppressionStrength: 85, MakeupGainDb: 3.0);

            var saved = await svc.SaveUserProfileAsync("My Podcast Studio", customState, customAudio);
            Assert.False(saved.IsBuiltIn);
            Assert.Equal("My Podcast Studio", saved.Name);

            // Reload from fresh service instance to verify disk persistence
            var svcReload = JsonPresetProfileService.CreateForPath(profilesFile);
            var afterAdd = await svcReload.GetProfilesAsync();
            Assert.Equal(7, afterAdd.Count);
            var loadedCustom = Assert.Single(afterAdd, p => p.Id == saved.Id);
            Assert.Equal(1.75, loadedCustom.Transform.Zoom);
            Assert.Equal(BackgroundEffectMode.PortraitBokeh, loadedCustom.Background.Mode);
            Assert.Equal(85.0, loadedCustom.AudioDenoise.SuppressionStrength);

            // Update existing custom profile
            var updated = await svcReload.SaveUserProfileAsync(
                "My Podcast Studio v2",
                customState with { Transform = customState.Transform with { Zoom = 2.25 } },
                customAudio,
                existingId: saved.Id);
            Assert.Equal(saved.Id, updated.Id);
            Assert.Equal(2.25, updated.Transform.Zoom);

            // Attempting to delete a built-in profile must be ignored
            await svcReload.DeleteUserProfileAsync(JsonPresetProfileService.StudioDefaultId);
            var afterBuiltInDeleteAttempt = await svcReload.GetProfilesAsync();
            Assert.Equal(7, afterBuiltInDeleteAttempt.Count);

            // Delete custom profile
            await svcReload.DeleteUserProfileAsync(saved.Id);
            var afterDelete = await svcReload.GetProfilesAsync();
            Assert.Equal(6, afterDelete.Count);
            Assert.DoesNotContain(afterDelete, p => p.Id == saved.Id);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task JsonAppSettingsService_RoundTripsAndRecoversFromCorruptJson()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"MirrorCamera_SettingsTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string settingsFile = Path.Combine(tempDir, "settings.json");

        try
        {
            var svc = JsonAppSettingsService.CreateForPath(settingsFile);

            // Missing file returns defaults
            var defaults = await svc.LoadAsync();
            Assert.Equal(1280, defaults.PreferredWidth);
            Assert.Equal(720, defaults.PreferredHeight);
            Assert.Equal(30, defaults.PreferredFps);
            Assert.Equal(JsonPresetProfileService.StudioDefaultId, defaults.ActiveProfileId);

            // Save custom preferences and round-trip via fresh instance
            var custom = new AppPreferences(
                SelectedCameraId: "synthetic://studio-test",
                PreferredWidth: 1920,
                PreferredHeight: 1080,
                PreferredFps: 60,
                ActiveProfileId: JsonPresetProfileService.PortraitBokehId,
                AutoStartVirtualCamera: false,
                MinimizeToTrayOnClose: false,
                StartMinimizedToTray: true,
                Audio: new AudioDenoiseSettings(Enabled: true, SuppressionStrength: 88, VoiceGateThresholdDb: -38));

            await svc.SaveAsync(custom);
            var svc2 = JsonAppSettingsService.CreateForPath(settingsFile);
            var loaded = await svc2.LoadAsync();

            Assert.Equal("synthetic://studio-test", loaded.SelectedCameraId);
            Assert.Equal(1920, loaded.PreferredWidth);
            Assert.Equal(1080, loaded.PreferredHeight);
            Assert.Equal(60, loaded.PreferredFps);
            Assert.Equal(JsonPresetProfileService.PortraitBokehId, loaded.ActiveProfileId);
            Assert.False(loaded.AutoStartVirtualCamera);
            Assert.False(loaded.MinimizeToTrayOnClose);
            Assert.True(loaded.StartMinimizedToTray);
            Assert.True(loaded.EffectiveAudio.Enabled);
            Assert.Equal(88, loaded.EffectiveAudio.SuppressionStrength);

            // Corrupt JSON recovery
            await File.WriteAllTextAsync(settingsFile, "{ \"PreferredWidth\": 1920, BROKEN_JSON_!!! ");
            var recovered = await svc2.LoadAsync();
            Assert.Equal(1280, recovered.PreferredWidth);
            Assert.Equal(720, recovered.PreferredHeight);
            Assert.Equal(JsonPresetProfileService.StudioDefaultId, recovered.ActiveProfileId);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static double ComputeRms(float[] samples, int start, int endExclusive)
    {
        double sumSq = 0;
        int count = endExclusive - start;
        for (int i = start; i < endExclusive; i++)
        {
            double v = samples[i];
            sumSq += v * v;
        }
        return Math.Sqrt(sumSq / Math.Max(1, count));
    }
}
