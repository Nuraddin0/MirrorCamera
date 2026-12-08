using System.Buffers.Binary;
using NAudio.Wave;

namespace MirrorCamera.AudioEngine;

/// <summary>
/// Pure managed format decoder, multi-channel downmixer/upmixer, and stateful fractional-phase
/// resampler for converting arbitrary WASAPI capture/render MixFormats &lt;-&gt; 48,000 Hz Mono Float32
/// without MediaFoundation COM thread-apartment dependencies.
/// </summary>
internal sealed class AudioFormatConverter
{
    public const int TargetSampleRate = 48_000;

    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    private float[] _decodeMonoScratch = new float[4096];
    private double _inputResamplePos;
    private float _prevInputSample;
    private bool _hasPrevInputSample;

    private double _outputResamplePos;
    private float _prevOutputSample;
    private bool _hasPrevOutputSample;

    public void Reset()
    {
        _inputResamplePos = 0.0;
        _prevInputSample = 0.0f;
        _hasPrevInputSample = false;

        _outputResamplePos = 0.0;
        _prevOutputSample = 0.0f;
        _hasPrevOutputSample = false;
    }

    /// <summary>
    /// Converts raw WASAPI capture bytes of arbitrary channels, bit depth, and sample rate
    /// into 48,000 Hz mono float32 samples appended to <paramref name="destination"/>, returning count written.
    /// </summary>
    public int ConvertCaptureTo48kMono(
        ReadOnlySpan<byte> rawBytes,
        WaveFormat sourceFormat,
        Span<float> destination)
    {
        if (rawBytes.IsEmpty || destination.IsEmpty)
        {
            return 0;
        }

        int channels = Math.Max(1, sourceFormat.Channels);
        int bytesPerSample = Math.Max(1, sourceFormat.BitsPerSample / 8);
        int frameBytes = channels * bytesPerSample;
        int frameCount = rawBytes.Length / frameBytes;
        if (frameCount <= 0)
        {
            return 0;
        }

        if (_decodeMonoScratch.Length < frameCount)
        {
            _decodeMonoScratch = new float[Math.Max(frameCount, _decodeMonoScratch.Length * 2)];
        }

        bool isFloat = IsIeeeFloatFormat(sourceFormat);
        int bits = sourceFormat.BitsPerSample;
        float invChannels = 1.0f / channels;

        for (int f = 0; f < frameCount; f++)
        {
            int frameOffset = f * frameBytes;
            float sum = 0.0f;

            for (int ch = 0; ch < channels; ch++)
            {
                int sampleOffset = frameOffset + (ch * bytesPerSample);
                sum += DecodeSample(rawBytes.Slice(sampleOffset, bytesPerSample), isFloat, bits);
            }

            _decodeMonoScratch[f] = Math.Clamp(sum * invChannels, -1.0f, 1.0f);
        }

        ReadOnlySpan<float> monoSource = _decodeMonoScratch.AsSpan(0, frameCount);
        if (sourceFormat.SampleRate == TargetSampleRate)
        {
            int toCopy = Math.Min(monoSource.Length, destination.Length);
            monoSource.Slice(0, toCopy).CopyTo(destination);
            return toCopy;
        }

        return ResampleLinearStateful(
            monoSource,
            sourceFormat.SampleRate,
            TargetSampleRate,
            destination,
            ref _inputResamplePos,
            ref _prevInputSample,
            ref _hasPrevInputSample);
    }

    /// <summary>
    /// Converts processed 48,000 Hz mono float32 samples into raw bytes matching a WASAPI render MixFormat.
    /// Returns the number of bytes written into <paramref name="destinationBytes"/>.
    /// </summary>
    public int Convert48kMonoToRenderBytes(
        ReadOnlySpan<float> mono48kSamples,
        WaveFormat renderFormat,
        Span<float> resampleScratch,
        Span<byte> destinationBytes)
    {
        if (mono48kSamples.IsEmpty || destinationBytes.IsEmpty)
        {
            return 0;
        }

        ReadOnlySpan<float> resampledMono;
        if (renderFormat.SampleRate == TargetSampleRate)
        {
            resampledMono = mono48kSamples;
        }
        else
        {
            int written = ResampleLinearStateful(
                mono48kSamples,
                TargetSampleRate,
                renderFormat.SampleRate,
                resampleScratch,
                ref _outputResamplePos,
                ref _prevOutputSample,
                ref _hasPrevOutputSample);
            resampledMono = resampleScratch.Slice(0, written);
        }

        int channels = Math.Max(1, renderFormat.Channels);
        int bytesPerSample = Math.Max(1, renderFormat.BitsPerSample / 8);
        int frameBytes = channels * bytesPerSample;
        int maxFrames = Math.Min(resampledMono.Length, destinationBytes.Length / frameBytes);

        bool isFloat = IsIeeeFloatFormat(renderFormat);
        int bits = renderFormat.BitsPerSample;

        for (int f = 0; f < maxFrames; f++)
        {
            float sample = Math.Clamp(resampledMono[f], -1.0f, 1.0f);
            int frameOffset = f * frameBytes;

            // Route mono voice to L & R (channels 0 and 1); silence auxiliary surround channels if >2
            for (int ch = 0; ch < channels; ch++)
            {
                float chSample = ch < 2 ? sample : 0.0f;
                EncodeSample(chSample, destinationBytes.Slice(frameOffset + (ch * bytesPerSample), bytesPerSample), isFloat, bits);
            }
        }

        return maxFrames * frameBytes;
    }

