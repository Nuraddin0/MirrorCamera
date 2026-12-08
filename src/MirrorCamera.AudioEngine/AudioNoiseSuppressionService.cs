using MirrorCamera.AudioEngine.Dsp;
using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MirrorCamera.AudioEngine;

/// <summary>
/// Real-time WASAPI microphone capture, dual-engine AI/DSP noise suppression
/// (Mozilla RNNoise neural network + 512-pt Hann STFT Minimum-Statistics Wiener fallback),
/// smooth Voice Gate, dB VU metering (~25 Hz), virtual audio cable routing, and 5s loopback test.
/// </summary>
public sealed class AudioNoiseSuppressionService : IAudioNoiseSuppressionService
{
    public const int SampleRate = 48_000;
    public const int FrameSamples = 480; // 10 ms @ 48 kHz

    private static readonly string[] VirtualCableKeywords =
    [
        "CABLE",
        "VB-Audio",
        "Virtual",
        "VoiceMeeter"
    ];

    private readonly object _lifecycleLock = new();
    private readonly object _dspLock = new();

    private readonly BiquadHighPassFilter _highPassFilter = new(cutoffHz: 80.0, sampleRate: SampleRate);
    private readonly RnNoiseWrapper _rnNoise;
    private readonly SpectralWienerDenoiser _spectralDenoiser = new();
    private readonly VoiceGateAndLimiter _voiceGate = new();
    private readonly AudioFormatConverter _formatConverter = new();
    private readonly bool _forceSpectralFallback;

    private readonly float[] _captureRing48k = new float[SampleRate]; // 1s ring capacity
    private int _captureRingWrite;
    private int _captureRingRead;
    private int _captureRingCount;

    private readonly float[] _convertScratch48k = new float[16_384];
    private readonly float[] _frameWork480 = new float[FrameSamples];
    private readonly float[] _dryScratch480 = new float[FrameSamples];
    private readonly float[] _prevDry480 = new float[FrameSamples];
    private readonly float[] _rnNoiseOut480 = new float[FrameSamples];
    private readonly float[] _spectralOut480 = new float[FrameSamples];
    private readonly float[] _renderResampleScratch = new float[4096];
    private readonly byte[] _renderByteScratch = new byte[32_768];

    private AudioDenoiseSettings _settings = new();
    private volatile bool _hasExplicitSettings;
    private volatile bool _isRunning;
    private volatile bool _loopbackTestOverrideActive;
    private volatile bool _disposed;

    private WasapiCapture? _wasapiCapture;
    private WaveFormat? _captureFormat;
    private WasapiOut? _wasapiOut;
    private BufferedWaveProvider? _renderWaveBuffer;
    private WaveFormat? _renderFormat;
    private string? _activeCaptureDeviceId;
    private string? _activeRenderDeviceId;

    private double _smoothedAttenuationDb;
    private int _framesSinceLastMeterEvent;
    private double _meterAccumInSumSq;
    private double _meterAccumOutSumSq;
    private int _meterAccumSamples;
    private double _meterMaxInPeakLinear;
    private double _meterMaxOutPeakLinear;
    private bool _meterAnyVoiceDetected;

    public AudioNoiseSuppressionService()
        : this(forceSpectralFallback: false)
    {
    }

    internal AudioNoiseSuppressionService(bool forceSpectralFallback)
    {
        _forceSpectralFallback = forceSpectralFallback;
        _rnNoise = new RnNoiseWrapper();
    }

    public bool IsRunning => _isRunning;

    public AudioDenoiseSettings CurrentSettings => Volatile.Read(ref _settings);

    public bool IsUsingNeuralEngine => !_forceSpectralFallback && _rnNoise.IsAvailable;

    public AudioMeterReading LatestMeterReading { get; private set; } = new(
        InputRmsDb: -96.0,
        InputPeakDb: -96.0,
        OutputRmsDb: -96.0,
        OutputPeakDb: -96.0,
        NoiseAttenuationDb: 0.0,
        IsVoiceDetected: false);

    public event EventHandler<AudioMeterReading>? MeterUpdated;

    public IReadOnlyList<AudioDeviceInfo> EnumerateInputDevices()
        => EnumerateEndpoints(DataFlow.Capture, isInput: true);

    public IReadOnlyList<AudioDeviceInfo> EnumerateOutputDevices()
        => EnumerateEndpoints(DataFlow.Render, isInput: false);

