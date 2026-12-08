using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using DirectShowLib;
using Microsoft.Win32;
using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;

namespace MirrorCamera.VirtualCam;

/// <summary>
/// Manages staging, HKCU (no-admin) &amp; HKLM (elevated) DirectShow registration, unregistration,
/// and 4-point live diagnostics for <c>MirrorCameraVCam.dll</c>.
/// </summary>
public sealed class VirtualCameraInstaller : IVirtualCameraInstaller
{
    private const int ErrorCancelled = 1223; // ERROR_CANCELLED (user declined UAC prompt)
    private const string MirrorMarkerValueName = "MirrorCameraMirroredFromHKLM";

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int DllInstallDelegate([MarshalAs(UnmanagedType.Bool)] bool bInstall, string? pszCmdLine);

    public string FilterDllPath => ResolveActiveOrCandidateDllPath();

    public VirtualCameraStatus GetStatus()
    {
        var regInfo = InspectRegistryRegistration();
        string? candidateDll = !string.IsNullOrWhiteSpace(regInfo.RegisteredDllPath) && File.Exists(regInfo.RegisteredDllPath)
            ? regInfo.RegisteredDllPath
            : FindSourceDllPath();

        bool isBinaryPresent = !string.IsNullOrWhiteSpace(candidateDll) && IsValidX64PeBinary(candidateDll, out _);
        var shmSnapshot = InspectSharedMemory();

        VirtualCameraState state;
        string message;

        if (!isBinaryPresent)
        {
            state = VirtualCameraState.Error;
            message = "MirrorCameraVCam.dll binary not found. Build native virtual camera module first.";
        }
        else if (!regInfo.IsRegistered)
        {
            state = VirtualCameraState.NotRegistered;
            message = "Not registered. Click Register to enable MirrorCamera Virtual Camera in Zoom & Teams.";
        }
        else if (shmSnapshot.IsActivelyStreaming)
        {
            state = VirtualCameraState.Streaming;
            message = shmSnapshot.ReaderCount > 0
                ? $"Live ({regInfo.ScopeLabel}) · Streaming {shmSnapshot.Width}×{shmSnapshot.Height} to {shmSnapshot.ReaderCount} app(s)."
                : $"Live ({regInfo.ScopeLabel}) · Ready for Zoom / Teams ({shmSnapshot.Width}×{shmSnapshot.Height}).";
        }
        else
        {
            state = VirtualCameraState.RegisteredIdle;
            message = $"Registered ({regInfo.ScopeLabel}) · Standby card active when Studio stream is paused.";
        }

        return new VirtualCameraStatus(
            State: state,
            IsFilterBinaryPresent: isBinaryPresent,
            IsRegisteredInDirectShow: regInfo.IsRegistered,
            RegistrationScope: regInfo.ScopeLabel,
            ActiveConsumerCount: shmSnapshot.ReaderCount,
            StatusMessage: message);
    }

    public Task<VirtualCameraDiagnosticsReport> RunDiagnosticsAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var status = GetStatus();
            var checks = new List<DiagnosticCheckItem>(4);

            // 1. Native x64 DLL Binary Check
            string dllPath = FilterDllPath;
            if (File.Exists(dllPath) && IsValidX64PeBinary(dllPath, out long byteSize))
            {
                checks.Add(new DiagnosticCheckItem(
                    Id: "dll-binary",
                    Title: "Native x64 Virtual Camera Filter Binary",
                    Severity: DiagnosticCheckSeverity.Pass,
                    Detail: $"Valid 64-bit COM DLL at '{dllPath}' ({byteSize / 1024.0:F1} KB)."));
            }
            else
            {
                checks.Add(new DiagnosticCheckItem(
                    Id: "dll-binary",
                    Title: "Native x64 Virtual Camera Filter Binary",
                    Severity: DiagnosticCheckSeverity.Fail,
                    Detail: $"Missing or invalid x64 binary at '{dllPath}'.",
                    RemediationHint: "Run native/MirrorCameraVCam/build_vcam.ps1 or reinstall MirrorCamera."));
            }

