namespace MirrorCamera.AudioEngine.Dsp;

/// <summary>
/// 2nd-order Butterworth High-Pass Biquad filter (Direct Form II Transposed)
/// designed to strip DC offset, desk thumps, and sub-80 Hz rumble at 48 kHz.
/// </summary>
internal sealed class BiquadHighPassFilter
{
    private readonly double _b0;
    private readonly double _b1;
    private readonly double _b2;
    private readonly double _a1;
    private readonly double _a2;

    private double _z1;
    private double _z2;

    public BiquadHighPassFilter(double cutoffHz = 80.0, double sampleRate = 48_000.0, double q = 0.7071067811865475)
    {
        double clampedCutoff = Math.Clamp(cutoffHz, 10.0, sampleRate * 0.45);
        double w0 = 2.0 * Math.PI * clampedCutoff / sampleRate;
        double cosW0 = Math.Cos(w0);
        double sinW0 = Math.Sin(w0);
        double alpha = sinW0 / (2.0 * q);

        double a0 = 1.0 + alpha;
        double halfOnePlusCos = (1.0 + cosW0) * 0.5;

        _b0 = halfOnePlusCos / a0;
        _b1 = -(1.0 + cosW0) / a0;
        _b2 = halfOnePlusCos / a0;
        _a1 = (-2.0 * cosW0) / a0;
        _a2 = (1.0 - alpha) / a0;
    }

    public void Process(Span<float> samples)
    {
        double z1 = _z1;
        double z2 = _z2;

        for (int i = 0; i < samples.Length; i++)
        {
            double x = samples[i];
            double y = (_b0 * x) + z1;
            z1 = (_b1 * x) - (_a1 * y) + z2;
            z2 = (_b2 * x) - (_a2 * y);
            samples[i] = (float)y;
        }

        _z1 = z1;
        _z2 = z2;
    }

    public void Reset()
    {
        _z1 = 0.0;
        _z2 = 0.0;
    }
}
