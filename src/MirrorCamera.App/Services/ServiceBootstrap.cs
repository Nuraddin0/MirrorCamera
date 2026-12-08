using System.IO;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;

namespace MirrorCamera.App.Services;

/// <summary>
/// Dynamically resolves concrete backend implementations across sibling assemblies
/// so MirrorCamera.App compiles cleanly with --no-dependencies while binding automatically
/// to the real implementations at runtime (with resilient NullObject fallbacks if needed).
/// </summary>
public static class ServiceBootstrap
{
    public static IServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();

        RegisterDynamicSingleton<IVirtualCameraPublisher>(
            services,
            "MirrorCamera.VirtualCam",
            "MirrorCamera.VirtualCam.VirtualCameraPublisher",
            () => new FallbackVirtualCameraPublisher());

        RegisterDynamicSingleton<IVirtualCameraInstaller>(
            services,
            "MirrorCamera.VirtualCam",
            "MirrorCamera.VirtualCam.VirtualCameraInstaller",
            () => new FallbackVirtualCameraInstaller());

        RegisterDynamicSingleton<ICameraCaptureService>(
            services,
            "MirrorCamera.VideoEngine",
            "MirrorCamera.VideoEngine.DirectShowCameraCaptureService",
            () => new FallbackCameraCaptureService());

        RegisterDynamicSingleton<IVideoEffectsProcessor>(
            services,
            "MirrorCamera.VideoEngine",
            "MirrorCamera.VideoEngine.OpenCvVideoEffectsProcessor",
            () => new FallbackVideoEffectsProcessor());

        RegisterDynamicSingleton<IBackgroundSegmentationService>(
            services,
            "MirrorCamera.AiSegmentation",
            "MirrorCamera.AiSegmentation.OnnxBackgroundSegmentationService",
            () => new FallbackBackgroundSegmentationService());

        RegisterDynamicSingleton<IVideoPipelineOrchestrator>(
            services,
            "MirrorCamera.VideoEngine",
            "MirrorCamera.VideoEngine.VideoPipelineOrchestrator",
            () => new FallbackVideoPipelineOrchestrator());

        RegisterDynamicSingleton<IAudioNoiseSuppressionService>(
            services,
            "MirrorCamera.AudioEngine",
            "MirrorCamera.AudioEngine.AudioNoiseSuppressionService",
            () => new FallbackAudioService());

        RegisterDynamicSingleton<IPresetProfileService>(
            services,
            "MirrorCamera.Infrastructure",
            "MirrorCamera.Infrastructure.JsonPresetProfileService",
            () => new FallbackPresetProfileService());

        RegisterDynamicSingleton<IAppSettingsService>(
            services,
            "MirrorCamera.Infrastructure",
            "MirrorCamera.Infrastructure.JsonAppSettingsService",
            () => new FallbackAppSettingsService());

        services.AddSingleton<ISystemTrayService, SystemTrayService>();
        services.AddSingleton<ViewModels.MainViewModel>();

