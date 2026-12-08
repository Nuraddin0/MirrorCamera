using System.Reflection;
using System.Runtime.InteropServices;
using RNNoise.NET;

namespace MirrorCamera.AudioEngine.Dsp;

/// <summary>
/// Safe managed wrapper around native Mozilla RNNoise (via YellowDogMan.RRNoise.NET).
/// Handles [-1..1] &lt;-&gt; [-32767..32767] scaling, speech VAD extraction, and graceful fallback
/// if native rnnoise.dll cannot be loaded in constrained environments.
/// </summary>
internal sealed unsafe class RnNoiseWrapper : IDisposable
{
    public const int FrameSize = Native.FRAME_SIZE; // 480 samples (10 ms @ 48 kHz)

    private readonly float[] _scaledInput = new float[FrameSize];
    private readonly float[] _scaledOutput = new float[FrameSize];

    private IntPtr _state;
    private bool _disposed;

    static RnNoiseWrapper()
    {
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, ResolveRnNoiseLibrary);
        }
        catch
        {
            // Resolver may already be registered by host or test runner; safe to ignore.
        }
    }

    public RnNoiseWrapper()
    {
        TryInitializeState();
    }

    public bool IsAvailable => !_disposed && _state != IntPtr.Zero;

    public bool TryProcessFrame480(ReadOnlySpan<float> input480, Span<float> output480, out float vadProbability)
    {
        vadProbability = 0.0f;
        if (_disposed || _state == IntPtr.Zero || input480.Length < FrameSize || output480.Length < FrameSize)
        {
            return false;
        }

        try
        {
            for (int i = 0; i < FrameSize; i++)
            {
                float sample = Math.Clamp(input480[i], -1.0f, 1.0f);
                _scaledInput[i] = sample * Native.SIGNAL_SCALE;
            }

            fixed (float* inPtr = _scaledInput)
            fixed (float* outPtr = _scaledOutput)
            {
                vadProbability = Native.rnnoise_process_frame(_state, outPtr, inPtr);
            }

            for (int i = 0; i < FrameSize; i++)
            {
                float restored = _scaledOutput[i] * Native.SIGNAL_SCALE_INV;
                output480[i] = float.IsFinite(restored) ? Math.Clamp(restored, -1.0f, 1.0f) : 0.0f;
            }

            vadProbability = float.IsFinite(vadProbability) ? Math.Clamp(vadProbability, 0.0f, 1.0f) : 0.0f;
            return true;
        }
        catch
        {
            DestroyState();
            return false;
        }
    }

    public void Reset()
    {
        if (_disposed || _state == IntPtr.Zero)
        {
            return;
        }

        try
        {
            Native.rnnoise_init(_state, IntPtr.Zero);
        }
        catch
        {
            DestroyState();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DestroyState();
    }

    private void TryInitializeState()
    {
        try
        {
            _state = Native.rnnoise_create(IntPtr.Zero);
        }
        catch
        {
            _state = IntPtr.Zero;
        }
    }

    private void DestroyState()
    {
        IntPtr current = Interlocked.Exchange(ref _state, IntPtr.Zero);
        if (current != IntPtr.Zero)
        {
            try
            {
                Native.rnnoise_destroy(current);
            }
            catch
            {
                // Ignore native teardown failures
            }
        }
    }

    private static IntPtr ResolveRnNoiseLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, Native.LIBRARY_NAME, StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out IntPtr defaultHandle))
        {
            return defaultHandle;
        }

        string baseDir = AppContext.BaseDirectory;
        string[] candidatePaths =
        [
            Path.Combine(baseDir, "rnnoise.dll"),
            Path.Combine(baseDir, "runtimes", "win-x64", "native", "rnnoise.dll"),
            Path.Combine(Path.GetDirectoryName(assembly.Location) ?? baseDir, "rnnoise.dll"),
            Path.Combine(Path.GetDirectoryName(assembly.Location) ?? baseDir, "..", "..", "runtimes", "win-x64", "native", "rnnoise.dll")
        ];

        foreach (string candidate in candidatePaths)
        {
            try
            {
                string fullPath = Path.GetFullPath(candidate);
                if (File.Exists(fullPath) && NativeLibrary.TryLoad(fullPath, out IntPtr handle))
                {
                    return handle;
                }
            }
            catch
            {
                // Continue probing next candidate
            }
        }

        return IntPtr.Zero;
    }
}
