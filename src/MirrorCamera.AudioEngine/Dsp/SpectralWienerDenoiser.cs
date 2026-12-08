namespace MirrorCamera.AudioEngine.Dsp;

/// <summary>
/// Pure-C# 512-point Hann WOLA STFT (50% overlap-add) Minimum-Statistics + Decision-Directed
/// Wiener Spectral Subtraction denoiser for 48 kHz mono audio.
/// Provides zero-dependency deterministic noise removal and spectral tonal metrics.
/// </summary>
internal sealed class SpectralWienerDenoiser
{
    public const int FftSize = 512;
    public const int HopSize = 256;
    public const int AlgorithmicDelaySamples = 480; // Matches RNNoise 10ms framing for phase-coherent hybrid switching
    public const int BinCount = (FftSize / 2) + 1; // 257 bins (~93.75 Hz spacing at 48 kHz)

    private const int SubWindowHops = 20;          // ~106 ms per sub-window
    private const int NumSubWindows = 8;           // ~850 ms minimum-statistics horizon
    private const float MinStatsBias = 1.65f;      // Bias compensation for minimum of smoothed PSD
    private const float DecisionDirectedAlpha = 0.95f;

    private static readonly float[] Window = CreateRootHannWindow();
    private static readonly int[] BitRev = CreateBitReversalTable();
    private static readonly float[] TwiddleCos = CreateTwiddleTable(cosine: true);
    private static readonly float[] TwiddleSin = CreateTwiddleTable(cosine: false);

    private readonly float[] _inputRing = new float[FftSize * 4];
    private int _inputWritePos;
    private int _inputReadPos;
    private int _inputAvailable;

    private readonly float[] _olaAccum = new float[FftSize];
    private readonly float[] _outputFifo = new float[FftSize * 4];
    private int _outputWritePos;
    private int _outputReadPos;
    private int _outputAvailable;

    private readonly float[] _fftRe = new float[FftSize];
    private readonly float[] _fftIm = new float[FftSize];
    private readonly float[] _power = new float[BinCount];
    private readonly float[] _smoothedPower = new float[BinCount];
    private readonly float[] _noisePsd = new float[BinCount];
    private readonly float[] _prevCleanPower = new float[BinCount];
    private readonly float[] _gains = new float[BinCount];
    private readonly float[] _smoothedGains = new float[BinCount];
    private readonly float[] _scratchSort = new float[BinCount];

    private readonly float[,] _subWindowMins = new float[NumSubWindows, BinCount];
    private int _currentSubWindowIdx;
    private int _hopsInSubWindow;
    private long _totalHops;

    public float LastVadProbability { get; private set; }
    public float LastPeakToMedianRatio { get; private set; }

    public SpectralWienerDenoiser()
    {
        Reset();
    }

    public void Reset()
    {
        Array.Clear(_inputRing);
        _inputWritePos = 0;
        _inputReadPos = 0;
        _inputAvailable = 0;

        Array.Clear(_olaAccum);
        Array.Clear(_outputFifo);
        _outputWritePos = 0;
        _outputReadPos = 0;
        _outputAvailable = 0;

        // Pre-seed 480 zero samples (10.0 ms lookahead matching RNNoise) so output is 100% phase-aligned
        EnqueueOutputZeros(AlgorithmicDelaySamples);

        Array.Clear(_smoothedPower);
        Array.Clear(_noisePsd);
        Array.Clear(_prevCleanPower);
        Array.Fill(_gains, 1.0f);
        Array.Fill(_smoothedGains, 1.0f);

        for (int w = 0; w < NumSubWindows; w++)
        {
            for (int k = 0; k < BinCount; k++)
            {
                _subWindowMins[w, k] = float.MaxValue;
            }
        }

        _currentSubWindowIdx = 0;
        _hopsInSubWindow = 0;
        _totalHops = 0;
        LastVadProbability = 0.0f;
        LastPeakToMedianRatio = 1.0f;
    }

    public void Process(Span<float> samples, float suppressionStrength01, out float vadProbability)
    {
        float strength = Math.Clamp(suppressionStrength01, 0.0f, 1.0f);
        int offset = 0;
        int remaining = samples.Length;

        while (remaining > 0)
        {
            int chunk = Math.Min(remaining, HopSize);
            EnqueueInput(samples.Slice(offset, chunk));

            while (_inputAvailable >= FftSize)
            {
                ProcessSingleHop(strength);
            }

            DequeueOutput(samples.Slice(offset, chunk));
            offset += chunk;
            remaining -= chunk;
        }

        vadProbability = LastVadProbability;
    }

