using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using MirrorCamera.App.Services;
using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;

namespace MirrorCamera.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly ICameraCaptureService _cameraService;
    private readonly IVideoPipelineOrchestrator _pipeline;
    private readonly IBackgroundSegmentationService _aiService;
    private readonly IVirtualCameraPublisher _vcamPublisher;
    private readonly IVirtualCameraInstaller _vcamInstaller;
    private readonly IAudioNoiseSuppressionService _audioService;
    private readonly IPresetProfileService _presetService;
    private readonly IAppSettingsService _settingsService;
    private readonly ISystemTrayService _trayService;

    private readonly object _frameLock = new();
    private byte[] _latestFramePixels = [];
    private int _latestWidth;
    private int _latestHeight;
    private int _latestStride;
    private int _uiRenderPending;
    private long _lastTelemetryUpdateTick;
    private bool _suppressEffectPush;
    private bool _suppressCameraRestart;
    private bool _disposed;

    private DispatcherTimer? _statusPollTimer;
    private DispatcherTimer? _toastDismissTimer;
    private DispatcherTimer? _resourceTimer;
    private SystemResourceMonitor? _resourceMonitor;

    public MainViewModel(
        ICameraCaptureService cameraService,
        IVideoPipelineOrchestrator pipeline,
        IBackgroundSegmentationService aiService,
        IVirtualCameraPublisher vcamPublisher,
        IVirtualCameraInstaller vcamInstaller,
        IAudioNoiseSuppressionService audioService,
        IPresetProfileService presetService,
        IAppSettingsService settingsService,
        ISystemTrayService trayService)
    {
        _cameraService = cameraService;
        _pipeline = pipeline;
        _aiService = aiService;
        _vcamPublisher = vcamPublisher;
        _vcamInstaller = vcamInstaller;
        _audioService = audioService;
        _presetService = presetService;
        _settingsService = settingsService;
        _trayService = trayService;

        RefreshDevicesCommand = new AsyncRelayCommand(RefreshAllDevicesAsync);
        OpenSavePresetCommand = new RelayCommand(() =>
        {
            NewPresetName = SelectedProfile is { IsBuiltIn: false } p ? p.Name : "My Studio Look";
            IsSavePresetPopupOpen = true;
        });
        CancelSavePresetCommand = new RelayCommand(() => IsSavePresetPopupOpen = false);
        ConfirmSavePresetCommand = new AsyncRelayCommand(SaveUserPresetAsync);
        DeleteSelectedPresetCommand = new AsyncRelayCommand(DeleteSelectedPresetAsync, () => SelectedProfile is { IsBuiltIn: false });
        ResetAllEffectsCommand = new RelayCommand(ResetAllToDefault);

        Rotate90Command = new RelayCommand(CycleRotation90);
        ResetPtzCommand = new RelayCommand(ResetPtz);
        ResetColorCommand = new RelayCommand(ResetColor);
        SelectColorSwatchCommand = new RelayCommand<string>(hex =>
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                SolidColorHex = hex;
                if (BackgroundMode != BackgroundEffectMode.SolidColor)
                {
                    BackgroundMode = BackgroundEffectMode.SolidColor;
                }
            }
        });
        BrowseCustomImageCommand = new RelayCommand(BrowseCustomBackground);
        DownloadOrReloadAiModelCommand = new AsyncRelayCommand(DownloadOrReloadAiModelAsync);

        SaveSnapshotCommand = new AsyncRelayCommand(SaveSnapshotAsync);
        DismissToastCommand = new RelayCommand(() => IsToastVisible = false);

        RunVoiceCheckCommand = new AsyncRelayCommand(Run5SecondVoiceCheckAsync);

        RegisterCurrentUserVCamCommand = new AsyncRelayCommand(() => RegisterVirtualCamAsync(VirtualCameraRegistrationScope.CurrentUserNoAdmin));
        RegisterSystemWideVCamCommand = new AsyncRelayCommand(() => RegisterVirtualCamAsync(VirtualCameraRegistrationScope.SystemWideAdmin));
        UnregisterVCamCommand = new AsyncRelayCommand(UnregisterVirtualCamAsync);
        RunDiagnosticsCommand = new AsyncRelayCommand(RefreshDiagnosticsAsync);

        JumpToMicTabCommand = new RelayCommand(() => SelectedInspectorTabIndex = 3);
        JumpToVCamTabCommand = new RelayCommand(() => SelectedInspectorTabIndex = 4);
        MinimizeToTrayCommand = new RelayCommand(() => RequestHideToTray?.Invoke(this, EventArgs.Empty));

        _pipeline.FrameRendered += OnPipelineFrameRendered;
        _pipeline.PipelineStatusChanged += (_, msg) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() => PipelineStatusMessage = msg);
        };
        _audioService.MeterUpdated += OnAudioMeterUpdated;

        WireTrayEvents();
    }

    public event EventHandler? RequestShowWindow;
    public event EventHandler? RequestHideToTray;
    public event EventHandler? RequestExplicitExit;
    public event EventHandler<bool>? ScreenOverlayVisibilityChanged;

    // Collections
    public ObservableCollection<CameraDeviceInfo> Cameras { get; } = [];
    public ObservableCollection<CameraCapability> AvailableCapabilities { get; } = [];
    public ObservableCollection<StudioProfile> Profiles { get; } = [];
    public ObservableCollection<AudioDeviceInfo> AudioInputs { get; } = [];
    public ObservableCollection<AudioDeviceInfo> AudioOutputs { get; } = [];
    public ObservableCollection<DiagnosticCheckItem> DiagnosticChecks { get; } = [];

    public IReadOnlyList<string> ColorSwatches { get; } =
    [
        "#0F172A", "#1E293B", "#18181B", "#1E1B4B",
        "#064E3B", "#3B0764", "#334155", "#CBD5E1"
    ];

    // Commands
    public IAsyncRelayCommand RefreshDevicesCommand { get; }
    public IRelayCommand OpenSavePresetCommand { get; }
    public IRelayCommand CancelSavePresetCommand { get; }
    public IAsyncRelayCommand ConfirmSavePresetCommand { get; }
    public IAsyncRelayCommand DeleteSelectedPresetCommand { get; }
    public IRelayCommand ResetAllEffectsCommand { get; }

    public IRelayCommand Rotate90Command { get; }
    public IRelayCommand ResetPtzCommand { get; }
    public IRelayCommand ResetColorCommand { get; }
    public IRelayCommand<string> SelectColorSwatchCommand { get; }
    public IRelayCommand BrowseCustomImageCommand { get; }
    public IAsyncRelayCommand DownloadOrReloadAiModelCommand { get; }

    public IAsyncRelayCommand SaveSnapshotCommand { get; }
    public IRelayCommand DismissToastCommand { get; }

    public IAsyncRelayCommand RunVoiceCheckCommand { get; }

    public IAsyncRelayCommand RegisterCurrentUserVCamCommand { get; }
    public IAsyncRelayCommand RegisterSystemWideVCamCommand { get; }
    public IAsyncRelayCommand UnregisterVCamCommand { get; }
    public IAsyncRelayCommand RunDiagnosticsCommand { get; }

    public IRelayCommand JumpToMicTabCommand { get; }
    public IRelayCommand JumpToVCamTabCommand { get; }
    public IRelayCommand MinimizeToTrayCommand { get; }

    // Header & Viewport Bindable State
    private WriteableBitmap? _previewBitmap;
    public WriteableBitmap? PreviewBitmap
    {
        get => _previewBitmap;
        private set => SetProperty(ref _previewBitmap, value);
    }

    private bool _hasLiveFrame;
    public bool HasLiveFrame
    {
        get => _hasLiveFrame;
        private set => SetProperty(ref _hasLiveFrame, value);
    }

    private string _pipelineStatusMessage = "Initializing MirrorCamera Studio...";
    public string PipelineStatusMessage
    {
        get => _pipelineStatusMessage;
        set => SetProperty(ref _pipelineStatusMessage, value);
    }

    private int _selectedInspectorTabIndex;
    public int SelectedInspectorTabIndex
    {
        get => _selectedInspectorTabIndex;
        set
        {
            if (SetProperty(ref _selectedInspectorTabIndex, value) && value == 4)
            {
                _ = RefreshDiagnosticsAsync();
            }
        }
    }

    private CameraDeviceInfo? _selectedCamera;
    public CameraDeviceInfo? SelectedCamera
    {
        get => _selectedCamera;
        set
        {
            if (SetProperty(ref _selectedCamera, value) && value is not null)
            {
                PopulateCapabilitiesForCamera(value);
                if (!_suppressCameraRestart)
                {
                    _ = RestartCameraStreamAsync();
                }
            }
        }
    }

    private CameraCapability? _selectedCapability;
    public CameraCapability? SelectedCapability
    {
        get => _selectedCapability;
        set
        {
            if (SetProperty(ref _selectedCapability, value) && value is not null)
            {
                ResolutionPillText = $"{value.Width}×{value.Height}";
                if (!_suppressCameraRestart)
                {
                    _ = RestartCameraStreamAsync();
                }
            }
        }
    }

    private StudioProfile? _selectedProfile;
    public StudioProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                DeleteSelectedPresetCommand.NotifyCanExecuteChanged();
                if (value is not null && !_suppressEffectPush)
                {
                    ApplyProfile(value);
                }
            }
        }
    }

    private bool _isSavePresetPopupOpen;
    public bool IsSavePresetPopupOpen
    {
        get => _isSavePresetPopupOpen;
        set => SetProperty(ref _isSavePresetPopupOpen, value);
    }

    private string _newPresetName = "My Studio Look";
    public string NewPresetName
    {
        get => _newPresetName;
        set => SetProperty(ref _newPresetName, value);
    }

    // Telemetry Pills
    private string _resolutionPillText = "1280×720";
    public string ResolutionPillText
    {
        get => _resolutionPillText;
        private set => SetProperty(ref _resolutionPillText, value);
    }

    private string _fpsLatencyPillText = "30.0 FPS · -- ms";
    public string FpsLatencyPillText
    {
        get => _fpsLatencyPillText;
        private set => SetProperty(ref _fpsLatencyPillText, value);
    }

    private string _systemCostPillText = "CPU -- · GPU --";
    public string SystemCostPillText
    {
        get => _systemCostPillText;
        private set => SetProperty(ref _systemCostPillText, value);
    }

    private string _micStatusPillText = "Mic Off";
    public string MicStatusPillText
    {
        get => _micStatusPillText;
        private set => SetProperty(ref _micStatusPillText, value);
    }

    private string _vcamPillText = "Virtual Cam";
    public string VCamPillText
    {
        get => _vcamPillText;
        private set => SetProperty(ref _vcamPillText, value);
    }

    private bool _isVCamRegistered;
    public bool IsVCamRegistered
    {
        get => _isVCamRegistered;
        private set => SetProperty(ref _isVCamRegistered, value);
    }

    private bool _isVCamStreaming = true;
    public bool IsVCamStreaming
    {
        get => _isVCamStreaming;
        set
        {
            if (SetProperty(ref _isVCamStreaming, value))
            {
                _pipeline.IsVirtualCameraEnabled = value;
                RefreshVirtualCamBanner();
                SyncTrayState();
                _ = PersistPreferencesAsync();
                _ = RefreshDiagnosticsDelayedAsync();
            }
        }
    }

    private async Task RefreshDiagnosticsDelayedAsync()
    {
        await Task.Delay(180);
        if (!_disposed)
        {
            await RefreshDiagnosticsAsync();
        }
    }

    // Before / After Comparison & Toast
    private bool _isSplitCompareEnabled;
    public bool IsSplitCompareEnabled
    {
        get => _isSplitCompareEnabled;
        set
        {
            if (SetProperty(ref _isSplitCompareEnabled, value))
            {
                PushVideoEffectState();
            }
        }
    }

    private bool _isScreenOverlayEnabled;
    public bool IsScreenOverlayEnabled
    {
        get => _isScreenOverlayEnabled;
        set
        {
            if (SetProperty(ref _isScreenOverlayEnabled, value))
            {
                if (_trayService is SystemTrayService concreteTray)
                {
                    concreteTray.UpdateScreenOverlayState(value);
                }
                ScreenOverlayVisibilityChanged?.Invoke(this, value);
            }
        }
    }

    private double _splitRatio = 0.5;
    public double SplitRatio
    {
        get => _splitRatio;
        set
        {
            double clamped = Math.Clamp(value, 0.05, 0.95);
            if (SetProperty(ref _splitRatio, clamped))
            {
                PushVideoEffectState();
            }
        }
    }

    private bool _isPeekRawActive;
    public bool IsPeekRawActive
    {
        get => _isPeekRawActive;
        set
        {
            if (SetProperty(ref _isPeekRawActive, value))
            {
                PushVideoEffectState();
            }
        }
    }

    private bool _isToastVisible;
    public bool IsToastVisible
    {
        get => _isToastVisible;
        set => SetProperty(ref _isToastVisible, value);
    }

    private string _toastMessage = string.Empty;
    public string ToastMessage
    {
        get => _toastMessage;
        set => SetProperty(ref _toastMessage, value);
    }

    // Tab 1: Background AI
    private BackgroundEffectMode _backgroundMode = BackgroundEffectMode.Off;
    public BackgroundEffectMode BackgroundMode
    {
        get => _backgroundMode;
        set
        {
            if (SetProperty(ref _backgroundMode, value))
            {
                OnPropertyChanged(nameof(IsQuickBlurActive));
                PushVideoEffectState();
                SyncTrayState();
            }
        }
    }

    public bool IsQuickBlurActive
    {
        get => BackgroundMode is BackgroundEffectMode.Blur or BackgroundEffectMode.PortraitBokeh;
        set
        {
            BackgroundMode = value ? BackgroundEffectMode.PortraitBokeh : BackgroundEffectMode.Off;
        }
    }

    private double _blurStrength = 55.0;
    public double BlurStrength
    {
        get => _blurStrength;
        set { if (SetProperty(ref _blurStrength, Math.Clamp(value, 0, 100))) PushVideoEffectState(); }
    }

    private double _edgeSoftness = 35.0;
    public double EdgeSoftness
    {
        get => _edgeSoftness;
        set { if (SetProperty(ref _edgeSoftness, Math.Clamp(value, 0, 100))) PushVideoEffectState(); }
    }

    private double _dimStrength = 60.0;
    public double DimStrength
    {
        get => _dimStrength;
        set { if (SetProperty(ref _dimStrength, Math.Clamp(value, 0, 100))) PushVideoEffectState(); }
    }

    private string _solidColorHex = "#1E293B";
    public string SolidColorHex
    {
        get => _solidColorHex;
        set { if (SetProperty(ref _solidColorHex, value)) PushVideoEffectState(); }
    }

    private string? _customImagePath;
    public string? CustomImagePath
    {
        get => _customImagePath;
        set
        {
            if (SetProperty(ref _customImagePath, value))
            {
                OnPropertyChanged(nameof(CustomImageDisplayName));
                PushVideoEffectState();
            }
        }
    }

    public string CustomImageDisplayName =>
        string.IsNullOrWhiteSpace(_customImagePath) ? "No background image selected" : Path.GetFileName(_customImagePath);

    private string _aiEngineBadgeText = "AI Ready";
    public string AiEngineBadgeText
    {
        get => _aiEngineBadgeText;
        private set => SetProperty(ref _aiEngineBadgeText, value);
    }

    private bool _isAiModelDownloaded = true;
    public bool IsAiModelDownloaded
    {
        get => _isAiModelDownloaded;
        private set => SetProperty(ref _isAiModelDownloaded, value);
    }

    private bool _isAiDownloading;
    public bool IsAiDownloading
    {
        get => _isAiDownloading;
        private set => SetProperty(ref _isAiDownloading, value);
    }

    private double _aiDownloadProgress;
    public double AiDownloadProgress
    {
        get => _aiDownloadProgress;
        private set => SetProperty(ref _aiDownloadProgress, value);
    }

    // Tab 2: Mirror & Digital PTZ
    private bool _mirrorHorizontal = true;
    public bool MirrorHorizontal
    {
        get => _mirrorHorizontal;
        set
        {
            if (SetProperty(ref _mirrorHorizontal, value))
            {
                PushVideoEffectState();
                SyncTrayState();
            }
        }
    }

    private bool _mirrorVertical;
    public bool MirrorVertical
    {
        get => _mirrorVertical;
        set { if (SetProperty(ref _mirrorVertical, value)) PushVideoEffectState(); }
    }

    private RotationAngle _rotation = RotationAngle.Deg0;
    public RotationAngle Rotation
    {
        get => _rotation;
        set
        {
            if (SetProperty(ref _rotation, value))
            {
                OnPropertyChanged(nameof(RotationBadgeText));
                OnPropertyChanged(nameof(IsPtzModified));
                OnPropertyChanged(nameof(PtzSummaryBadge));
                PushVideoEffectState();
            }
        }
    }

    public string RotationBadgeText => $"{(int)Rotation}°";

    private double _zoom = 1.0;
    public double Zoom
    {
        get => _zoom;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 2), 1.0, 4.0);
            if (SetProperty(ref _zoom, clamped))
            {
                if (clamped <= 1.01)
                {
                    _panX = 0.0;
                    _panY = 0.0;
                    OnPropertyChanged(nameof(PanX));
                    OnPropertyChanged(nameof(PanY));
                }
                OnPropertyChanged(nameof(IsPtzModified));
                OnPropertyChanged(nameof(PtzSummaryBadge));
                PushVideoEffectState();
            }
        }
    }

    private double _panX;
    public double PanX
    {
        get => _panX;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 3), -1.0, 1.0);
            if (SetProperty(ref _panX, clamped))
            {
                OnPropertyChanged(nameof(IsPtzModified));
                PushVideoEffectState();
            }
        }
    }

    private double _panY;
    public double PanY
    {
        get => _panY;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 3), -1.0, 1.0);
            if (SetProperty(ref _panY, clamped))
            {
                OnPropertyChanged(nameof(IsPtzModified));
                PushVideoEffectState();
            }
        }
    }

    public bool IsPtzModified =>
        Zoom > 1.01 || Math.Abs(PanX) > 0.01 || Math.Abs(PanY) > 0.01 || Rotation != RotationAngle.Deg0;

    public string PtzSummaryBadge =>
        Rotation == RotationAngle.Deg0 ? $"{Zoom:F2}× Zoom" : $"{Zoom:F2}× · {(int)Rotation}°";

    // Tab 3: Video Denoise & Color Lighting Studio
    private bool _videoDenoiseEnabled;
    public bool VideoDenoiseEnabled
    {
        get => _videoDenoiseEnabled;
        set { if (SetProperty(ref _videoDenoiseEnabled, value)) PushVideoEffectState(); }
    }

    private VideoDenoisePreset _videoDenoisePreset = VideoDenoisePreset.Balanced;
    public VideoDenoisePreset VideoDenoisePreset
    {
        get => _videoDenoisePreset;
        set
        {
            if (SetProperty(ref _videoDenoisePreset, value))
            {
                if (!_suppressEffectPush)
                {
                    _suppressEffectPush = true;
                    switch (value)
                    {
                        case VideoDenoisePreset.Off:
                            VideoDenoiseEnabled = false;
                            break;
                        case VideoDenoisePreset.Light:
                            VideoDenoiseEnabled = true;
                            TemporalDenoiseStrength = 28;
                            SpatialDenoiseStrength = 20;
                            break;
                        case VideoDenoisePreset.Balanced:
                            VideoDenoiseEnabled = true;
                            TemporalDenoiseStrength = 48;
                            SpatialDenoiseStrength = 38;
                            break;
                        case VideoDenoisePreset.AggressiveLowLight:
                            VideoDenoiseEnabled = true;
                            TemporalDenoiseStrength = 76;
                            SpatialDenoiseStrength = 64;
                            break;
                    }
                    _suppressEffectPush = false;
                    PushVideoEffectState();
                }
            }
        }
    }

    private double _temporalDenoiseStrength = 48.0;
    public double TemporalDenoiseStrength
    {
        get => _temporalDenoiseStrength;
        set
        {
            if (SetProperty(ref _temporalDenoiseStrength, Math.Clamp(value, 0, 100)))
            {
                if (!_suppressEffectPush && _videoDenoisePreset != VideoDenoisePreset.Custom)
                {
                    _videoDenoisePreset = VideoDenoisePreset.Custom;
                    OnPropertyChanged(nameof(VideoDenoisePreset));
                }
                PushVideoEffectState();
            }
        }
    }

    private double _spatialDenoiseStrength = 38.0;
    public double SpatialDenoiseStrength
    {
        get => _spatialDenoiseStrength;
        set
        {
            if (SetProperty(ref _spatialDenoiseStrength, Math.Clamp(value, 0, 100)))
            {
                if (!_suppressEffectPush && _videoDenoisePreset != VideoDenoisePreset.Custom)
                {
                    _videoDenoisePreset = VideoDenoisePreset.Custom;
                    OnPropertyChanged(nameof(VideoDenoisePreset));
                }
                PushVideoEffectState();
            }
        }
    }

    private bool _colorEnabled = true;
    public bool ColorEnabled
    {
        get => _colorEnabled;
        set { if (SetProperty(ref _colorEnabled, value)) PushVideoEffectState(); }
    }

    private double _lowLightBoost;
    public double LowLightBoost
    {
        get => _lowLightBoost;
        set { if (SetProperty(ref _lowLightBoost, Math.Clamp(value, 0, 100))) PushVideoEffectState(); }
    }

    private double _brightness;
    public double Brightness
    {
        get => _brightness;
        set { if (SetProperty(ref _brightness, Math.Clamp(value, -100, 100))) PushVideoEffectState(); }
    }

    private double _contrast;
    public double Contrast
    {
        get => _contrast;
        set { if (SetProperty(ref _contrast, Math.Clamp(value, -100, 100))) PushVideoEffectState(); }
    }

    private double _saturation;
    public double Saturation
    {
        get => _saturation;
        set { if (SetProperty(ref _saturation, Math.Clamp(value, -100, 100))) PushVideoEffectState(); }
    }

    private double _temperature;
    public double Temperature
    {
        get => _temperature;
        set { if (SetProperty(ref _temperature, Math.Clamp(value, -100, 100))) PushVideoEffectState(); }
    }

    private double _tint;
    public double Tint
    {
        get => _tint;
        set { if (SetProperty(ref _tint, Math.Clamp(value, -100, 100))) PushVideoEffectState(); }
    }

    private double _sharpness;
    public double Sharpness
    {
        get => _sharpness;
        set { if (SetProperty(ref _sharpness, Math.Clamp(value, 0, 100))) PushVideoEffectState(); }
    }

    private double _vignette;
    public double Vignette
    {
        get => _vignette;
        set { if (SetProperty(ref _vignette, Math.Clamp(value, 0, 100))) PushVideoEffectState(); }
    }

    // Tab 4: Audio AI Studio
    private AudioDeviceInfo? _selectedAudioInput;
    public AudioDeviceInfo? SelectedAudioInput
    {
        get => _selectedAudioInput;
        set { if (SetProperty(ref _selectedAudioInput, value)) PushAudioSettings(); }
    }

    private AudioDeviceInfo? _selectedAudioOutput;
    public AudioDeviceInfo? SelectedAudioOutput
    {
        get => _selectedAudioOutput;
        set { if (SetProperty(ref _selectedAudioOutput, value)) PushAudioSettings(); }
    }

    private bool _hasVirtualAudioCableDetected;
    public bool HasVirtualAudioCableDetected
    {
        get => _hasVirtualAudioCableDetected;
        private set => SetProperty(ref _hasVirtualAudioCableDetected, value);
    }

    private bool _audioDenoiseEnabled;
    public bool AudioDenoiseEnabled
    {
        get => _audioDenoiseEnabled;
        set
        {
            if (SetProperty(ref _audioDenoiseEnabled, value))
            {
                PushAudioSettings();
                SyncTrayState();
            }
        }
    }

    private double _audioSuppressionStrength = 75.0;
    public double AudioSuppressionStrength
    {
        get => _audioSuppressionStrength;
        set { if (SetProperty(ref _audioSuppressionStrength, Math.Clamp(value, 0, 100))) PushAudioSettings(); }
    }

    private bool _voiceGateEnabled = true;
    public bool VoiceGateEnabled
    {
        get => _voiceGateEnabled;
        set { if (SetProperty(ref _voiceGateEnabled, value)) PushAudioSettings(); }
    }

    private double _voiceGateThresholdDb = -45.0;
    public double VoiceGateThresholdDb
    {
        get => _voiceGateThresholdDb;
        set { if (SetProperty(ref _voiceGateThresholdDb, Math.Clamp(value, -60, -10))) PushAudioSettings(); }
    }

    private bool _highPassFilterEnabled = true;
    public bool HighPassFilterEnabled
    {
        get => _highPassFilterEnabled;
        set { if (SetProperty(ref _highPassFilterEnabled, value)) PushAudioSettings(); }
    }

    private double _makeupGainDb;
    public double MakeupGainDb
    {
        get => _makeupGainDb;
        set { if (SetProperty(ref _makeupGainDb, Math.Clamp(value, -12, 12))) PushAudioSettings(); }
    }

    private bool _monitorLoopbackEnabled;
    public bool MonitorLoopbackEnabled
    {
        get => _monitorLoopbackEnabled;
        set { if (SetProperty(ref _monitorLoopbackEnabled, value)) PushAudioSettings(); }
    }

    private double _inputRmsDb = -60.0;
    public double InputRmsDb
    {
        get => _inputRmsDb;
        private set
        {
            if (SetProperty(ref _inputRmsDb, value))
            {
                OnPropertyChanged(nameof(InputDbText));
            }
        }
    }

    private double _outputRmsDb = -60.0;
    public double OutputRmsDb
    {
        get => _outputRmsDb;
        private set
        {
            if (SetProperty(ref _outputRmsDb, value))
            {
                OnPropertyChanged(nameof(OutputDbText));
            }
        }
    }

    private double _noiseAttenuationDb;
    public double NoiseAttenuationDb
    {
        get => _noiseAttenuationDb;
        private set
        {
            if (SetProperty(ref _noiseAttenuationDb, value))
            {
                OnPropertyChanged(nameof(AttenuationDbText));
            }
        }
    }

    private bool _isVoiceDetected;
    public bool IsVoiceDetected
    {
        get => _isVoiceDetected;
        private set => SetProperty(ref _isVoiceDetected, value);
    }

    public string InputDbText => $"{InputRmsDb:F1} dB";
    public string OutputDbText => $"{OutputRmsDb:F1} dB";
    public string AttenuationDbText => $"-{Math.Abs(NoiseAttenuationDb):F1} dB Noise Removed";

    private bool _isVoiceCheckRunning;
    public bool IsVoiceCheckRunning
    {
        get => _isVoiceCheckRunning;
        private set
        {
            if (SetProperty(ref _isVoiceCheckRunning, value))
            {
                OnPropertyChanged(nameof(VoiceCheckButtonText));
            }
        }
    }

    public string VoiceCheckButtonText =>
        IsVoiceCheckRunning ? "Listening & Playing Clean Voice..." : "5s Voice Check";

    // Tab 5: Virtual Cam & App Preferences
    private string _vcamHeroTitle = "MirrorCamera Virtual Camera";
    public string VCamHeroTitle
    {
        get => _vcamHeroTitle;
        private set => SetProperty(ref _vcamHeroTitle, value);
    }

    private string _vcamHeroSubtitle = "Checking registration status...";
    public string VCamHeroSubtitle
    {
        get => _vcamHeroSubtitle;
        private set => SetProperty(ref _vcamHeroSubtitle, value);
    }

    private string _vcamRegistrationScopeText = "None";
    public string VCamRegistrationScopeText
    {
        get => _vcamRegistrationScopeText;
        private set => SetProperty(ref _vcamRegistrationScopeText, value);
    }

    private int _activeConsumerCount;
    public int ActiveConsumerCount
    {
        get => _activeConsumerCount;
        private set => SetProperty(ref _activeConsumerCount, value);
    }

    private bool _isZoomRunning;
    public bool IsZoomRunning
    {
        get => _isZoomRunning;
        private set => SetProperty(ref _isZoomRunning, value);
    }

    private bool _isTeamsRunning;
    public bool IsTeamsRunning
    {
        get => _isTeamsRunning;
        private set => SetProperty(ref _isTeamsRunning, value);
    }

    private bool _isVCamBusy;
    public bool IsVCamBusy
    {
        get => _isVCamBusy;
        private set => SetProperty(ref _isVCamBusy, value);
    }

    private string _vcamActionFeedback = string.Empty;
    public string VCamActionFeedback
    {
        get => _vcamActionFeedback;
        private set => SetProperty(ref _vcamActionFeedback, value);
    }

    private bool _minimizeToTrayOnClose = true;
    public bool MinimizeToTrayOnClose
    {
        get => _minimizeToTrayOnClose;
        set
        {
            if (SetProperty(ref _minimizeToTrayOnClose, value))
            {
                _ = PersistPreferencesAsync();
            }
        }
    }

    private bool _autoStartVirtualCamera = true;
    public bool AutoStartVirtualCamera
    {
        get => _autoStartVirtualCamera;
        set
        {
            if (SetProperty(ref _autoStartVirtualCamera, value))
            {
                _ = PersistPreferencesAsync();
            }
        }
    }

    public async Task InitializeAsync()
    {
        try
        {
            _trayService.Initialize();

            AppPreferences prefs = await _settingsService.LoadAsync();
            _minimizeToTrayOnClose = prefs.MinimizeToTrayOnClose;
            _autoStartVirtualCamera = prefs.AutoStartVirtualCamera;
            _isVCamStreaming = prefs.AutoStartVirtualCamera;
            OnPropertyChanged(nameof(MinimizeToTrayOnClose));
            OnPropertyChanged(nameof(AutoStartVirtualCamera));
            OnPropertyChanged(nameof(IsVCamStreaming));

            // Initialize AI model in background without blocking UI startup
            _ = InitializeAiEngineAsync();

            // Load presets
            await ReloadProfilesAsync(prefs.ActiveProfileId);

            // Load audio devices & preferences
            PopulateAudioDevices(prefs.EffectiveAudio);

            // Enumerate cameras & start pipeline
            _suppressCameraRestart = true;
            IReadOnlyList<CameraDeviceInfo> cams = await _cameraService.EnumerateCamerasAsync();
            Cameras.Clear();
            foreach (CameraDeviceInfo cam in cams)
            {
                Cameras.Add(cam);
            }

            CameraDeviceInfo? chosenCam = Cameras.FirstOrDefault(c => c.DeviceId == prefs.SelectedCameraId)
                                          ?? Cameras.FirstOrDefault();
            SelectedCamera = chosenCam;

            if (chosenCam is not null)
            {
                CameraCapability? chosenCap = AvailableCapabilities.FirstOrDefault(
                                                  c => c.Width == prefs.PreferredWidth &&
                                                       c.Height == prefs.PreferredHeight &&
                                                       c.Fps == prefs.PreferredFps)
                                              ?? AvailableCapabilities.FirstOrDefault(c => c.Width == 1280 && c.Height == 720)
                                              ?? AvailableCapabilities.FirstOrDefault();
                SelectedCapability = chosenCap;
            }
            _suppressCameraRestart = false;

            _pipeline.IsVirtualCameraEnabled = _isVCamStreaming;
            PushVideoEffectState();

            if (SelectedCamera is not null && SelectedCapability is not null)
            {
                await RestartCameraStreamAsync();
            }
            else
            {
                PipelineStatusMessage = "No camera source available. Click Refresh to rescan.";
            }

            await RefreshDiagnosticsAsync();

            _statusPollTimer = new DispatcherTimer(TimeSpan.FromSeconds(2.0), DispatcherPriority.Background, (_, _) =>
            {
                RefreshVirtualCamBanner();
                RefreshAiStatusBadge();
            }, Application.Current.Dispatcher);
            _statusPollTimer.Start();

            _resourceMonitor = new SystemResourceMonitor();
            _resourceTimer = new DispatcherTimer(TimeSpan.FromSeconds(1.0), DispatcherPriority.Background, (_, _) =>
            {
                if (_resourceMonitor is null || _disposed) return;
                (double cpu, double? gpu) = _resourceMonitor.Sample();
                string gpuStr = gpu.HasValue ? $"{gpu.Value:F0}%" : "--";
                SystemCostPillText = $"CPU {cpu:F0}% · GPU {gpuStr}";
            }, Application.Current.Dispatcher);
            _resourceTimer.Start();

            SyncTrayState();
        }
        catch (Exception ex)
        {
            PipelineStatusMessage = $"Startup warning: {ex.Message}";
        }
    }

    private async Task InitializeAiEngineAsync()
    {
        try
        {
            await _aiService.InitializeAsync();
        }
        catch
        {
            // Handled via fallback inside segmentation service
        }
        Application.Current?.Dispatcher.BeginInvoke(RefreshAiStatusBadge);
    }

    private void RefreshAiStatusBadge()
    {
        IsAiModelDownloaded = _aiService.IsAiModelDownloaded;
        double ms = _aiService.LastInferenceMs;
        AiEngineBadgeText = ms > 0.05
            ? $"{_aiService.EngineStatusText} · {ms:F1} ms"
            : _aiService.EngineStatusText;
    }

    private async Task DownloadOrReloadAiModelAsync()
    {
        if (IsAiDownloading)
        {
            return;
        }

        IsAiDownloading = true;
        AiDownloadProgress = 0;
        try
        {
            var progress = new Progress<double>(p => AiDownloadProgress = Math.Clamp(p * 100.0, 0, 100));
            bool ok = await _aiService.DownloadModelAsync(progress);
            if (ok)
            {
                await _aiService.InitializeAsync();
                ShowToast("AI Segmentation model ready.");
            }
            else
            {
                await _aiService.InitializeAsync();
                ShowToast("Using Adaptive Portrait Matte engine.");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"AI model download failed: {ex.Message}");
        }
        finally
        {
            IsAiDownloading = false;
            RefreshAiStatusBadge();
        }
    }

    private void PopulateCapabilitiesForCamera(CameraDeviceInfo cam)
    {
        AvailableCapabilities.Clear();
        if (cam.Capabilities.Count > 0)
        {
            foreach (CameraCapability cap in cam.Capabilities)
            {
                AvailableCapabilities.Add(cap);
            }
        }
        else
        {
            AvailableCapabilities.Add(new CameraCapability(1280, 720, 30));
            AvailableCapabilities.Add(new CameraCapability(1920, 1080, 30));
        }

        if (SelectedCapability is null || !AvailableCapabilities.Contains(SelectedCapability))
        {
            SelectedCapability = AvailableCapabilities.FirstOrDefault(c => c.Width == 1280 && c.Height == 720)
                                 ?? AvailableCapabilities.FirstOrDefault();
        }
    }

    private async Task RestartCameraStreamAsync()
    {
        if (SelectedCamera is null || SelectedCapability is null)
        {
            return;
        }

        try
        {
            PipelineStatusMessage = $"Connecting to {SelectedCamera.Name} ({SelectedCapability.DisplayLabel})...";
            await _pipeline.StartAsync(SelectedCamera.DeviceId, SelectedCapability);
            PipelineStatusMessage = $"Streaming {SelectedCamera.Name}";
            await PersistPreferencesAsync();
        }
        catch (Exception ex)
        {
            PipelineStatusMessage = $"Camera error: {ex.Message}";
        }
    }

    private async Task RefreshAllDevicesAsync()
    {
        try
        {
            string? prevCamId = SelectedCamera?.DeviceId;
            _suppressCameraRestart = true;
            IReadOnlyList<CameraDeviceInfo> cams = await _cameraService.EnumerateCamerasAsync();
            Cameras.Clear();
            foreach (CameraDeviceInfo c in cams)
            {
                Cameras.Add(c);
            }
            SelectedCamera = Cameras.FirstOrDefault(c => c.DeviceId == prevCamId) ?? Cameras.FirstOrDefault();
            _suppressCameraRestart = false;

            if (SelectedCamera is not null && SelectedCapability is not null)
            {
                await RestartCameraStreamAsync();
            }

            PopulateAudioDevices(BuildAudioSettingsSnapshot());
            await RefreshDiagnosticsAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Device refresh error: {ex.Message}");
        }
    }

    private void OnPipelineFrameRendered(object? sender, FrameRenderedEventArgs e)
    {
        if (_disposed || e.Width <= 0 || e.Height <= 0)
        {
            return;
        }

        ReadOnlySpan<byte> src = e.BgraPixels.Span;
        int required = e.Stride * e.Height;
        if (src.Length < required)
        {
            return;
        }

        lock (_frameLock)
        {
            if (_latestFramePixels.Length != required)
            {
                _latestFramePixels = new byte[required];
            }
            src[..required].CopyTo(_latestFramePixels);
            _latestWidth = e.Width;
            _latestHeight = e.Height;
            _latestStride = e.Stride;
        }

        FrameMetrics metrics = e.Metrics;
        if (Interlocked.CompareExchange(ref _uiRenderPending, 1, 0) == 0)
        {
            Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                Interlocked.Exchange(ref _uiRenderPending, 0);
                RenderLatestFrameOnUiThread(metrics);
            });
        }
    }

    private void RenderLatestFrameOnUiThread(FrameMetrics metrics)
    {
        if (_disposed)
        {
            return;
        }

        int w;
        int h;
        int stride;
        lock (_frameLock)
        {
            w = _latestWidth;
            h = _latestHeight;
            stride = _latestStride;
            if (w <= 0 || h <= 0 || _latestFramePixels.Length < stride * h)
            {
                return;
            }

            if (PreviewBitmap is null || PreviewBitmap.PixelWidth != w || PreviewBitmap.PixelHeight != h)
            {
                PreviewBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            }

            PreviewBitmap.WritePixels(new Int32Rect(0, 0, w, h), _latestFramePixels, stride, 0);
        }

        if (!HasLiveFrame)
        {
            HasLiveFrame = true;
            _ = RefreshDiagnosticsDelayedAsync();
        }

        long now = Environment.TickCount64;
        if (now - _lastTelemetryUpdateTick >= 250)
        {
            _lastTelemetryUpdateTick = now;
            ResolutionPillText = $"{w}×{h}";
            double fps = metrics.OutputFps > 0.1 ? metrics.OutputFps : metrics.CaptureFps;
            FpsLatencyPillText = $"{fps:F1} FPS · {metrics.TotalFrameTimeMs:F1} ms";
            RefreshAiStatusBadge();
        }
    }

    private StudioEffectState BuildVideoStateSnapshot()
    {
        return new StudioEffectState(
            new TransformSettings(MirrorHorizontal, MirrorVertical, Rotation, Zoom, PanX, PanY),
            new BackgroundSettings(BackgroundMode, BlurStrength, EdgeSoftness, DimStrength, SolidColorHex, CustomImagePath),
            new VideoDenoiseSettings(VideoDenoiseEnabled, VideoDenoisePreset, TemporalDenoiseStrength, SpatialDenoiseStrength),
            new ColorLightingSettings(ColorEnabled, Brightness, Contrast, Saturation, Temperature, Tint, LowLightBoost, Sharpness, Vignette),
            new PreviewComparisonSettings(IsSplitCompareEnabled, SplitRatio, IsPeekRawActive));
    }

    private void PushVideoEffectState()
    {
        if (_suppressEffectPush)
        {
            return;
        }
        _pipeline.UpdateEffectState(BuildVideoStateSnapshot());
    }

    private AudioDenoiseSettings BuildAudioSettingsSnapshot()
    {
        return new AudioDenoiseSettings(
            AudioDenoiseEnabled,
            SelectedAudioInput?.DeviceId,
            SelectedAudioOutput?.DeviceId,
            AudioSuppressionStrength,
            VoiceGateEnabled,
            VoiceGateThresholdDb,
            HighPassFilterEnabled,
            MakeupGainDb,
            MonitorLoopbackEnabled);
    }

    private void PopulateAudioDevices(AudioDenoiseSettings savedAudio)
    {
        _suppressEffectPush = true;
        try
        {
            AudioInputs.Clear();
            foreach (AudioDeviceInfo input in _audioService.EnumerateInputDevices())
            {
                AudioInputs.Add(input);
            }

            AudioOutputs.Clear();
            foreach (AudioDeviceInfo output in _audioService.EnumerateOutputDevices())
            {
                AudioOutputs.Add(output);
            }

            HasVirtualAudioCableDetected = AudioOutputs.Any(o => o.IsVirtualCableHint);

            SelectedAudioInput = AudioInputs.FirstOrDefault(i => i.DeviceId == savedAudio.InputDeviceId)
                                 ?? AudioInputs.FirstOrDefault();

            SelectedAudioOutput = AudioOutputs.FirstOrDefault(o => o.DeviceId == savedAudio.OutputDeviceId)
                                  ?? AudioOutputs.FirstOrDefault(o => o.IsVirtualCableHint)
                                  ?? AudioOutputs.FirstOrDefault();

            _audioDenoiseEnabled = savedAudio.Enabled;
            _audioSuppressionStrength = savedAudio.SuppressionStrength;
            _voiceGateEnabled = savedAudio.VoiceGateEnabled;
            _voiceGateThresholdDb = savedAudio.VoiceGateThresholdDb;
            _highPassFilterEnabled = savedAudio.HighPassFilterEnabled;
            _makeupGainDb = savedAudio.MakeupGainDb;
            _monitorLoopbackEnabled = savedAudio.MonitorLoopbackEnabled;

            OnPropertyChanged(nameof(AudioDenoiseEnabled));
            OnPropertyChanged(nameof(AudioSuppressionStrength));
            OnPropertyChanged(nameof(VoiceGateEnabled));
            OnPropertyChanged(nameof(VoiceGateThresholdDb));
            OnPropertyChanged(nameof(HighPassFilterEnabled));
            OnPropertyChanged(nameof(MakeupGainDb));
            OnPropertyChanged(nameof(MonitorLoopbackEnabled));
        }
        finally
        {
            _suppressEffectPush = false;
        }

        PushAudioSettings();
    }

    private void PushAudioSettings()
    {
        if (_suppressEffectPush)
        {
            return;
        }

        AudioDenoiseSettings settings = BuildAudioSettingsSnapshot();
        try
        {
            _audioService.ApplySettings(settings);
            if (settings.Enabled && !_audioService.IsRunning)
            {
                _audioService.Start();
            }
            else if (!settings.Enabled && _audioService.IsRunning)
            {
                _audioService.Stop();
                InputRmsDb = -60;
                OutputRmsDb = -60;
                NoiseAttenuationDb = 0;
                IsVoiceDetected = false;
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Audio engine notice: {ex.Message}");
        }

        MicStatusPillText = settings.Enabled ? "Mic AI On" : "Mic Off";
        _ = PersistPreferencesAsync();
    }

    private void OnAudioMeterUpdated(object? sender, AudioMeterReading reading)
    {
        Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            InputRmsDb = reading.InputRmsDb;
            OutputRmsDb = reading.OutputRmsDb;
            NoiseAttenuationDb = reading.NoiseAttenuationDb;
            IsVoiceDetected = reading.IsVoiceDetected;
        });
    }

    private async Task Run5SecondVoiceCheckAsync()
    {
        if (IsVoiceCheckRunning)
        {
            return;
        }

        IsVoiceCheckRunning = true;
        try
        {
            if (!AudioDenoiseEnabled)
            {
                AudioDenoiseEnabled = true;
            }
            await _audioService.PlayTestMonitorLoopbackAsync(TimeSpan.FromSeconds(5.0));
        }
        catch (Exception ex)
        {
            ShowToast($"Voice check error: {ex.Message}");
        }
        finally
        {
            IsVoiceCheckRunning = false;
        }
    }

    private async Task ReloadProfilesAsync(string? preferredProfileId)
    {
        IReadOnlyList<StudioProfile> list = await _presetService.GetProfilesAsync();
        Profiles.Clear();
        foreach (StudioProfile p in list)
        {
            Profiles.Add(p);
        }

        StudioProfile? match = Profiles.FirstOrDefault(p => p.Id == preferredProfileId)
                               ?? Profiles.FirstOrDefault();
        if (match is not null)
        {
            SelectedProfile = match;
        }
    }

    private void ApplyProfile(StudioProfile profile)
    {
        _suppressEffectPush = true;
        try
        {
            _mirrorHorizontal = profile.Transform.MirrorHorizontal;
            _mirrorVertical = profile.Transform.MirrorVertical;
            _rotation = profile.Transform.Rotation;
            _zoom = profile.Transform.Zoom;
            _panX = profile.Transform.PanX;
            _panY = profile.Transform.PanY;

            _backgroundMode = profile.Background.Mode;
            _blurStrength = profile.Background.BlurStrength;
            _edgeSoftness = profile.Background.EdgeSoftness;
            _dimStrength = profile.Background.DimStrength;
            _solidColorHex = profile.Background.SolidColorHex;
            if (!string.IsNullOrWhiteSpace(profile.Background.CustomImagePath))
            {
                _customImagePath = profile.Background.CustomImagePath;
            }

            _videoDenoiseEnabled = profile.VideoDenoise.Enabled;
            _videoDenoisePreset = profile.VideoDenoise.Preset;
            _temporalDenoiseStrength = profile.VideoDenoise.TemporalStrength;
            _spatialDenoiseStrength = profile.VideoDenoise.SpatialStrength;

            _colorEnabled = profile.ColorLighting.Enabled;
            _brightness = profile.ColorLighting.Brightness;
            _contrast = profile.ColorLighting.Contrast;
            _saturation = profile.ColorLighting.Saturation;
            _temperature = profile.ColorLighting.Temperature;
            _tint = profile.ColorLighting.Tint;
            _lowLightBoost = profile.ColorLighting.LowLightBoost;
            _sharpness = profile.ColorLighting.Sharpness;
            _vignette = profile.ColorLighting.Vignette;

            _audioDenoiseEnabled = profile.AudioDenoise.Enabled;
            _audioSuppressionStrength = profile.AudioDenoise.SuppressionStrength;
            _voiceGateEnabled = profile.AudioDenoise.VoiceGateEnabled;
            _voiceGateThresholdDb = profile.AudioDenoise.VoiceGateThresholdDb;
            _highPassFilterEnabled = profile.AudioDenoise.HighPassFilterEnabled;
            _makeupGainDb = profile.AudioDenoise.MakeupGainDb;

            OnPropertyChanged(string.Empty); // Refresh all bound controls cleanly
        }
        finally
        {
            _suppressEffectPush = false;
        }

        PushVideoEffectState();
        PushAudioSettings();
        SyncTrayState();
    }

    private async Task SaveUserPresetAsync()
    {
        string trimmed = string.IsNullOrWhiteSpace(NewPresetName) ? "Custom Studio Preset" : NewPresetName.Trim();
        string? overwriteId = SelectedProfile is { IsBuiltIn: false } existing &&
                              string.Equals(existing.Name, trimmed, StringComparison.OrdinalIgnoreCase)
            ? existing.Id
            : null;

        StudioProfile saved = await _presetService.SaveUserProfileAsync(
            trimmed,
            BuildVideoStateSnapshot(),
            BuildAudioSettingsSnapshot(),
            overwriteId);

        IsSavePresetPopupOpen = false;
        await ReloadProfilesAsync(saved.Id);
        ShowToast($"Saved preset \"{saved.Name}\".");
    }

    private async Task DeleteSelectedPresetAsync()
    {
        if (SelectedProfile is not { IsBuiltIn: false } userProfile)
        {
            return;
        }

        string deletedName = userProfile.Name;
        await _presetService.DeleteUserProfileAsync(userProfile.Id);
        await ReloadProfilesAsync("builtin-studio-default");
        ShowToast($"Deleted preset \"{deletedName}\".");
    }

    private void CycleRotation90()
    {
        Rotation = Rotation switch
        {
            RotationAngle.Deg0 => RotationAngle.Deg90,
            RotationAngle.Deg90 => RotationAngle.Deg180,
            RotationAngle.Deg180 => RotationAngle.Deg270,
            _ => RotationAngle.Deg0
        };
    }

    private void ResetPtz()
    {
        _suppressEffectPush = true;
        _rotation = RotationAngle.Deg0;
        _zoom = 1.0;
        _panX = 0.0;
        _panY = 0.0;
        _suppressEffectPush = false;

        OnPropertyChanged(nameof(Rotation));
        OnPropertyChanged(nameof(RotationBadgeText));
        OnPropertyChanged(nameof(Zoom));
        OnPropertyChanged(nameof(PanX));
        OnPropertyChanged(nameof(PanY));
        OnPropertyChanged(nameof(IsPtzModified));
        OnPropertyChanged(nameof(PtzSummaryBadge));
        PushVideoEffectState();
    }

    private void ResetColor()
    {
        _suppressEffectPush = true;
        _colorEnabled = true;
        _lowLightBoost = 0;
        _brightness = 0;
        _contrast = 0;
        _saturation = 0;
        _temperature = 0;
        _tint = 0;
        _sharpness = 0;
        _vignette = 0;
        _suppressEffectPush = false;

        OnPropertyChanged(nameof(ColorEnabled));
        OnPropertyChanged(nameof(LowLightBoost));
        OnPropertyChanged(nameof(Brightness));
        OnPropertyChanged(nameof(Contrast));
        OnPropertyChanged(nameof(Saturation));
        OnPropertyChanged(nameof(Temperature));
        OnPropertyChanged(nameof(Tint));
        OnPropertyChanged(nameof(Sharpness));
        OnPropertyChanged(nameof(Vignette));
        PushVideoEffectState();
    }

    private void ResetAllToDefault()
    {
        StudioProfile? builtInDefault = Profiles.FirstOrDefault(p => p.IsBuiltIn);
        if (builtInDefault is not null)
        {
            SelectedProfile = builtInDefault;
            ApplyProfile(builtInDefault);
        }
        else
        {
            ResetPtz();
            ResetColor();
            BackgroundMode = BackgroundEffectMode.Off;
            VideoDenoiseEnabled = false;
        }
        ShowToast("All studio controls reset to defaults.");
    }

    private void BrowseCustomBackground()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Custom Studio Background Image",
            Filter = "Image Files (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
        {
            CustomImagePath = dialog.FileName;
            BackgroundMode = BackgroundEffectMode.CustomImage;
        }
    }

    private async Task SaveSnapshotAsync()
    {
        try
        {
            string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            string dir = Path.Combine(pictures, "MirrorCamera");
            Directory.CreateDirectory(dir);
            string savedPath = await _pipeline.SaveSnapshotAsync(dir);
            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                ShowToast($"Photo saved to Pictures\\MirrorCamera ({Path.GetFileName(savedPath)})");
            }
            else
            {
                ShowToast("Wait for a live camera frame before taking a snapshot.");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Snapshot failed: {ex.Message}");
        }
    }

    private void RefreshVirtualCamBanner()
    {
        try
        {
            VirtualCameraStatus status = _vcamInstaller.GetStatus();
            IsVCamRegistered = status.IsRegisteredInDirectShow;
            VCamRegistrationScopeText = status.RegistrationScope;
            int consumers = Math.Max(status.ActiveConsumerCount, _vcamPublisher.ActiveConsumerCount);
            ActiveConsumerCount = consumers;

            if (!status.IsRegisteredInDirectShow)
            {
                VCamPillText = "Enable Virtual Cam";
                VCamHeroTitle = "Setup Required";
                VCamHeroSubtitle = "Click Enable Virtual Camera below once so Zoom, Microsoft Teams, and OBS can use MirrorCamera.";
            }
            else if (IsVCamStreaming)
            {
                VCamPillText = consumers > 0
                    ? $"VCam Live ({consumers})"
                    : "VCam Live";
                VCamHeroTitle = "Active — Ready for Zoom & Teams";
                VCamHeroSubtitle = consumers > 0
                    ? $"Currently streaming to {consumers} connected app{(consumers == 1 ? "" : "s")}."
                    : "Select \"MirrorCamera Virtual Camera\" as your camera in Zoom, Microsoft Teams, Google Meet, or OBS.";
            }
            else
            {
                VCamPillText = "Virtual Cam Off";
                VCamHeroTitle = "Virtual Camera Paused";
                VCamHeroSubtitle = "Turn on the Virtual Camera switch in the top bar to stream to Zoom and Microsoft Teams.";
            }
        }
        catch (Exception ex)
        {
            VCamHeroSubtitle = ex.Message;
        }
    }

    private async Task RefreshDiagnosticsAsync()
    {
        try
        {
            VirtualCameraDiagnosticsReport report = await _vcamInstaller.RunDiagnosticsAsync();
            IsZoomRunning = report.IsZoomRunning;
            IsTeamsRunning = report.IsTeamsRunning;

            DiagnosticChecks.Clear();
            foreach (DiagnosticCheckItem item in report.Checks)
            {
                DiagnosticChecks.Add(item);
            }
            RefreshVirtualCamBanner();
        }
        catch (Exception ex)
        {
            VCamActionFeedback = $"Diagnostics error: {ex.Message}";
        }
    }

    private async Task RegisterVirtualCamAsync(VirtualCameraRegistrationScope scope)
    {
        if (IsVCamBusy)
        {
            return;
        }

        IsVCamBusy = true;
        VCamActionFeedback = scope == VirtualCameraRegistrationScope.SystemWideAdmin
            ? "Enabling Virtual Camera for all users..."
            : "Enabling Virtual Camera...";

        try
        {
            (bool ok, string msg) = await _vcamInstaller.RegisterVirtualCameraAsync(scope);
            if (ok)
            {
                VCamActionFeedback = "Virtual Camera is enabled and ready for Zoom & Microsoft Teams.";
                IsVCamStreaming = true;
                ShowToast("Virtual Camera enabled for Zoom & Teams.");
            }
            else
            {
                VCamActionFeedback = msg;
            }
            await RefreshDiagnosticsAsync();
        }
        catch (Exception ex)
        {
            VCamActionFeedback = $"Could not enable Virtual Camera: {ex.Message}";
        }
        finally
        {
            IsVCamBusy = false;
        }
    }

    private async Task UnregisterVirtualCamAsync()
    {
        if (IsVCamBusy)
        {
            return;
        }

        IsVCamBusy = true;
        VCamActionFeedback = "Disabling Virtual Camera...";
        try
        {
            (bool ok, string msg) = await _vcamInstaller.UnregisterVirtualCameraAsync(includeSystemWideIfElevated: true);
            VCamActionFeedback = ok ? "Virtual Camera has been removed from camera lists." : msg;
            await RefreshDiagnosticsAsync();
        }
        catch (Exception ex)
        {
            VCamActionFeedback = $"Could not disable Virtual Camera: {ex.Message}";
        }
        finally
        {
            IsVCamBusy = false;
        }
    }

    private async Task PersistPreferencesAsync()
    {
        try
        {
            var prefs = new AppPreferences(
                SelectedCamera?.DeviceId,
                SelectedCapability?.Width ?? 1280,
                SelectedCapability?.Height ?? 720,
                SelectedCapability?.Fps ?? 30,
                SelectedProfile?.Id ?? "builtin-studio-default",
                AutoStartVirtualCamera,
                MinimizeToTrayOnClose,
                false,
                BuildAudioSettingsSnapshot());
            await _settingsService.SaveAsync(prefs);
        }
        catch
        {
            // Non-fatal persistence error
        }
    }

    private void ShowToast(string message)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            ToastMessage = message;
            IsToastVisible = true;

            _toastDismissTimer?.Stop();
            _toastDismissTimer = new DispatcherTimer(TimeSpan.FromSeconds(4.0), DispatcherPriority.Background, (_, _) =>
            {
                _toastDismissTimer?.Stop();
                IsToastVisible = false;
            }, Application.Current.Dispatcher);
            _toastDismissTimer.Start();
        });
    }

    private void WireTrayEvents()
    {
        _trayService.ShowStudioRequested += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() => RequestShowWindow?.Invoke(this, EventArgs.Empty));

        _trayService.ToggleVirtualCameraRequested += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() => IsVCamStreaming = !IsVCamStreaming);

        if (_trayService is SystemTrayService concreteTray)
        {
            concreteTray.ToggleScreenOverlayRequested += (_, _) =>
                Application.Current?.Dispatcher.BeginInvoke(() => IsScreenOverlayEnabled = !IsScreenOverlayEnabled);
        }

        _trayService.ToggleMirrorRequested += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() => MirrorHorizontal = !MirrorHorizontal);

        _trayService.ToggleBlurRequested += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() => IsQuickBlurActive = !IsQuickBlurActive);

        _trayService.ToggleAudioDenoiseRequested += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() => AudioDenoiseEnabled = !AudioDenoiseEnabled);

        _trayService.ExitApplicationRequested += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() => RequestExplicitExit?.Invoke(this, EventArgs.Empty));
    }

    public void SyncTrayState()
    {
        string tip = IsVCamStreaming
            ? $"MirrorCamera Studio — Virtual Cam LIVE ({ResolutionPillText})"
            : "MirrorCamera Studio — Virtual Cam Idle";

        _trayService.UpdateTrayState(
            IsVCamStreaming && IsVCamRegistered,
            MirrorHorizontal,
            IsQuickBlurActive,
            AudioDenoiseEnabled,
            tip);
    }

    public void NotifyMinimizedToTray()
    {
        _trayService.ShowNotification(
            "MirrorCamera Running in Background",
            IsVCamStreaming
                ? "Virtual Camera continues streaming to Zoom & Teams. Click the tray icon to reopen."
                : "MirrorCamera is minimized to the system tray.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _statusPollTimer?.Stop();
        _toastDismissTimer?.Stop();
        _resourceTimer?.Stop();
        _resourceMonitor?.Dispose();
        _pipeline.FrameRendered -= OnPipelineFrameRendered;
        _audioService.MeterUpdated -= OnAudioMeterUpdated;

        try { await _pipeline.StopAsync(); } catch { }
        try { _audioService.Stop(); } catch { }
        try { await _pipeline.DisposeAsync(); } catch { }
        try { _audioService.Dispose(); } catch { }
        try { _vcamPublisher.Dispose(); } catch { }
        try { _aiService.Dispose(); } catch { }
        try { _trayService.Dispose(); } catch { }
    }
}