    private static int ResampleLinearStateful(
        ReadOnlySpan<float> input,
        int sourceRate,
        int targetRate,
        Span<float> output,
        ref double pos,
        ref float prevSample,
        ref bool hasPrevSample)
    {
        if (input.IsEmpty || output.IsEmpty || sourceRate <= 0 || targetRate <= 0)
        {
            return 0;
        }

        if (!hasPrevSample)
        {
            prevSample = input[0];
            hasPrevSample = true;
        }

        double step = (double)sourceRate / targetRate;
        int outIdx = 0;

        while (pos < input.Length && outIdx < output.Length)
        {
            int idx0 = (int)Math.Floor(pos);
            double frac = pos - idx0;

            float s0 = idx0 < 0 ? prevSample : input[idx0];
            int idx1 = idx0 + 1;
            float s1 = idx1 < 0 ? prevSample : (idx1 < input.Length ? input[idx1] : input[^1]);

            output[outIdx++] = (float)(s0 + ((s1 - s0) * frac));
            pos += step;
        }

        pos -= input.Length;
        prevSample = input[^1];
        return outIdx;
    }

    private static bool IsIeeeFloatFormat(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            return true;
        }

        if (format is WaveFormatExtensible ext)
        {
            return ext.SubFormat == SubtypeIeeeFloat;
        }

        return false;
    }

    private static float DecodeSample(ReadOnlySpan<byte> bytes, bool isFloat, int bitsPerSample)
    {
        if (isFloat && bitsPerSample == 32 && bytes.Length >= 4)
        {
            float val = BitConverter.ToSingle(bytes);
            return float.IsFinite(val) ? val : 0.0f;
        }

        if (!isFloat && bitsPerSample == 16 && bytes.Length >= 2)
        {
            short s = BinaryPrimitives.ReadInt16LittleEndian(bytes);
            return s / 32768.0f;
        }

        if (!isFloat && bitsPerSample == 24 && bytes.Length >= 3)
        {
            int s24 = bytes[0] | (bytes[1] << 8) | ((sbyte)bytes[2] << 16);
            return s24 / 8388608.0f;
        }

        if (!isFloat && bitsPerSample == 32 && bytes.Length >= 4)
        {
            int s32 = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            return s32 / 2147483648.0f;
        }

        if (!isFloat && bitsPerSample == 8 && bytes.Length >= 1)
        {
            return (bytes[0] - 128) / 128.0f;
        }

        return 0.0f;
    }

    private static void EncodeSample(float sample, Span<byte> dst, bool isFloat, int bitsPerSample)
    {
        if (isFloat && bitsPerSample == 32 && dst.Length >= 4)
        {
            BitConverter.TryWriteBytes(dst, sample);
            return;
        }

        if (bitsPerSample == 16 && dst.Length >= 2)
        {
            short s16 = (short)Math.Clamp((int)MathF.Round(sample * 32767.0f), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(dst, s16);
            return;
        }

        if (bitsPerSample == 24 && dst.Length >= 3)
        {
            int s24 = Math.Clamp((int)MathF.Round(sample * 8388607.0f), -8388608, 8388607);
            dst[0] = (byte)(s24 & 0xFF);
            dst[1] = (byte)((s24 >> 8) & 0xFF);
            dst[2] = (byte)((s24 >> 16) & 0xFF);
            return;
        }

        if (bitsPerSample == 32 && dst.Length >= 4)
        {
            int s32 = (int)Math.Clamp((long)Math.Round(sample * 2147483647.0), int.MinValue, int.MaxValue);
            BinaryPrimitives.WriteInt32LittleEndian(dst, s32);
        }
    }
}
