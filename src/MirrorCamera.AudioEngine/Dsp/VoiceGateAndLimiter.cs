namespace MirrorCamera.AudioEngine.Dsp;

/// <summary>
/// Smooth attack/hold/release Voice Gate expander, Makeup Gain stage (-12..+12 dB),
/// and transparent soft-knee tanh clipping guard.
/// </summary>
internal sealed class VoiceGateAndLimiter
{
    private const float SampleRate = 48_000.0f;
    private const float AttackTimeSec = 0.003f;   // 3 ms crisp consonant attack
    private const float ReleaseTimeSec = 0.085f;  // 85 ms natural decay
    private const int HoldSamplesMax = (int)(0.075f * SampleRate); // 75 ms holdover
    private const float ClosedFloorGain = 0.025f; // -32 dB soft expander floor (avoids unnatural dead-air clicks)

    private readonly float _attackCoeff;
    private readonly float _releaseCoeff;

    private float _currentGateGain = 1.0f;
    private int _holdSamplesRemaining;

    public VoiceGateAndLimiter()
    {
        _attackCoeff = MathF.Exp(-1.0f / (AttackTimeSec * SampleRate));
        _releaseCoeff = MathF.Exp(-1.0f / (ReleaseTimeSec * SampleRate));
    }

    public bool LastVoiceDetected { get; private set; }

    public void Reset()
    {
        _currentGateGain = 1.0f;
        _holdSamplesRemaining = 0;
        LastVoiceDetected = false;
    }

    public void Process(
        Span<float> samples,
        bool voiceGateEnabled,
        double voiceGateThresholdDb,
        float vadProbability,
        double makeupGainDb)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        float frameRmsDb = ComputeRmsDb(samples);
        float clampedThresholdDb = (float)Math.Clamp(voiceGateThresholdDb, -60.0, -10.0);

        bool isVoiceFrame = frameRmsDb >= clampedThresholdDb
            || (vadProbability >= 0.48f && frameRmsDb >= clampedThresholdDb - 9.0f);

        LastVoiceDetected = isVoiceFrame;

        float makeupClampedDb = (float)Math.Clamp(makeupGainDb, -12.0, 12.0);
        float makeupLinear = MathF.Pow(10.0f, makeupClampedDb / 20.0f);

        if (!voiceGateEnabled)
        {
            _currentGateGain = 1.0f;
            _holdSamplesRemaining = 0;

            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] = SoftClip(samples[i] * makeupLinear);
            }

            return;
        }

        float targetGateGain;
        if (isVoiceFrame)
        {
            targetGateGain = 1.0f;
            _holdSamplesRemaining = HoldSamplesMax;
        }
        else if (_holdSamplesRemaining > 0)
        {
            targetGateGain = 1.0f;
        }
        else
        {
            // Smooth 2:1 -> floor soft-knee expansion below threshold
            float dbBelow = clampedThresholdDb - frameRmsDb;
            float expandedDb = -MathF.Min(dbBelow * 1.5f, 32.0f);
            targetGateGain = MathF.Max(MathF.Pow(10.0f, expandedDb / 20.0f), ClosedFloorGain);
        }

        float gateGain = _currentGateGain;
        int holdRemaining = _holdSamplesRemaining;

        for (int i = 0; i < samples.Length; i++)
        {
            float effectiveTarget = targetGateGain;
            if (!isVoiceFrame && holdRemaining > 0)
            {
                holdRemaining--;
                effectiveTarget = holdRemaining > 0 ? 1.0f : ClosedFloorGain;
            }

            float coeff = effectiveTarget > gateGain ? _attackCoeff : _releaseCoeff;
            gateGain = (coeff * gateGain) + ((1.0f - coeff) * effectiveTarget);

            float gained = samples[i] * gateGain * makeupLinear;
            samples[i] = SoftClip(gained);
        }

        _currentGateGain = gateGain;
        _holdSamplesRemaining = holdRemaining;
    }

    public static float ComputeRmsDb(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return -96.0f;
        }

        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sumSq += s * s;
        }

        double rms = Math.Sqrt(sumSq / samples.Length);
        return (float)LinearToDb(rms);
    }

    public static (double RmsDb, double PeakDb) ComputeMetricsDb(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return (-96.0, -96.0);
        }

        double sumSq = 0.0;
        double peak = 0.0;

        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            double abs = Math.Abs(s);
            sumSq += s * s;
            if (abs > peak)
            {
                peak = abs;
            }
        }

        double rms = Math.Sqrt(sumSq / samples.Length);
        return (LinearToDb(rms), LinearToDb(peak));
    }

    public static double LinearToDb(double linear)
    {
        if (linear <= 1.5848931924611134e-5) // -96 dBFS floor
        {
            return -96.0;
        }

        return Math.Clamp(20.0 * Math.Log10(linear), -96.0, 6.0);
    }

    private static float SoftClip(float x)
    {
        if (!float.IsFinite(x))
        {
            return 0.0f;
        }

        const float knee = 0.85f;
        const float headroom = 1.0f - knee; // 0.15f

        float abs = MathF.Abs(x);
        if (abs <= knee)
        {
            return x;
        }

        float compressed = knee + (headroom * MathF.Tanh((abs - knee) / headroom));
        return MathF.CopySign(Math.Min(compressed, 0.9999f), x);
    }
}