    public void ApplySettings(AudioDenoiseSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (_disposed)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            Volatile.Write(ref _settings, settings);
            _hasExplicitSettings = true;

            if (_isRunning)
            {
                string? desiredInput = ResolveDesiredInputId(settings);
                string? desiredOutput = ResolveDesiredOutputId(settings, _loopbackTestOverrideActive);

                bool needsEndpointRebind = !string.Equals(_activeCaptureDeviceId, desiredInput, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(_activeRenderDeviceId, desiredOutput, StringComparison.OrdinalIgnoreCase);

                if (needsEndpointRebind)
                {
                    StopInternalLocked(resetDsp: false);
                    StartInternalLocked();
                }
            }
        }
    }

    public void Start()
    {
        if (_disposed)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (_isRunning)
            {
                return;
            }

            StartInternalLocked();
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            StopInternalLocked(resetDsp: true);
        }
    }

    /// <summary>
    /// Processes an in-place buffer of 48,000 Hz Mono IEEE Float32 samples [-1..1]
    /// through the 80 Hz Butterworth HPF, RNNoise/Spectral Wiener denoiser, Voice Gate,
    /// Makeup Gain, and Soft Clipping Guard. Exposed for deterministic unit testing and DSP verification.
    /// </summary>
    public void ProcessPcmFrame(Span<float> samples48kMono)
    {
        AudioDenoiseSettings current = Volatile.Read(ref _settings);
        if (!_hasExplicitSettings && !current.Enabled)
        {
            current = current with { Enabled = true };
        }

        ProcessPcmFrame(samples48kMono, current);
    }

    /// <summary>
    /// Processes an in-place buffer of 48,000 Hz Mono IEEE Float32 samples [-1..1] using explicit settings.
    /// </summary>
    public void ProcessPcmFrame(Span<float> samples48kMono, AudioDenoiseSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (samples48kMono.IsEmpty || _disposed)
        {
            return;
        }

        lock (_dspLock)
        {
            int offset = 0;
            while (samples48kMono.Length - offset >= FrameSamples)
            {
                ProcessSingle480FrameLocked(samples48kMono.Slice(offset, FrameSamples), settings, emitPeriodicMeters: false);
                offset += FrameSamples;
            }

            if (offset < samples48kMono.Length)
            {
                ProcessPartialFrameLocked(samples48kMono.Slice(offset), settings);
            }
        }
    }

    public async Task PlayTestMonitorLoopbackAsync(TimeSpan duration, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        TimeSpan effectiveDuration = duration <= TimeSpan.Zero ? TimeSpan.FromSeconds(5) : duration;
        bool wasRunning;

        lock (_lifecycleLock)
        {
            wasRunning = _isRunning;
            _loopbackTestOverrideActive = true;

            if (_isRunning)
            {
                StopInternalLocked(resetDsp: false);
            }

            StartInternalLocked();
        }

        try
        {
            await Task.Delay(effectiveDuration, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycleLock)
            {
                _loopbackTestOverrideActive = false;
                if (!_disposed)
                {
                    StopInternalLocked(resetDsp: false);
                    if (wasRunning)
                    {
                        StartInternalLocked();
                    }
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_lifecycleLock)
        {
            StopInternalLocked(resetDsp: true);
        }

        lock (_dspLock)
        {
            _rnNoise.Dispose();
        }
    }

    internal void ResetDspState()
    {
        lock (_dspLock)
        {
            _highPassFilter.Reset();
            _rnNoise.Reset();
            _spectralDenoiser.Reset();
            _voiceGate.Reset();
            _formatConverter.Reset();
            Array.Clear(_prevDry480);
            _smoothedAttenuationDb = 0.0;
            ResetCaptureRingLocked();
            ResetMeterAccumulatorsLocked();
        }
    }

    private void StartInternalLocked()
    {
        if (_disposed || _isRunning)
        {
            return;
        }

        AudioDenoiseSettings settings = Volatile.Read(ref _settings);
        MMDevice? captureDevice = null;
        MMDevice? renderDevice = null;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            captureDevice = ResolveCaptureDevice(enumerator, settings.InputDeviceId);
            if (captureDevice is null)
            {
                // System has 0 active microphones; fail gracefully without throwing.
                return;
            }

            _activeCaptureDeviceId = SafeGetDeviceId(captureDevice);

            renderDevice = ResolveRenderDevice(enumerator, settings, _loopbackTestOverrideActive);
            if (renderDevice is not null)
            {
                try
                {
                    var outClient = new WasapiOut(renderDevice, AudioClientShareMode.Shared, useEventSync: true, latency: 30);
                    WaveFormat mixFormat = renderDevice.AudioClient.MixFormat;
                    var waveBuffer = new BufferedWaveProvider(mixFormat)
                    {
                        BufferDuration = TimeSpan.FromMilliseconds(450),
                        DiscardOnBufferOverflow = true,
                        ReadFully = true
                    };

                    outClient.Init(waveBuffer);
                    outClient.Play();

                    _renderFormat = mixFormat;
                    _renderWaveBuffer = waveBuffer;
                    _wasapiOut = outClient;
                    _activeRenderDeviceId = SafeGetDeviceId(renderDevice);
                }
                catch
                {
                    SafeDisposeRenderLocked();
                }
            }

            lock (_dspLock)
            {
                _formatConverter.Reset();
                Array.Clear(_prevDry480);
                ResetCaptureRingLocked();
                ResetMeterAccumulatorsLocked();
            }

            var capture = new WasapiCapture(captureDevice, useEventSync: true, audioBufferMillisecondsLength: 20);
            _captureFormat = capture.WaveFormat;
            capture.DataAvailable += OnCaptureDataAvailable;
            capture.RecordingStopped += OnCaptureRecordingStopped;
            capture.StartRecording();

            _wasapiCapture = capture;
            _isRunning = true;
        }
        catch
        {
            StopInternalLocked(resetDsp: false);
        }
        finally
        {
            captureDevice?.Dispose();
            renderDevice?.Dispose();
        }
    }

    private void StopInternalLocked(bool resetDsp)
    {
        _isRunning = false;
        _activeCaptureDeviceId = null;
        _activeRenderDeviceId = null;

        WasapiCapture? capture = Interlocked.Exchange(ref _wasapiCapture, null);
        _captureFormat = null;
        if (capture is not null)
        {
            capture.DataAvailable -= OnCaptureDataAvailable;
            capture.RecordingStopped -= OnCaptureRecordingStopped;
            try
            {
                capture.StopRecording();
            }
            catch
            {
                // Ignore device-removal errors during shutdown
            }

            try
            {
                capture.Dispose();
            }
            catch
            {
                // Ignore COM teardown exceptions
            }
        }

        SafeDisposeRenderLocked();

        if (resetDsp)
        {
            lock (_dspLock)
            {
                _highPassFilter.Reset();
                _rnNoise.Reset();
                _spectralDenoiser.Reset();
                _voiceGate.Reset();
                _formatConverter.Reset();
                Array.Clear(_prevDry480);
                _smoothedAttenuationDb = 0.0;
                ResetCaptureRingLocked();
                ResetMeterAccumulatorsLocked();
            }
        }
    }

    private void SafeDisposeRenderLocked()
    {
        _activeRenderDeviceId = null;
        _renderFormat = null;

        WasapiOut? wasapiOut = Interlocked.Exchange(ref _wasapiOut, null);
        BufferedWaveProvider? buffer = Interlocked.Exchange(ref _renderWaveBuffer, null);

        if (wasapiOut is not null)
        {
            try
            {
                wasapiOut.Stop();
            }
            catch
            {
                // Ignore device disconnect
            }

            try
            {
                wasapiOut.Dispose();
            }
            catch
            {
                // Ignore COM dispose errors
            }
        }

        buffer?.ClearBuffer();
    }

    private void OnCaptureRecordingStopped(object? sender, StoppedEventArgs e)
    {
        // If an audio endpoint was unplugged mid-stream, clear active flag cleanly
        if (e.Exception is not null && !_disposed)
        {
            _isRunning = false;
        }
    }

    private void OnCaptureDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_isRunning || _disposed || e.BytesRecorded <= 0)
        {
            return;
        }

        WaveFormat? captureFormat = _captureFormat;
        if (captureFormat is null)
        {
            return;
        }

        AudioDenoiseSettings settings = Volatile.Read(ref _settings);
        if (_loopbackTestOverrideActive && !settings.Enabled)
        {
            settings = settings with { Enabled = true };
        }

        AudioMeterReading? meterToPublish = null;

        lock (_dspLock)
        {
            ReadOnlySpan<byte> rawBytes = e.Buffer.AsSpan(0, e.BytesRecorded);
            int convertedCount = _formatConverter.ConvertCaptureTo48kMono(
                rawBytes,
                captureFormat,
                _convertScratch48k);

            if (convertedCount <= 0)
            {
                return;
            }

            EnqueueCapture48kLocked(_convertScratch48k.AsSpan(0, convertedCount));

            while (_captureRingCount >= FrameSamples)
            {
                DequeueCapture48kLocked(_frameWork480);
                AudioMeterReading? candidateMeter = ProcessSingle480FrameLocked(
                    _frameWork480,
                    settings,
                    emitPeriodicMeters: true);

                if (candidateMeter is not null)
                {
                    meterToPublish = candidateMeter;
                }

                BufferedWaveProvider? waveBuffer = _renderWaveBuffer;
                WaveFormat? renderFmt = _renderFormat;
                if (waveBuffer is not null && renderFmt is not null)
                {
                    int bytesOut = _formatConverter.Convert48kMonoToRenderBytes(
                        _frameWork480,
                        renderFmt,
                        _renderResampleScratch,
                        _renderByteScratch);

                    if (bytesOut > 0)
                    {
                        waveBuffer.AddSamples(_renderByteScratch, 0, bytesOut);
                    }
                }
            }
        }

        if (meterToPublish is not null)
        {
            LatestMeterReading = meterToPublish;
            try
            {
                MeterUpdated?.Invoke(this, meterToPublish);
            }
            catch
            {
                // Protect real-time audio callback from subscriber exceptions
            }
        }
    }

    private AudioMeterReading? ProcessSingle480FrameLocked(
        Span<float> frame480,
        AudioDenoiseSettings settings,
        bool emitPeriodicMeters)
    {
        (double inRmsLinear, double inPeakLinear) = ComputeLinearMetrics(frame480);
        double inRmsDb = VoiceGateAndLimiter.LinearToDb(inRmsLinear);

        bool voiceDetected;

        if (!settings.Enabled)
        {
            voiceDetected = inRmsDb >= settings.VoiceGateThresholdDb;
            _smoothedAttenuationDb *= 0.85;
        }
        else
        {
            // (a) 80 Hz 2nd-order Butterworth High-Pass Biquad
            if (settings.HighPassFilterEnabled)
            {
                _highPassFilter.Process(frame480);
            }

            // (b) Dual-Engine AI/DSP Noise Suppression with 480-sample phase-aligned wet/dry mix
            frame480.CopyTo(_dryScratch480);
            float strength = Math.Clamp((float)(settings.SuppressionStrength / 100.0), 0.0f, 1.0f);
            float vadProbability = 0.0f;

            if (strength > 0.001f)
            {
                // Always step the pure-C# 512-pt Hann STFT Minimum-Statistics Wiener denoiser
                // (~3 us/hop) so fallback state is continuously warm and tonal metrics are ready.
                _dryScratch480.AsSpan().CopyTo(_spectralOut480);
                _spectralDenoiser.Process(_spectralOut480, 1.0f, out float spectralVad);
                (double spectralRms, _) = ComputeLinearMetrics(_spectralOut480);

                bool usedNeural = false;
                if (!_forceSpectralFallback && _rnNoise.IsAvailable)
                {
                    if (_rnNoise.TryProcessFrame480(_dryScratch480, _rnNoiseOut480, out float rnNoiseVad))
                    {
                        (double rnNoiseRms, _) = ComputeLinearMetrics(_rnNoiseOut480);

                        // Guard against RNNoise's speech-only GRU suppressing pure stationary test/instrument tones:
                        // If Spectral Wiener sees a strong narrowband carrier (>10x median) and RNNoise attenuated
                        // frame energy by >6 dB relative to Spectral Wiener, preserve the narrowband carrier via Wiener.
                        bool killedNarrowbandTone = _spectralDenoiser.LastPeakToMedianRatio > 10.0f
                            && spectralRms > 1e-4
                            && rnNoiseRms < (spectralRms * 0.50);

                        if (!killedNarrowbandTone)
                        {
                            usedNeural = true;
                            vadProbability = MathF.Max(rnNoiseVad, spectralVad * 0.75f);
                            MixWetDryDecibel(frame480, _prevDry480, _rnNoiseOut480, strength);
                        }
                    }
                }

                if (!usedNeural)
                {
                    vadProbability = spectralVad;
                    MixWetDryDecibel(frame480, _prevDry480, _spectralOut480, strength);
                }

                _dryScratch480.AsSpan().CopyTo(_prevDry480);
            }
            else
            {
                _dryScratch480.AsSpan().CopyTo(_prevDry480);
                vadProbability = inRmsDb >= settings.VoiceGateThresholdDb ? 0.8f : 0.0f;
            }

            (double postDenoiseRmsLinear, _) = ComputeLinearMetrics(frame480);
            double postDenoiseRmsDb = VoiceGateAndLimiter.LinearToDb(postDenoiseRmsLinear);
            double instantAttenDb = Math.Clamp(inRmsDb - postDenoiseRmsDb, 0.0, 48.0);
            _smoothedAttenuationDb = (0.80 * _smoothedAttenuationDb) + (0.20 * instantAttenDb);

            // (c) Smooth attack/release Voice Gate + Makeup Gain (-12..+12 dB) + Soft Clipping Guard
            _voiceGate.Process(
                frame480,
                settings.VoiceGateEnabled,
                settings.VoiceGateThresholdDb,
                vadProbability,
                settings.MakeupGainDb);

            voiceDetected = _voiceGate.LastVoiceDetected;
        }

        (double outRmsLinear, double outPeakLinear) = ComputeLinearMetrics(frame480);

        if (!emitPeriodicMeters)
        {
            LatestMeterReading = new AudioMeterReading(
                InputRmsDb: inRmsDb,
                InputPeakDb: VoiceGateAndLimiter.LinearToDb(inPeakLinear),
                OutputRmsDb: VoiceGateAndLimiter.LinearToDb(outRmsLinear),
                OutputPeakDb: VoiceGateAndLimiter.LinearToDb(outPeakLinear),
                NoiseAttenuationDb: Math.Round(_smoothedAttenuationDb, 1),
                IsVoiceDetected: voiceDetected);
            return null;
        }

        _meterAccumInSumSq += inRmsLinear * inRmsLinear * FrameSamples;
        _meterAccumOutSumSq += outRmsLinear * outRmsLinear * FrameSamples;
        _meterAccumSamples += FrameSamples;
        if (inPeakLinear > _meterMaxInPeakLinear)
        {
            _meterMaxInPeakLinear = inPeakLinear;
        }

        if (outPeakLinear > _meterMaxOutPeakLinear)
        {
            _meterMaxOutPeakLinear = outPeakLinear;
        }

        if (voiceDetected)
        {
            _meterAnyVoiceDetected = true;
        }

        _framesSinceLastMeterEvent++;
        if (_framesSinceLastMeterEvent < 4) // 4 * 10ms = 40ms => 25 Hz meter rate
        {
            return null;
        }

        double windowInRms = Math.Sqrt(_meterAccumInSumSq / Math.Max(1, _meterAccumSamples));
        double windowOutRms = Math.Sqrt(_meterAccumOutSumSq / Math.Max(1, _meterAccumSamples));

        var reading = new AudioMeterReading(
            InputRmsDb: VoiceGateAndLimiter.LinearToDb(windowInRms),
            InputPeakDb: VoiceGateAndLimiter.LinearToDb(_meterMaxInPeakLinear),
            OutputRmsDb: VoiceGateAndLimiter.LinearToDb(windowOutRms),
            OutputPeakDb: VoiceGateAndLimiter.LinearToDb(_meterMaxOutPeakLinear),
            NoiseAttenuationDb: Math.Round(_smoothedAttenuationDb, 1),
            IsVoiceDetected: _meterAnyVoiceDetected);

        ResetMeterAccumulatorsLocked();
        return reading;
    }

    private void ProcessPartialFrameLocked(Span<float> partialSamples, AudioDenoiseSettings settings)
    {
        if (!settings.Enabled || partialSamples.IsEmpty)
        {
            return;
        }

        if (settings.HighPassFilterEnabled)
        {
            _highPassFilter.Process(partialSamples);
        }

        float strength = Math.Clamp((float)(settings.SuppressionStrength / 100.0), 0.0f, 1.0f);
        float vadProb = 0.0f;
        if (strength > 0.001f)
        {
            _spectralDenoiser.Process(partialSamples, strength, out vadProb);
        }

        _voiceGate.Process(
            partialSamples,
            settings.VoiceGateEnabled,
            settings.VoiceGateThresholdDb,
            vadProb,
            settings.MakeupGainDb);
    }

    private static void MixWetDryDecibel(Span<float> dst, ReadOnlySpan<float> delayedDry, ReadOnlySpan<float> wet, float strength)
    {
        // Map 0..100% strength perceptually in dB space:
        // 0% -> 100% dry; 75% -> -21 dB dry floor (~91% wet); 100% -> 100% wet.
        float dryWeight = strength >= 0.995f
            ? 0.0f
            : (1.0f - strength) * MathF.Pow(10.0f, (-16.0f * strength) / 20.0f);
        float wetWeight = 1.0f - dryWeight;

        for (int i = 0; i < dst.Length; i++)
        {
            dst[i] = (wetWeight * wet[i]) + (dryWeight * delayedDry[i]);
        }
    }

    private static (double RmsLinear, double PeakLinear) ComputeLinearMetrics(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return (0.0, 0.0);
        }

        double sumSq = 0.0;
        double peak = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double v = samples[i];
            double abs = Math.Abs(v);
            sumSq += v * v;
            if (abs > peak)
            {
                peak = abs;
            }
        }

        return (Math.Sqrt(sumSq / samples.Length), peak);
    }

    private void EnqueueCapture48kLocked(ReadOnlySpan<float> samples)
    {
        int cap = _captureRing48k.Length;
        for (int i = 0; i < samples.Length; i++)
        {
            if (_captureRingCount == cap)
            {
                // Drop oldest sample on overflow to bound real-time latency
                _captureRingRead = (_captureRingRead + 1) % cap;
                _captureRingCount--;
            }

            _captureRing48k[_captureRingWrite] = samples[i];
            _captureRingWrite = (_captureRingWrite + 1) % cap;
            _captureRingCount++;
        }
    }

    private void DequeueCapture48kLocked(Span<float> dst)
    {
        int cap = _captureRing48k.Length;
        int count = Math.Min(dst.Length, _captureRingCount);
        for (int i = 0; i < count; i++)
        {
            dst[i] = _captureRing48k[_captureRingRead];
            _captureRingRead = (_captureRingRead + 1) % cap;
        }

        _captureRingCount -= count;
    }

    private void ResetCaptureRingLocked()
    {
        _captureRingWrite = 0;
        _captureRingRead = 0;
        _captureRingCount = 0;
    }

    private void ResetMeterAccumulatorsLocked()
    {
        _framesSinceLastMeterEvent = 0;
        _meterAccumInSumSq = 0.0;
        _meterAccumOutSumSq = 0.0;
        _meterAccumSamples = 0;
        _meterMaxInPeakLinear = 0.0;
        _meterMaxOutPeakLinear = 0.0;
        _meterAnyVoiceDetected = false;
    }

    private static IReadOnlyList<AudioDeviceInfo> EnumerateEndpoints(DataFlow dataFlow, bool isInput)
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            MMDeviceCollection endpoints = enumerator.EnumerateAudioEndPoints(dataFlow, DeviceState.Active);

            foreach (MMDevice device in endpoints)
            {
                using (device)
                {
                    try
                    {
                        string id = device.ID;
                        string friendlyName = device.FriendlyName;
                        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(friendlyName))
                        {
                            continue;
                        }

                        list.Add(new AudioDeviceInfo(
                            DeviceId: id,
                            Name: friendlyName,
                            IsInput: isInput,
                            IsVirtualCableHint: HasVirtualCableHint(friendlyName)));
                    }
                    catch
                    {
                        // Skip individual malfunctioning endpoint without failing enumeration
                    }
                }
            }
        }
        catch
        {
            // Return empty list gracefully when Windows Audio service or hardware is absent
        }

        return list;
    }

    internal static bool HasVirtualCableHint(string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            return false;
        }

        foreach (string keyword in VirtualCableKeywords)
        {
            if (friendlyName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ResolveDesiredInputId(AudioDenoiseSettings settings)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using MMDevice? dev = ResolveCaptureDevice(enumerator, settings.InputDeviceId);
            return SafeGetDeviceId(dev);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveDesiredOutputId(AudioDenoiseSettings settings, bool loopbackOverride)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using MMDevice? dev = ResolveRenderDevice(enumerator, settings, loopbackOverride);
            return SafeGetDeviceId(dev);
        }
        catch
        {
            return null;
        }
    }

    private static MMDevice? ResolveCaptureDevice(MMDeviceEnumerator enumerator, string? preferredDeviceId)
    {
        if (!string.IsNullOrWhiteSpace(preferredDeviceId))
        {
            try
            {
                MMDevice specific = enumerator.GetDevice(preferredDeviceId);
                if (specific.State == DeviceState.Active && specific.DataFlow == DataFlow.Capture)
                {
                    return specific;
                }

                specific.Dispose();
            }
            catch
            {
                // Fallback to default capture endpoint
            }
        }

        try
        {
            if (enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Communications))
            {
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            }
        }
        catch
        {
            // Fallback next
        }

        try
        {
            if (enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia))
            {
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            }
        }
        catch
        {
            // Fallback next
        }

        try
        {
            MMDeviceCollection active = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            if (active.Count > 0)
            {
                return active[0];
            }
        }
        catch
        {
            // 0 capture devices
        }

        return null;
    }

    private static MMDevice? ResolveRenderDevice(
        MMDeviceEnumerator enumerator,
        AudioDenoiseSettings settings,
        bool loopbackOverride)
    {
        // During 5s Voice Check loopback, route directly to audible speakers/headphones
        // (preferring explicitly chosen non-virtual output, otherwise default system speakers).
        if (loopbackOverride)
        {
            if (!string.IsNullOrWhiteSpace(settings.OutputDeviceId))
            {
                try
                {
                    MMDevice selected = enumerator.GetDevice(settings.OutputDeviceId);
                    if (selected.State == DeviceState.Active
                        && selected.DataFlow == DataFlow.Render
                        && !HasVirtualCableHint(SafeGetFriendlyName(selected)))
                    {
                        return selected;
                    }

                    selected.Dispose();
                }
                catch
                {
                    // Fallback to default speakers
                }
            }

            return GetDefaultRenderEndpoint(enumerator);
        }

        // Normal studio operation:
        // 1. If OutputDeviceId is explicitly chosen, route when it is a Virtual Cable OR MonitorLoopbackEnabled is true.
        if (!string.IsNullOrWhiteSpace(settings.OutputDeviceId))
        {
            try
            {
                MMDevice selected = enumerator.GetDevice(settings.OutputDeviceId);
                if (selected.State == DeviceState.Active && selected.DataFlow == DataFlow.Render)
                {
                    bool isVirtualCable = HasVirtualCableHint(SafeGetFriendlyName(selected));
                    if (isVirtualCable || settings.MonitorLoopbackEnabled)
                    {
                        return selected;
                    }
                }

                selected.Dispose();
            }
            catch
            {
                // Ignore invalid/removed output device ID
            }
        }

        // 2. If MonitorLoopbackEnabled is active without a specific OutputDeviceId, route to default speakers.
        if (settings.MonitorLoopbackEnabled)
        {
            return GetDefaultRenderEndpoint(enumerator);
        }

        // 3. Auto-select an active Virtual Audio Cable (e.g. VB-Cable "CABLE Input") if installed.
        try
        {
            MMDeviceCollection renders = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            for (int i = 0; i < renders.Count; i++)
            {
                MMDevice candidate = renders[i];
                if (HasVirtualCableHint(SafeGetFriendlyName(candidate)))
                {
                    return candidate;
                }

                candidate.Dispose();
            }
        }
        catch
        {
            // Ignore enumeration errors
        }

        return null;
    }

    private static MMDevice? GetDefaultRenderEndpoint(MMDeviceEnumerator enumerator)
    {
        try
        {
            if (enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
            {
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            }
        }
        catch
        {
            // Try Console role
        }

        try
        {
            if (enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Console))
            {
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            }
        }
        catch
        {
            // Fallback to first active render endpoint
        }

        try
        {
            MMDeviceCollection renders = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            if (renders.Count > 0)
            {
                return renders[0];
            }
        }
        catch
        {
            // 0 render endpoints
        }

        return null;
    }

    private static string? SafeGetDeviceId(MMDevice? device)
    {
        if (device is null)
        {
            return null;
        }

        try
        {
            return device.ID;
        }
        catch
        {
            return null;
        }
    }

    private static string? SafeGetFriendlyName(MMDevice? device)
    {
        if (device is null)
        {
            return null;
        }

        try
        {
            return device.FriendlyName;
        }
        catch
        {
            return null;
        }
    }
}