            // 2. DirectShow Video Input Category Enumeration & Coexistence Check
            var dshowCheck = RunDirectShowEnumerationCheck(status);
            checks.Add(dshowCheck);

            // 3. Shared Memory Video IPC Check
            var shm = InspectSharedMemory();
            if (!shm.Exists)
            {
                checks.Add(new DiagnosticCheckItem(
                    Id: "shm-ipc",
                    Title: "Shared Memory Video Frame Publisher",
                    Severity: DiagnosticCheckSeverity.Warning,
                    Detail: $"'{MirrorCamShmConstants.SharedMemoryName}' not opened yet (Virtual Camera outputs clean Standby Card until streaming starts).",
                    RemediationHint: "Enable the Virtual Camera toggle in the top bar to publish live Studio frames."));
            }
            else if (!shm.ValidHeader)
            {
                checks.Add(new DiagnosticCheckItem(
                    Id: "shm-ipc",
                    Title: "Shared Memory Video Frame Publisher",
                    Severity: DiagnosticCheckSeverity.Fail,
                    Detail: "Shared memory mapping exists with unexpected header signature/version.",
                    RemediationHint: "Restart MirrorCamera Studio to reinitialize the shared memory mapping."));
            }
            else if (shm.IsActivelyStreaming)
            {
                checks.Add(new DiagnosticCheckItem(
                    Id: "shm-ipc",
                    Title: "Shared Memory Video Frame Publisher",
                    Severity: DiagnosticCheckSeverity.Pass,
                    Detail: $"Streaming {shm.Width}×{shm.Height} BGRA32 frames (Frame #{shm.FrameCounter}, heartbeat {shm.HeartbeatAgeMs} ms ago)."));
            }
            else
            {
                checks.Add(new DiagnosticCheckItem(
                    Id: "shm-ipc",
                    Title: "Shared Memory Video Frame Publisher",
                    Severity: DiagnosticCheckSeverity.Warning,
                    Detail: $"Shared memory initialized ({shm.Width}×{shm.Height}) · Producer currently paused/idle (Standby Card active).",
                    RemediationHint: "Turn on Virtual Camera output to push live frames."));
            }

            // 4. Zoom / Microsoft Teams & Active Consumer Check
            var (isZoomRunning, isTeamsRunning, detectedApps) = DetectRunningConferencingApps();
            string appsSummary = detectedApps.Count > 0
                ? $"Detected running apps: {string.Join(", ", detectedApps)}."
                : "No Zoom or Microsoft Teams process currently running.";

            string consumerSummary = shm.ReaderCount > 0
                ? $"{shm.ReaderCount} client stream(s) actively reading MirrorCamera Virtual Camera."
                : "0 active client streams currently reading frames.";

            DiagnosticCheckSeverity appSeverity = status.IsRegisteredInDirectShow
                ? DiagnosticCheckSeverity.Pass
                : DiagnosticCheckSeverity.Warning;

            string? restartHint = (!status.IsRegisteredInDirectShow && (isZoomRunning || isTeamsRunning))
                ? "Register MirrorCamera Virtual Camera, then reopen Camera Settings in Zoom/Teams to refresh the camera list."
                : null;

            checks.Add(new DiagnosticCheckItem(
                Id: "client-apps",
                Title: "Zoom / Microsoft Teams & Consumer Status",
                Severity: appSeverity,
                Detail: $"{consumerSummary} {appsSummary}",
                RemediationHint: restartHint));

