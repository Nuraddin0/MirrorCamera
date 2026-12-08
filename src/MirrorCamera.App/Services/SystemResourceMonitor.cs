using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MirrorCamera.App.Services;

/// <summary>
/// Lightweight 1 Hz monitor of MirrorCamera's own CPU % and per-process Windows GPU %
/// (via PDH GPU Engine counters) with zero impact on the real-time video pipeline.
/// </summary>
public sealed class SystemResourceMonitor : IDisposable
{
    private const uint ERROR_SUCCESS = 0x00000000;
    private const uint PDH_MORE_DATA = 0x800007D2;
    private const uint PDH_FMT_DOUBLE = 0x00000200;

    private readonly Process _process;
    private readonly int _pid;
    private readonly int _cpuCount;

    private TimeSpan _lastCpuTime;
    private long _lastWallTicks;
    private double _smoothedCpuPercent;
    private bool _hasCpuSample;

    private IntPtr _pdhQuery;
    private readonly List<IntPtr> _gpuCounters = [];
    private double _smoothedGpuPercent;
    private bool _hasGpuCounters;
    private bool _gpuPrimed;
    private int _ticksSinceGpuExpand;
    private bool _disposed;

    public SystemResourceMonitor()
    {
        _process = Process.GetCurrentProcess();
        _pid = _process.Id;
        _cpuCount = Math.Max(1, Environment.ProcessorCount);

        _lastCpuTime = _process.TotalProcessorTime;
        _lastWallTicks = Stopwatch.GetTimestamp();

        TryRebuildGpuQuery();
    }

    public (double CpuPercent, double? GpuPercent) Sample()
    {
        if (_disposed)
        {
            return (0, null);
        }

        double cpu = SampleCpuPercent();
        double? gpu = SampleGpuPercent();
        return (cpu, gpu);
    }

    private double SampleCpuPercent()
    {
        try
        {
            long nowTicks = Stopwatch.GetTimestamp();
            TimeSpan nowCpu = _process.TotalProcessorTime;

            double elapsedSec = (nowTicks - _lastWallTicks) / (double)Stopwatch.Frequency;
            if (elapsedSec > 0.05)
            {
                double deltaCpuSec = (nowCpu - _lastCpuTime).TotalSeconds;
                double rawPct = Math.Clamp((deltaCpuSec / (elapsedSec * _cpuCount)) * 100.0, 0.0, 100.0);

                _smoothedCpuPercent = _hasCpuSample
                    ? (_smoothedCpuPercent * 0.45) + (rawPct * 0.55)
                    : rawPct;
                _hasCpuSample = true;

                _lastCpuTime = nowCpu;
                _lastWallTicks = nowTicks;
            }
        }
        catch
        {
            // Keep last valid CPU reading
        }

        return _smoothedCpuPercent;
    }

    private double? SampleGpuPercent()
    {
        try
        {
            _ticksSinceGpuExpand++;
            if (!_hasGpuCounters || _ticksSinceGpuExpand >= 6)
            {
                _ticksSinceGpuExpand = 0;
                TryRebuildGpuQuery();
            }

            if (!_hasGpuCounters || _pdhQuery == IntPtr.Zero)
            {
                return null;
            }

            uint status = PdhCollectQueryData(_pdhQuery);
            if (status != ERROR_SUCCESS)
            {
                return _gpuPrimed ? _smoothedGpuPercent : null;
            }

            if (!_gpuPrimed)
            {
                _gpuPrimed = true;
                return 0.0;
            }

            double total = 0.0;
            int validCount = 0;
            foreach (IntPtr counter in _gpuCounters)
            {
                if (PdhGetFormattedCounterValue(counter, PDH_FMT_DOUBLE, out _, out PDH_FMT_COUNTERVALUE val) == ERROR_SUCCESS &&
                    (val.CStatus == 0 || val.CStatus == 1) &&
                    !double.IsNaN(val.doubleValue) &&
                    !double.IsInfinity(val.doubleValue))
                {
                    total += Math.Max(0.0, val.doubleValue);
                    validCount++;
                }
            }

            if (validCount == 0)
            {
                return _smoothedGpuPercent;
            }

            double clamped = Math.Clamp(total, 0.0, 100.0);
            _smoothedGpuPercent = (_smoothedGpuPercent * 0.4) + (clamped * 0.6);
            return _smoothedGpuPercent;
        }
        catch
        {
            return null;
        }
    }

    private void TryRebuildGpuQuery()
    {
        try
        {
            string wildcard = $@"\GPU Engine(pid_{_pid}_*)\Utilization Percentage";
            uint bufLen = 0;
            uint expandStatus = PdhExpandWildCardPathW(null, wildcard, null, ref bufLen, 0);
            if (expandStatus != PDH_MORE_DATA || bufLen <= 2)
            {
                return;
            }

            char[] buffer = new char[bufLen];
            expandStatus = PdhExpandWildCardPathW(null, wildcard, buffer, ref bufLen, 0);
            if (expandStatus != ERROR_SUCCESS)
            {
                return;
            }

            List<string> paths = ParseMultiSz(buffer);
            if (paths.Count == 0)
            {
                return;
            }

            // Skip rebuild if engine count is unchanged and already primed
            if (_hasGpuCounters && paths.Count == _gpuCounters.Count)
            {
                return;
            }

            ClosePdhQuery();

            if (PdhOpenQueryW(null, IntPtr.Zero, out IntPtr newQuery) != ERROR_SUCCESS || newQuery == IntPtr.Zero)
            {
                return;
            }

            _pdhQuery = newQuery;
            foreach (string path in paths)
            {
                if (PdhAddEnglishCounterW(_pdhQuery, path, IntPtr.Zero, out IntPtr counter) == ERROR_SUCCESS &&
                    counter != IntPtr.Zero)
                {
                    _gpuCounters.Add(counter);
                }
            }

            if (_gpuCounters.Count > 0)
            {
                _hasGpuCounters = true;
                _gpuPrimed = PdhCollectQueryData(_pdhQuery) == ERROR_SUCCESS;
            }
            else
            {
                ClosePdhQuery();
            }
        }
        catch
        {
            ClosePdhQuery();
        }
    }

    private static List<string> ParseMultiSz(char[] buffer)
    {
        var list = new List<string>();
        int start = 0;
        for (int i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] == '\0')
            {
                if (i == start)
                {
                    break; // Double-null terminator
                }
                list.Add(new string(buffer, start, i - start));
                start = i + 1;
            }
        }
        return list;
    }

    private void ClosePdhQuery()
    {
        _gpuCounters.Clear();
        _hasGpuCounters = false;
        _gpuPrimed = false;
        if (_pdhQuery != IntPtr.Zero)
        {
            try { PdhCloseQuery(_pdhQuery); } catch { }
            _pdhQuery = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ClosePdhQuery();
        _process.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public double doubleValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhExpandWildCardPathW(
        string? szDataSource,
        string szWildCardPath,
        [Out] char[]? mszExpandedPathList,
        ref uint pcchPathListLength,
        uint dwFlags);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(
        IntPtr hQuery,
        string szFullCounterPath,
        IntPtr dwUserData,
        out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(
        IntPtr hCounter,
        uint dwFormat,
        out uint lpdwType,
        out PDH_FMT_COUNTERVALUE pValue);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);
}