    private void EnqueueInput(ReadOnlySpan<float> src)
    {
        int cap = _inputRing.Length;
        for (int i = 0; i < src.Length; i++)
        {
            _inputRing[_inputWritePos] = src[i];
            _inputWritePos = (_inputWritePos + 1) % cap;
        }

        _inputAvailable += src.Length;
    }

    private void EnqueueOutputZeros(int count)
    {
        int cap = _outputFifo.Length;
        for (int i = 0; i < count; i++)
        {
            _outputFifo[_outputWritePos] = 0.0f;
            _outputWritePos = (_outputWritePos + 1) % cap;
        }

        _outputAvailable += count;
    }

    private void DequeueOutput(Span<float> dst)
    {
        int cap = _outputFifo.Length;
        int toRead = Math.Min(dst.Length, _outputAvailable);
        for (int i = 0; i < toRead; i++)
        {
            dst[i] = _outputFifo[_outputReadPos];
            _outputReadPos = (_outputReadPos + 1) % cap;
        }

        for (int i = toRead; i < dst.Length; i++)
        {
            dst[i] = 0.0f;
        }

        _outputAvailable -= toRead;
    }

    private void ProcessSingleHop(float strength)
    {
        int ringCap = _inputRing.Length;

        // 1. Copy 512 samples with root-Hann analysis window
        int readIdx = _inputReadPos;
        for (int n = 0; n < FftSize; n++)
        {
            _fftRe[n] = _inputRing[readIdx] * Window[n];
            _fftIm[n] = 0.0f;
            readIdx++;
            if (readIdx == ringCap)
            {
                readIdx = 0;
            }
        }

        // Advance input read pointer by HopSize (256)
        _inputReadPos = (_inputReadPos + HopSize) % ringCap;
        _inputAvailable -= HopSize;

        // 2. Forward 512-pt FFT
        Fft(_fftRe, _fftIm, inverse: false);

        // 3. Compute power spectrum on bins 0..256
        for (int k = 0; k < BinCount; k++)
        {
            float re = _fftRe[k];
            float im = _fftIm[k];
            _power[k] = (re * re) + (im * im) + 1e-12f;
        }

        // Compute cross-bin median floor over voice/audio band (bins 1..250) to bootstrap noise PSD
        // immediately on frame 0 without mistaking sparse tonal/harmonic peaks for noise.
        int sortLen = 250;
        Array.Copy(_power, 1, _scratchSort, 0, sortLen);
        Array.Sort(_scratchSort, 0, sortLen);
        float medianBinPower = _scratchSort[sortLen / 2];
        float peakVoicePower = 1e-12f;
        for (int k = 2; k <= 45; k++)
        {
            if (_power[k] > peakVoicePower)
            {
                peakVoicePower = _power[k];
            }
        }

        LastPeakToMedianRatio = peakVoicePower / MathF.Max(medianBinPower, 1e-12f);

        // Mean of exponential distribution = median / ln(2) ~= median * 1.4427f
        float broadbandFloorEstimate = medianBinPower * 1.45f;

        if (_totalHops == 0)
        {
            for (int k = 0; k < BinCount; k++)
            {
                _smoothedPower[k] = _power[k];
                float initNoise = MathF.Min(_power[k], broadbandFloorEstimate * 1.35f);
                _noisePsd[k] = MathF.Max(initNoise, 1e-11f);
                _subWindowMins[0, k] = _smoothedPower[k];
            }
        }
        else
        {
            for (int k = 0; k < BinCount; k++)
            {
                float sm = (0.68f * _smoothedPower[k]) + (0.32f * _power[k]);
                _smoothedPower[k] = sm;

                if (sm < _subWindowMins[_currentSubWindowIdx, k])
                {
                    _subWindowMins[_currentSubWindowIdx, k] = sm;
                }
            }
        }

        _hopsInSubWindow++;
        if (_hopsInSubWindow >= SubWindowHops)
        {
            _hopsInSubWindow = 0;
            _currentSubWindowIdx = (_currentSubWindowIdx + 1) % NumSubWindows;
            for (int k = 0; k < BinCount; k++)
            {
                _subWindowMins[_currentSubWindowIdx, k] = _smoothedPower[k];
            }
        }

        // Update Minimum-Statistics + speech-presence-gated noise PSD per bin
        int validSubWindows = (int)Math.Min(NumSubWindows, (_totalHops / SubWindowHops) + 1);
        for (int k = 0; k < BinCount; k++)
        {
            float minVal = _smoothedPower[k];
            for (int w = 0; w < validSubWindows; w++)
            {
                int idx = (_currentSubWindowIdx - w + NumSubWindows) % NumSubWindows;
                float candidate = _subWindowMins[idx, k];
                if (candidate < minVal)
                {
                    minVal = candidate;
                }
            }

            float minStatsEst = minVal * MinStatsBias;
            if (_smoothedPower[k] > broadbandFloorEstimate * 6.0f)
            {
                // Prevent continuous stationary carriers or long sustained vowels from being absorbed into noise PSD
                minStatsEst = MathF.Min(minStatsEst, broadbandFloorEstimate * 2.5f);
            }

            float currentNoise = _noisePsd[k];

            if (_totalHops < 12)
            {
                // Fast early convergence guided by cross-bin broadband floor
                float earlyTarget = MathF.Min(_smoothedPower[k], broadbandFloorEstimate * 1.35f);
                currentNoise = (0.75f * currentNoise) + (0.25f * MathF.Max(earlyTarget, minStatsEst));
            }
            else if (_smoothedPower[k] < currentNoise)
            {
                // Instant downward tracking when noise drops
                currentNoise = (0.4f * currentNoise) + (0.6f * _smoothedPower[k]);
            }
            else if (_power[k] < currentNoise * 2.8f)
            {
                // Low a-posteriori SNR -> likely noise-only bin, adapt upward gently
                currentNoise = (0.94f * currentNoise) + (0.06f * _smoothedPower[k]);
            }
            else
            {
                // Blend gently toward long-term minimum statistics so sustained noise shifts are tracked
                currentNoise = (0.985f * currentNoise) + (0.015f * minStatsEst);
            }

            _noisePsd[k] = MathF.Max(currentNoise, 1e-12f);
        }

        // 4. Decision-Directed Wiener Gain + Over-subtraction factor scaled by strength
        float overSubtraction = 1.0f + (1.35f * strength); // 1.0 .. 2.35
        float spectralFloor = MathF.Pow(10.0f, (-6.0f - (24.0f * strength)) / 20.0f); // -6 dB .. -30 dB

        float voiceBandSnrSum = 0.0f;
        int voiceBandBins = 0;

        for (int k = 0; k < BinCount; k++)
        {
            float noise = _noisePsd[k] * overSubtraction;
            float gamma = _power[k] / MathF.Max(noise, 1e-12f); // a-posteriori SNR
            float gammaMinusOne = MathF.Max(gamma - 1.0f, 0.0f);

            float xi = (DecisionDirectedAlpha * (_prevCleanPower[k] / MathF.Max(noise, 1e-12f)))
                     + ((1.0f - DecisionDirectedAlpha) * gammaMinusOne);

            float wienerGain = xi / (1.0f + xi);
            float blendedGain = (1.0f - strength) + (strength * MathF.Max(wienerGain, spectralFloor));
            _gains[k] = Math.Clamp(blendedGain, spectralFloor, 1.0f);

            if (k >= 2 && k <= 40) // ~187 Hz .. 3750 Hz speech band
            {
                voiceBandSnrSum += MathF.Min(_power[k] / MathF.Max(_noisePsd[k], 1e-12f), 40.0f);
                voiceBandBins++;
            }
        }

        // 5. 3-bin frequency smoothing on attenuated bins to eliminate musical-noise twinkles
        _smoothedGains[0] = _gains[0];
        _smoothedGains[BinCount - 1] = _gains[BinCount - 1];
        for (int k = 1; k < BinCount - 1; k++)
        {
            float g = _gains[k];
            _smoothedGains[k] = g < 0.45f
                ? (0.25f * _gains[k - 1]) + (0.50f * g) + (0.25f * _gains[k + 1])
                : g;
        }

        // Update clean power estimate and apply Hermitian-symmetric spectral gains
        for (int k = 0; k < BinCount; k++)
        {
            float g = _smoothedGains[k];
            _prevCleanPower[k] = _power[k] * g * g;
            _fftRe[k] *= g;
            _fftIm[k] *= g;
        }

        for (int k = 1; k < BinCount - 1; k++)
        {
            int mirror = FftSize - k;
            _fftRe[mirror] = _fftRe[k];
            _fftIm[mirror] = -_fftIm[k];
        }

        // Estimate voice activity probability from speech-band segmental SNR
        float avgVoiceRatio = voiceBandBins > 0 ? (voiceBandSnrSum / voiceBandBins) : 1.0f;
        float rawVad = Math.Clamp((avgVoiceRatio - 1.6f) / 4.5f, 0.0f, 1.0f);
        LastVadProbability = (0.65f * LastVadProbability) + (0.35f * rawVad);

        // 6. Inverse 512-pt FFT + root-Hann synthesis window + 50% Overlap-Add
        Fft(_fftRe, _fftIm, inverse: true);

        int outCap = _outputFifo.Length;
        for (int n = 0; n < HopSize; n++)
        {
            float sample = _olaAccum[n] + (_fftRe[n] * Window[n]);
            _outputFifo[_outputWritePos] = sample;
            _outputWritePos = (_outputWritePos + 1) % outCap;
            _olaAccum[n] = _fftRe[n + HopSize] * Window[n + HopSize];
        }

        _outputAvailable += HopSize;
        _totalHops++;
    }