            return new VirtualCameraDiagnosticsReport(
                CheckedAtUtc: DateTimeOffset.UtcNow,
                Status: status,
                Checks: checks,
                IsZoomRunning: isZoomRunning,
                IsTeamsRunning: isTeamsRunning);
        }, ct);
    }

    public async Task<(bool Success, string Message)> RegisterVirtualCameraAsync(
        VirtualCameraRegistrationScope scope = VirtualCameraRegistrationScope.CurrentUserNoAdmin,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!TryStageDll(out string stagedDllPath, out string? stageNote, out string? stageError))
        {
            return (false, stageError ?? "Could not locate or stage MirrorCameraVCam.dll.");
        }

        if (scope == VirtualCameraRegistrationScope.CurrentUserNoAdmin)
        {
            // Zero-UAC registration via regsvr32 /s /n /i:user, with in-process DllInstall fallback
            var regResult = await RunRegsvr32Async($"/s /n /i:user \"{stagedDllPath}\"", elevate: false, ct).ConfigureAwait(false);
            if (!regResult.Success)
            {
                bool inProcOk = TryInvokeDllInstallInProcess(stagedDllPath, install: true, cmdLine: "user", out string? inProcErr);
                if (!inProcOk)
                {
                    return (false, $"Current-user registration failed: {inProcErr ?? regResult.ErrorMessage}");
                }
            }

            var status = GetStatus();
            if (status.IsRegisteredInDirectShow)
            {
                string suffix = string.IsNullOrWhiteSpace(stageNote) ? string.Empty : $" ({stageNote})";
                return (true, $"Registered '{MirrorCamShmConstants.FilterFriendlyName}' for Current User (HKCU, no Admin required).{suffix}");
            }

            return (false, "regsvr32 completed, but DirectShow HKCU registration keys were not verified.");
        }
        else
        {
            bool alreadyAdmin = IsCurrentProcessElevated();
            var regResult = await RunRegsvr32Async($"/s \"{stagedDllPath}\"", elevate: !alreadyAdmin, ct).ConfigureAwait(false);
            if (!regResult.Success)
            {
                if (regResult.WasCancelledByUser)
                {
                    return (false, "Administrator UAC prompt was cancelled. Tip: Use 'Register (Current User — No Admin)' to register without UAC.");
                }

                return (false, $"System-wide registration failed: {regResult.ErrorMessage}");
            }

            var status = GetStatus();
            if (status.IsRegisteredInDirectShow)
            {
                string suffix = string.IsNullOrWhiteSpace(stageNote) ? string.Empty : $" ({stageNote})";
                return (true, $"Registered '{MirrorCamShmConstants.FilterFriendlyName}' System-Wide (HKLM) for Zoom, Teams, Browsers & OBS.{suffix}");
            }

            return (false, "Elevated regsvr32 completed, but DirectShow HKLM registration keys were not verified.");
        }
    }

    public async Task<(bool Success, string Message)> UnregisterVirtualCameraAsync(
        bool includeSystemWideIfElevated = true,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var regInfo = InspectRegistryRegistration();
        if (!regInfo.InHkcu && !regInfo.InHklm)
        {
            return (true, "MirrorCamera Virtual Camera is already unregistered.");
        }

        string dllToUse = !string.IsNullOrWhiteSpace(regInfo.RegisteredDllPath) && File.Exists(regInfo.RegisteredDllPath)
            ? regInfo.RegisteredDllPath
            : (FindSourceDllPath() ?? GetStagedDllTargetPath());

        var messages = new List<string>();

        if (regInfo.InHkcu)
        {
            bool hkcuCleaned = false;
            if (File.Exists(dllToUse))
            {
                var res = await RunRegsvr32Async($"/s /u /n /i:user \"{dllToUse}\"", elevate: false, ct).ConfigureAwait(false);
                hkcuCleaned = res.Success;
                if (!hkcuCleaned)
                {
                    hkcuCleaned = TryInvokeDllInstallInProcess(dllToUse, install: false, cmdLine: "user", out _);
                }
            }

            // Ensure managed cleanup even if DLL was previously moved/deleted
            CleanupHkcuRegistryKeysManaged();
            messages.Add("Unregistered Current-User (HKCU) entry.");
        }

        if (regInfo.InHklm)
        {
            if (!includeSystemWideIfElevated && !IsCurrentProcessElevated())
            {
                return (false, "System-wide (HKLM) registration requires Administrator permission to remove.");
            }

            if (File.Exists(dllToUse))
            {
                bool alreadyAdmin = IsCurrentProcessElevated();
                var res = await RunRegsvr32Async($"/s /u \"{dllToUse}\"", elevate: !alreadyAdmin, ct).ConfigureAwait(false);
                if (!res.Success)
                {
                    if (res.WasCancelledByUser)
                    {
                        return (false, "Administrator UAC prompt was cancelled while removing System-Wide (HKLM) registration.");
                    }

                    return (false, $"Failed to remove HKLM registration: {res.ErrorMessage}");
                }

                messages.Add("Unregistered System-Wide (HKLM) entry.");
            }
            else if (IsCurrentProcessElevated())
            {
                CleanupHklmRegistryKeysManaged();
                messages.Add("Cleaned up orphaned HKLM registry keys.");
            }
            else
            {
                return (false, "Registered DLL is missing and Administrator privileges are needed to clean orphaned HKLM keys.");
            }
        }

        var updated = InspectRegistryRegistration();
        if (!updated.IsRegistered)
        {
            return (true, string.Join(" ", messages));
        }

        return (false, $"Partial unregistration: entry still present in {updated.ScopeLabel}.");
    }

    private static DiagnosticCheckItem RunDirectShowEnumerationCheck(VirtualCameraStatus status)
    {
        try
        {
            DsDevice[] devices = DsDevice.GetDevicesOfCat(FilterCategory.VideoInputDevice);
            try
            {
                var names = new List<string>(devices.Length);
                bool foundOurs = false;
                foreach (var dev in devices)
                {
                    string name = dev.Name ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        names.Add(name);
                    }

                    if (string.Equals(name, MirrorCamShmConstants.FilterFriendlyName, StringComparison.OrdinalIgnoreCase)
                        || (dev.DevicePath != null && dev.DevicePath.Contains(MirrorCamShmConstants.FilterClsidString, StringComparison.OrdinalIgnoreCase)))
                    {
                        foundOurs = true;
                    }
                }

                string othersList = names.Count > 0 ? string.Join(", ", names) : "none";

                if (foundOurs)
                {
                    return new DiagnosticCheckItem(
                        Id: "dshow-registry",
                        Title: "DirectShow Video Capture Category Enumeration",
                        Severity: DiagnosticCheckSeverity.Pass,
                        Detail: $"'{MirrorCamShmConstants.FilterFriendlyName}' is enumerated via DirectShow ({status.RegistrationScope}). Visible cameras ({names.Count}): {othersList}.");
                }

                return new DiagnosticCheckItem(
                    Id: "dshow-registry",
                    Title: "DirectShow Video Capture Category Enumeration",
                    Severity: status.IsRegisteredInDirectShow ? DiagnosticCheckSeverity.Fail : DiagnosticCheckSeverity.Warning,
                    Detail: $"'{MirrorCamShmConstants.FilterFriendlyName}' not yet enumerated. Currently visible ({names.Count}): {othersList}.",
                    RemediationHint: "Click 'Register (Current User — No Admin)' or 'Register System-Wide (Admin)' above.");
            }
            finally
            {
                foreach (var dev in devices)
                {
                    dev.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            return new DiagnosticCheckItem(
                Id: "dshow-registry",
                Title: "DirectShow Video Capture Category Enumeration",
                Severity: DiagnosticCheckSeverity.Warning,
                Detail: $"DirectShow enumeration check threw {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static (bool IsZoomRunning, bool IsTeamsRunning, List<string> DetectedApps) DetectRunningConferencingApps()
    {
        bool zoom = false;
        bool teams = false;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            Process[] procs = Process.GetProcesses();
            foreach (var p in procs)
            {
                try
                {
                    string name = p.ProcessName;
                    if (name.Equals("Zoom", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("CptHost", StringComparison.OrdinalIgnoreCase))
                    {
                        zoom = true;
                        found.Add("Zoom");
                    }
                    else if (name.Equals("ms-teams", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("Teams", StringComparison.OrdinalIgnoreCase))
                    {
                        teams = true;
                        found.Add("Microsoft Teams");
                    }
                    else if (name.Equals("obs64", StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add("OBS Studio");
                    }
                }
                catch
                {
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
        }

        return (zoom, teams, found.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static string GetStagedDllTargetPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, MirrorCamShmConstants.StagingSubdirectory, MirrorCamShmConstants.FilterDllFileName);
    }

    private static string ResolveActiveOrCandidateDllPath()
    {
        var reg = InspectRegistryRegistration();
        if (!string.IsNullOrWhiteSpace(reg.RegisteredDllPath) && File.Exists(reg.RegisteredDllPath))
        {
            return reg.RegisteredDllPath!;
        }

        string staged = GetStagedDllTargetPath();
        if (File.Exists(staged))
        {
            return staged;
        }

        return FindSourceDllPath() ?? staged;
    }

    private static string? FindSourceDllPath()
    {
        string baseDir = AppContext.BaseDirectory;

        string direct = Path.Combine(baseDir, MirrorCamShmConstants.FilterDllFileName);
        if (File.Exists(direct))
        {
            return Path.GetFullPath(direct);
        }

        string subNative = Path.Combine(baseDir, "native", MirrorCamShmConstants.FilterDllFileName);
        if (File.Exists(subNative))
        {
            return Path.GetFullPath(subNative);
        }

        DirectoryInfo? dir = new DirectoryInfo(baseDir);
        for (int depth = 0; depth < 7 && dir != null; depth++)
        {
            string artifactCandidate = Path.Combine(dir.FullName, "artifacts", "native", MirrorCamShmConstants.FilterDllFileName);
            if (File.Exists(artifactCandidate))
            {
                return Path.GetFullPath(artifactCandidate);
            }

            dir = dir.Parent;
        }

        string staged = GetStagedDllTargetPath();
        if (File.Exists(staged))
        {
            return staged;
        }

        return null;
    }

    private static bool TryStageDll(out string stagedDllPath, out string? stageNote, out string? error)
    {
        stagedDllPath = GetStagedDllTargetPath();
        stageNote = null;
        error = null;

        string? sourceDll = FindSourceDllPath();
        if (string.IsNullOrWhiteSpace(sourceDll) || !File.Exists(sourceDll))
        {
            error = $"Native virtual camera binary '{MirrorCamShmConstants.FilterDllFileName}' was not found in app directory or artifacts/native.";
            return false;
        }

        if (!IsValidX64PeBinary(sourceDll, out _))
        {
            error = $"Binary at '{sourceDll}' is not a valid 64-bit Windows PE DLL.";
            return false;
        }

        try
        {
            string stageDir = Path.GetDirectoryName(stagedDllPath)!;
            Directory.CreateDirectory(stageDir);

            if (!string.Equals(Path.GetFullPath(sourceDll), Path.GetFullPath(stagedDllPath), StringComparison.OrdinalIgnoreCase))
            {
                bool alreadyIdentical = File.Exists(stagedDllPath) && FilesAreIdentical(sourceDll, stagedDllPath);
                if (!alreadyIdentical)
                {
                    try
                    {
                        File.Copy(sourceDll, stagedDllPath, overwrite: true);
                    }
                    catch (Exception copyEx) when (copyEx is IOException or UnauthorizedAccessException)
                    {
                        if (File.Exists(stagedDllPath) && IsValidX64PeBinary(stagedDllPath, out _))
                        {
                            stageNote = "existing staged DLL is currently in use by an active camera client";
                        }
                        else
                        {
                            // Fallback to registering directly from sourceDll if LocalAppData staging cannot be written
                            stagedDllPath = Path.GetFullPath(sourceDll);
                            stageNote = "registered from build path";
                        }
                    }
                }
            }

            TryGrantReadExecuteAcls(stagedDllPath);
            return true;
        }
        catch (Exception ex)
        {
            // If LocalAppData is restricted, register directly from sourceDll
            if (File.Exists(sourceDll))
            {
                stagedDllPath = Path.GetFullPath(sourceDll);
                stageNote = $"using source path ({ex.GetType().Name})";
                return true;
            }

            error = $"Failed to stage {MirrorCamShmConstants.FilterDllFileName}: {ex.Message}";
            return false;
        }
    }

    private static void TryGrantReadExecuteAcls(string dllPath)
    {
        try
        {
            var fileInfo = new FileInfo(dllPath);
            if (!fileInfo.Exists)
            {
                return;
            }

            FileSecurity security = fileInfo.GetAccessControl();
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var appPackagesSid = new SecurityIdentifier("S-1-15-2-1"); // ALL APPLICATION PACKAGES (WebView2 / MSIX hosts)

            security.AddAccessRule(new FileSystemAccessRule(
                usersSid,
                FileSystemRights.ReadAndExecute,
                AccessControlType.Allow));

            security.AddAccessRule(new FileSystemAccessRule(
                appPackagesSid,
                FileSystemRights.ReadAndExecute,
                AccessControlType.Allow));

            fileInfo.SetAccessControl(security);
        }
        catch
        {
            // Non-fatal if ACL modification is unnecessary or disallowed in current context
        }
    }

    private static bool FilesAreIdentical(string pathA, string pathB)
    {
        try
        {
            var infoA = new FileInfo(pathA);
            var infoB = new FileInfo(pathB);
            if (!infoA.Exists || !infoB.Exists || infoA.Length != infoB.Length)
            {
                return false;
            }

            using var sA = File.OpenRead(pathA);
            using var sB = File.OpenRead(pathB);
            byte[] hashA = SHA256.HashData(sA);
            byte[] hashB = SHA256.HashData(sB);
            return CryptographicOperations.FixedTimeEquals(hashA, hashB);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidX64PeBinary(string path, out long fileLength)
    {
        fileLength = 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 512)
            {
                return false;
            }

            fileLength = info.Length;
            Span<byte> header = stackalloc byte[512];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int read = fs.Read(header);
            if (read < 128 || header[0] != (byte)'M' || header[1] != (byte)'Z')
            {
                return false;
            }

            int peOffset = BitConverter.ToInt32(header.Slice(0x3C, 4));
            if (peOffset < 0 || peOffset + 6 > read)
            {
                fs.Position = peOffset;
                Span<byte> peHdr = stackalloc byte[6];
                if (fs.Read(peHdr) < 6)
                {
                    return false;
                }

                return peHdr[0] == (byte)'P'
                       && peHdr[1] == (byte)'E'
                       && peHdr[2] == 0
                       && peHdr[3] == 0
                       && BitConverter.ToUInt16(peHdr.Slice(4, 2)) == 0x8664; // IMAGE_FILE_MACHINE_AMD64
            }

            return header[peOffset] == (byte)'P'
                   && header[peOffset + 1] == (byte)'E'
                   && header[peOffset + 2] == 0
                   && header[peOffset + 3] == 0
                   && BitConverter.ToUInt16(header.Slice(peOffset + 4, 2)) == 0x8664;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(bool Success, bool WasCancelledByUser, string ErrorMessage)> RunRegsvr32Async(
        string arguments,
        bool elevate,
        CancellationToken ct)
    {
        string regsvr32 = Path.Combine(Environment.SystemDirectory, "regsvr32.exe");
        if (!File.Exists(regsvr32))
        {
            regsvr32 = "regsvr32.exe";
        }

        var psi = new ProcessStartInfo
        {
            FileName = regsvr32,
            Arguments = arguments,
            UseShellExecute = elevate,
            CreateNoWindow = !elevate
        };

        if (elevate)
        {
            psi.Verb = "runas";
        }

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return (false, false, "Failed to start regsvr32.exe process.");
            }

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode == 0)
            {
                return (true, false, string.Empty);
            }

            return (false, false, $"regsvr32.exe exited with code 0x{proc.ExitCode:X8} ({proc.ExitCode}).");
        }
        catch (Win32Exception w32) when (w32.NativeErrorCode == ErrorCancelled)
        {
            return (false, true, "UAC elevation cancelled by user.");
        }
        catch (Exception ex)
        {
            return (false, false, ex.Message);
        }
    }

    private static bool TryInvokeDllInstallInProcess(string dllPath, bool install, string cmdLine, out string? error)
    {
        error = null;
        IntPtr hLib = IntPtr.Zero;
        try
        {
            hLib = NativeLibrary.Load(dllPath);
            if (!NativeLibrary.TryGetExport(hLib, "DllInstall", out IntPtr fnPtr))
            {
                error = "Export DllInstall not found in MirrorCameraVCam.dll.";
                return false;
            }

            var fn = Marshal.GetDelegateForFunctionPointer<DllInstallDelegate>(fnPtr);
            int hr = fn(install, cmdLine);
            if (hr >= 0)
            {
                return true;
            }

            error = $"DllInstall returned HRESULT 0x{hr:X8}.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (hLib != IntPtr.Zero)
            {
                NativeLibrary.Free(hLib);
            }
        }
    }

    private static bool IsCurrentProcessElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private readonly record struct RegistryStatusSnapshot(
        bool InHklm,
        bool InHkcu,
        string? RegisteredDllPath)
    {
        public bool IsRegistered => InHklm || InHkcu;
        public string ScopeLabel => InHklm ? "HKLM" : (InHkcu ? "HKCU" : "None");
    }

    private static RegistryStatusSnapshot InspectRegistryRegistration()
    {
        bool inHklm = CheckHiveRegistration(RegistryHive.LocalMachine, out string? hklmDll);
        bool inHkcu = CheckHiveRegistration(RegistryHive.CurrentUser, out string? hkcuDll);
        string? dllPath = hklmDll ?? hkcuDll;
        return new RegistryStatusSnapshot(inHklm, inHkcu, dllPath);
    }

    private static bool CheckHiveRegistration(RegistryHive hive, out string? dllPath)
    {
        dllPath = null;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            string instKeyPath = $@"Software\Classes\CLSID\{MirrorCamShmConstants.VideoInputDeviceCategoryClsidString}\Instance\{MirrorCamShmConstants.FilterClsidString}";
            string inprocKeyPath = $@"Software\Classes\CLSID\{MirrorCamShmConstants.FilterClsidString}\InprocServer32";

            using var instKey = baseKey.OpenSubKey(instKeyPath, writable: false);
            using var inprocKey = baseKey.OpenSubKey(inprocKeyPath, writable: false);
            if (instKey == null || inprocKey == null)
            {
                return false;
            }

            dllPath = inprocKey.GetValue(null) as string;
            return !string.IsNullOrWhiteSpace(dllPath);
        }
        catch
        {
            return false;
        }
    }

    private static void CleanupHkcuRegistryKeysManaged()
    {
        try
        {
            using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            hkcu.DeleteSubKeyTree($@"Software\Classes\CLSID\{MirrorCamShmConstants.VideoInputDeviceCategoryClsidString}\Instance\{MirrorCamShmConstants.FilterClsidString}", throwOnMissingSubKey: false);
            hkcu.DeleteSubKeyTree($@"Software\Classes\CLSID\{MirrorCamShmConstants.FilterClsidString}", throwOnMissingSubKey: false);

            string catInstPath = $@"Software\Classes\CLSID\{MirrorCamShmConstants.VideoInputDeviceCategoryClsidString}\Instance";
            using var instKey = hkcu.OpenSubKey(catInstPath, writable: true);
            if (instKey != null)
            {
                int nativeRemaining = 0;
                foreach (string subName in instKey.GetSubKeyNames())
                {
                    bool isMirrored = false;
                    using (var sub = instKey.OpenSubKey(subName, writable: false))
                    {
                        if (sub?.GetValue(MirrorMarkerValueName) is int marker && marker == 1)
                        {
                            isMirrored = true;
                        }
                    }

                    if (isMirrored)
                    {
                        instKey.DeleteSubKeyTree(subName, throwOnMissingSubKey: false);
                    }
                    else
                    {
                        nativeRemaining++;
                    }
                }

                if (nativeRemaining == 0)
                {
                    instKey.Close();
                    hkcu.DeleteSubKeyTree($@"Software\Classes\CLSID\{MirrorCamShmConstants.VideoInputDeviceCategoryClsidString}", throwOnMissingSubKey: false);
                }
            }
        }
        catch
        {
        }
    }

    private static void CleanupHklmRegistryKeysManaged()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            hklm.DeleteSubKeyTree($@"Software\Classes\CLSID\{MirrorCamShmConstants.VideoInputDeviceCategoryClsidString}\Instance\{MirrorCamShmConstants.FilterClsidString}", throwOnMissingSubKey: false);
            hklm.DeleteSubKeyTree($@"Software\Classes\CLSID\{MirrorCamShmConstants.FilterClsidString}", throwOnMissingSubKey: false);
        }
        catch
        {
        }
    }

    private readonly record struct SharedMemDiagnosticSnapshot(
        bool Exists,
        bool ValidHeader,
        bool IsActivelyStreaming,
        int Width,
        int Height,
        ulong FrameCounter,
        long HeartbeatAgeMs,
        int ReaderCount);

    private static unsafe SharedMemDiagnosticSnapshot InspectSharedMemory()
    {
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(
                MirrorCamShmConstants.SharedMemoryName,
                MemoryMappedFileRights.Read);

            using var accessor = mmf.CreateViewAccessor(
                0,
                MirrorCamShmConstants.HeaderBytes,
                MemoryMappedFileAccess.Read);

            byte* ptr = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            try
            {
                var hdr = (MirrorCamShmHeader*)ptr;
                if (hdr->Magic != MirrorCamShmConstants.Magic || hdr->Version != MirrorCamShmConstants.Version)
                {
                    return new SharedMemDiagnosticSnapshot(true, false, false, 0, 0, 0, 0, 0);
                }

                int prodState = Volatile.Read(ref hdr->ProducerState);
                ulong frameCount = Volatile.Read(ref hdr->FrameCounter);
                ulong hbMs = Volatile.Read(ref hdr->HeartbeatTickMs);
                int readers = Math.Max(0, Volatile.Read(ref hdr->ReaderCount));

                ulong nowMs = (ulong)Environment.TickCount64;
                long ageMs = nowMs >= hbMs ? (long)(nowMs - hbMs) : 0L;
                bool streaming = prodState == MirrorCamShmConstants.ProducerStateStreaming
                                 && frameCount > 0
                                 && ageMs <= MirrorCamShmConstants.StaleHeartbeatTimeoutMs;

                return new SharedMemDiagnosticSnapshot(
                    Exists: true,
                    ValidHeader: true,
                    IsActivelyStreaming: streaming,
                    Width: (int)hdr->Width,
                    Height: (int)hdr->Height,
                    FrameCounter: frameCount,
                    HeartbeatAgeMs: ageMs,
                    ReaderCount: readers);
            }
            finally
            {
                accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
        catch (FileNotFoundException)
        {
            return new SharedMemDiagnosticSnapshot(false, false, false, 0, 0, 0, 0, 0);
        }
        catch
        {
            return new SharedMemDiagnosticSnapshot(false, false, false, 0, 0, 0, 0, 0);
        }
    }
}