        return services.BuildServiceProvider();
    }

    private static void RegisterDynamicSingleton<TInterface>(
        IServiceCollection services,
        string assemblySimpleName,
        string preferredFullTypeName,
        Func<TInterface> fallbackFactory)
        where TInterface : class
    {
        services.AddSingleton<TInterface>(sp =>
        {
            try
            {
                Type? resolvedType = Type.GetType($"{preferredFullTypeName}, {assemblySimpleName}", throwOnError: false);
                if (resolvedType is null)
                {
                    Assembly asm = Assembly.Load(new AssemblyName(assemblySimpleName));
                    resolvedType = asm
                        .GetExportedTypes()
                        .FirstOrDefault(t => t is { IsClass: true, IsAbstract: false } && typeof(TInterface).IsAssignableFrom(t));
                }

                if (resolvedType is not null)
                {
                    return (TInterface)ActivatorUtilities.CreateInstance(sp, resolvedType);
                }
            }
            catch
            {
                // Fall back gracefully if assembly is not yet built or fails in design/headless mode
            }

            return fallbackFactory();
        });
    }

    private sealed class FallbackVirtualCameraPublisher : IVirtualCameraPublisher
    {
        public bool IsPublishing { get; private set; }
        public int ActiveConsumerCount => 0;
        public void StartPublishing(int width, int height, int fps) => IsPublishing = true;
        public void PublishFrame(in VideoFrameBuffer cleanProcessedBgraFrame) { }
        public void StopPublishing() => IsPublishing = false;
        public void Dispose() => IsPublishing = false;
    }

    private sealed class FallbackVirtualCameraInstaller : IVirtualCameraInstaller
    {
        public string FilterDllPath => Path.Combine(AppContext.BaseDirectory, MirrorCamShmConstants.FilterDllFileName);

        public VirtualCameraStatus GetStatus() => new(
            VirtualCameraState.NotRegistered,
            File.Exists(FilterDllPath),
            false,
            "None",
            0,
            "Virtual camera module initializing");

        public Task<VirtualCameraDiagnosticsReport> RunDiagnosticsAsync(CancellationToken ct = default)
        {
            var status = GetStatus();
            IReadOnlyList<DiagnosticCheckItem> checks =
            [
                new("dll", "Native Virtual Camera DLL", status.IsFilterBinaryPresent ? DiagnosticCheckSeverity.Pass : DiagnosticCheckSeverity.Warning, FilterDllPath),
                new("dshow", "DirectShow Registration", DiagnosticCheckSeverity.Warning, "Not yet registered", "Click Register Virtual Camera above.")
            ];
            return Task.FromResult(new VirtualCameraDiagnosticsReport(DateTimeOffset.UtcNow, status, checks, false, false));
        }

        public Task<(bool Success, string Message)> RegisterVirtualCameraAsync(VirtualCameraRegistrationScope scope = VirtualCameraRegistrationScope.CurrentUserNoAdmin, CancellationToken ct = default) =>
            Task.FromResult((false, "VirtualCam backend assembly not loaded."));

        public Task<(bool Success, string Message)> UnregisterVirtualCameraAsync(bool includeSystemWideIfElevated = true, CancellationToken ct = default) =>
            Task.FromResult((false, "VirtualCam backend assembly not loaded."));
    }

    private sealed class FallbackCameraCaptureService : ICameraCaptureService
    {
        public bool IsCapturing { get; private set; }
        public CameraDeviceInfo? ActiveDevice { get; private set; }
        public CameraCapability? ActiveCapability { get; private set; }
        public event EventHandler<VideoFrameBuffer>? RawFrameArrived { add { } remove { } }
        public event EventHandler<string>? CaptureError { add { } remove { } }

        public Task<IReadOnlyList<CameraDeviceInfo>> EnumerateCamerasAsync(CancellationToken ct = default)
        {
            IReadOnlyList<CameraDeviceInfo> list =
            [
                new("synthetic://studio-test", 0, "MirrorCamera Built-in Test Pattern (Demo)", [new(1280, 720, 30), new(1920, 1080, 30)])
            ];
            return Task.FromResult(list);
        }

        public Task StartCaptureAsync(string deviceId, CameraCapability capability, CancellationToken ct = default)
        {
            IsCapturing = true;
            ActiveCapability = capability;
            return Task.CompletedTask;
        }

        public Task StopCaptureAsync(CancellationToken ct = default)
        {
            IsCapturing = false;
            return Task.CompletedTask;
        }

        public void Dispose() => IsCapturing = false;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class FallbackVideoEffectsProcessor : IVideoEffectsProcessor
    {
        public void ApplyTransform(in VideoFrameBuffer source, in VideoFrameBuffer destination, TransformSettings settings) { }
        public void ApplyVideoDenoise(in VideoFrameBuffer frameInPlace, VideoDenoiseSettings settings) { }
        public void ApplyColorAndLighting(in VideoFrameBuffer frameInPlace, ColorLightingSettings settings) { }
        public void ComposeSplitPreview(in VideoFrameBuffer rawAlignedFrame, in VideoFrameBuffer processedFrame, in VideoFrameBuffer previewDestination, PreviewComparisonSettings comparison) { }
        public void ResetTemporalHistory() { }
        public void Dispose() { }
    }

    private sealed class FallbackBackgroundSegmentationService : IBackgroundSegmentationService
    {
        public bool IsModelReady => true;
        public bool IsAiModelDownloaded => false;
        public string ExecutionProviderName => "Fallback";
        public string EngineStatusText => "Adaptive Matte (Standby)";
        public double LastInferenceMs => 0;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> DownloadModelAsync(IProgress<double>? progress = null, CancellationToken ct = default) => Task.FromResult(false);
        public void ApplyBackgroundEffect(in VideoFrameBuffer frameInPlace, BackgroundSettings settings) { }
        public void ResetTemporalState() { }
        public void Dispose() { }
    }

    private sealed class FallbackVideoPipelineOrchestrator : IVideoPipelineOrchestrator
    {
        public bool IsRunning { get; private set; }
        public bool IsVirtualCameraEnabled { get; set; }
        public StudioEffectState CurrentEffectState { get; private set; } = StudioEffectState.Default;
        public FrameMetrics LatestMetrics { get; } = new(0, 0, 0, 0, 0, 1280, 720, 0);
        public event EventHandler<FrameRenderedEventArgs>? FrameRendered { add { } remove { } }
        public event EventHandler<string>? PipelineStatusChanged { add { } remove { } }
        public void UpdateEffectState(StudioEffectState newState) => CurrentEffectState = newState;
        public Task StartAsync(string cameraDeviceId, CameraCapability capability, CancellationToken ct = default) { IsRunning = true; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken ct = default) { IsRunning = false; return Task.CompletedTask; }
        public Task<string> SaveSnapshotAsync(string directoryPath, CancellationToken ct = default) => Task.FromResult(string.Empty);
        public void Dispose() => IsRunning = false;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class FallbackAudioService : IAudioNoiseSuppressionService
    {
        public bool IsRunning { get; private set; }
        public AudioDenoiseSettings CurrentSettings { get; private set; } = new();
        public event EventHandler<AudioMeterReading>? MeterUpdated { add { } remove { } }
        public IReadOnlyList<AudioDeviceInfo> EnumerateInputDevices() => [];
        public IReadOnlyList<AudioDeviceInfo> EnumerateOutputDevices() => [];
        public void ApplySettings(AudioDenoiseSettings settings) => CurrentSettings = settings;
        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;
        public Task PlayTestMonitorLoopbackAsync(TimeSpan duration, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() => IsRunning = false;
    }

    private sealed class FallbackPresetProfileService : IPresetProfileService
    {
        private readonly List<StudioProfile> _profiles =
        [
            new("builtin-studio-default", "Studio Default", "IconSparkleAi", true, new TransformSettings(), new BackgroundSettings(), new VideoDenoiseSettings(), new ColorLightingSettings(), new AudioDenoiseSettings(), DateTimeOffset.UtcNow)
        ];

        public Task<IReadOnlyList<StudioProfile>> GetProfilesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StudioProfile>>(_profiles);

        public Task<StudioProfile> SaveUserProfileAsync(string name, StudioEffectState videoState, AudioDenoiseSettings audioState, string? existingId = null, CancellationToken ct = default)
        {
            var profile = new StudioProfile(existingId ?? Guid.NewGuid().ToString("N"), name, "IconSliders", false, videoState.Transform, videoState.Background, videoState.VideoDenoise, videoState.ColorLighting, audioState, DateTimeOffset.UtcNow);
            _profiles.Add(profile);
            return Task.FromResult(profile);
        }

        public Task DeleteUserProfileAsync(string profileId, CancellationToken ct = default)
        {
            _profiles.RemoveAll(p => !p.IsBuiltIn && p.Id == profileId);
            return Task.CompletedTask;
        }
    }

    private sealed class FallbackAppSettingsService : IAppSettingsService
    {
        private AppPreferences _prefs = AppPreferences.CreateDefault();
        public Task<AppPreferences> LoadAsync(CancellationToken ct = default) => Task.FromResult(_prefs);
        public Task SaveAsync(AppPreferences preferences, CancellationToken ct = default) { _prefs = preferences; return Task.CompletedTask; }
    }
}