    private static void Fft(float[] re, float[] im, bool inverse)
    {
        for (int i = 0; i < FftSize; i++)
        {
            int j = BitRev[i];
            if (j > i)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        float invSign = inverse ? 1.0f : -1.0f;
        int twiddleOffset = 0;

        for (int len = 2; len <= FftSize; len <<= 1)
        {
            int half = len >> 1;
            for (int i = 0; i < FftSize; i += len)
            {
                for (int j = 0; j < half; j++)
                {
                    float wCos = TwiddleCos[twiddleOffset + j];
                    float wSin = invSign * TwiddleSin[twiddleOffset + j];

                    int evenIdx = i + j;
                    int oddIdx = evenIdx + half;

                    float tRe = (wCos * re[oddIdx]) - (wSin * im[oddIdx]);
                    float tIm = (wSin * re[oddIdx]) + (wCos * im[oddIdx]);

                    re[oddIdx] = re[evenIdx] - tRe;
                    im[oddIdx] = im[evenIdx] - tIm;
                    re[evenIdx] += tRe;
                    im[evenIdx] += tIm;
                }
            }

            twiddleOffset += half;
        }

        if (inverse)
        {
            const float invN = 1.0f / FftSize;
            for (int i = 0; i < FftSize; i++)
            {
                re[i] *= invN;
                im[i] *= invN;
            }
        }
    }

    private static float[] CreateRootHannWindow()
    {
        var w = new float[FftSize];
        for (int n = 0; n < FftSize; n++)
        {
            double periodicHann = 0.5 * (1.0 - Math.Cos((2.0 * Math.PI * n) / FftSize));
            w[n] = (float)Math.Sqrt(periodicHann);
        }

        return w;
    }

    private static int[] CreateBitReversalTable()
    {
        var table = new int[FftSize];
        int bits = 9; // 2^9 = 512
        for (int i = 0; i < FftSize; i++)
        {
            int reversed = 0;
            int x = i;
            for (int b = 0; b < bits; b++)
            {
                reversed = (reversed << 1) | (x & 1);
                x >>= 1;
            }

            table[i] = reversed;
        }

        return table;
    }

    private static float[] CreateTwiddleTable(bool cosine)
    {
        // Sum of half-lengths for 2, 4, 8, ..., 512 is 511
        var table = new float[FftSize];
        int idx = 0;
        for (int len = 2; len <= FftSize; len <<= 1)
        {
            int half = len >> 1;
            for (int j = 0; j < half; j++)
            {
                double angle = (2.0 * Math.PI * j) / len;
                table[idx++] = cosine ? (float)Math.Cos(angle) : (float)Math.Sin(angle);
            }
        }

        return table;
    }
}
