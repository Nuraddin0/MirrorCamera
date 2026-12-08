using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using DirectShowLib;
using MirrorCamera.Core.Models;
using MirrorCamera.VirtualCam;
using Xunit;
using Xunit.Abstractions;

namespace MirrorCamera.Tests;

[Collection("VirtualCameraExclusive")]
public sealed class VirtualCamTests
{
    private readonly ITestOutputHelper _output;

    public VirtualCamTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public unsafe void VirtualCameraPublisher_PublishesValidShmHeaderAndDoubleBufferedFrames()
    {
        const int width = 320;
        const int height = 180;
        const int stride = width * 4;
        byte[] frame1Bytes = new byte[stride * height];
        byte[] frame2Bytes = new byte[stride * height];

        // Frame 1: solid vivid blue (BGRA: FF, 40, 10, FF)
        for (int i = 0; i < frame1Bytes.Length; i += 4)
        {
            frame1Bytes[i + 0] = 0xFF;
            frame1Bytes[i + 1] = 0x40;
            frame1Bytes[i + 2] = 0x10;
            frame1Bytes[i + 3] = 0xFF;
        }

        // Frame 2: solid vivid emerald (BGRA: 81, B9, 10, FF)
        for (int i = 0; i < frame2Bytes.Length; i += 4)
        {
            frame2Bytes[i + 0] = 0x81;
            frame2Bytes[i + 1] = 0xB9;
            frame2Bytes[i + 2] = 0x10;
            frame2Bytes[i + 3] = 0xFF;
        }

        using var publisher = new VirtualCameraPublisher();
        publisher.StartPublishing(width, height, 30);
        Assert.True(publisher.IsPublishing);

        GCHandle h1 = GCHandle.Alloc(frame1Bytes, GCHandleType.Pinned);
        GCHandle h2 = GCHandle.Alloc(frame2Bytes, GCHandleType.Pinned);
        try
        {
            var buf1 = new VideoFrameBuffer
            {
                Data = h1.AddrOfPinnedObject(),
                Width = width,
                Height = height,
                Stride = stride,
                Format = PixelFormatType.Bgra32,
                TimestampTicks = 1_000_000,
                FrameIndex = 1
            };

            var buf2 = new VideoFrameBuffer
            {
                Data = h2.AddrOfPinnedObject(),
                Width = width,
                Height = height,
                Stride = stride,
                Format = PixelFormatType.Bgra32,
                TimestampTicks = 2_000_000,
                FrameIndex = 2
            };

            using var mmf = MemoryMappedFile.OpenExisting(MirrorCamShmConstants.SharedMemoryName, MemoryMappedFileRights.ReadWrite);
            using var accessor = mmf.CreateViewAccessor(0, MirrorCamShmConstants.TotalMappingBytes, MemoryMappedFileAccess.ReadWrite);

            byte* basePtr = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
            try
            {
                var header = (MirrorCamShmHeader*)basePtr;

                publisher.PublishFrame(in buf1);

                Assert.Equal(MirrorCamShmConstants.Magic, header->Magic);
                Assert.Equal(MirrorCamShmConstants.Version, header->Version);
                Assert.Equal((uint)width, header->Width);
                Assert.Equal((uint)height, header->Height);
                Assert.Equal((uint)stride, header->Stride);
                Assert.Equal(1, header->ProducerState);
                Assert.Equal((uint)MirrorCamShmConstants.Slot0Offset, header->Slot0Offset);
                Assert.Equal((uint)MirrorCamShmConstants.Slot1Offset, header->Slot1Offset);

                int slotAfterFrame1 = header->ActiveSlot;
                ulong counter1 = header->FrameCounter;
                Assert.True(counter1 >= 1);

                uint offset1 = slotAfterFrame1 == 0 ? header->Slot0Offset : header->Slot1Offset;
                Assert.Equal(0xFF, basePtr[offset1 + 0]);
                Assert.Equal(0x40, basePtr[offset1 + 1]);
                Assert.Equal(0x10, basePtr[offset1 + 2]);
                Assert.Equal(0xFF, basePtr[offset1 + 3]);

                // Publish second frame: slot must flip and counter must increment
                publisher.PublishFrame(in buf2);
                int slotAfterFrame2 = header->ActiveSlot;
                ulong counter2 = header->FrameCounter;

                Assert.Equal(slotAfterFrame1 ^ 1, slotAfterFrame2);
                Assert.Equal(counter1 + 1, counter2);

                uint offset2 = slotAfterFrame2 == 0 ? header->Slot0Offset : header->Slot1Offset;
                Assert.Equal(0x81, basePtr[offset2 + 0]);
                Assert.Equal(0xB9, basePtr[offset2 + 1]);
                Assert.Equal(0x10, basePtr[offset2 + 2]);
                Assert.Equal(0xFF, basePtr[offset2 + 3]);

                // Verify ActiveConsumerCount reflects ReaderCount in shared memory header
                int prevReaders = header->ReaderCount;
                try
                {
                    header->ReaderCount = 2;
                    Assert.Equal(2, publisher.ActiveConsumerCount);
                }
                finally
                {
                    header->ReaderCount = prevReaders;
                }

                publisher.StopPublishing();
                Assert.False(publisher.IsPublishing);
                Assert.Equal(0, header->ProducerState);
            }
            finally
            {
                if (basePtr != null)
                {
                    accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                }
            }
        }
        finally
        {
            h1.Free();
            h2.Free();
        }
    }

    [Fact]
    public async Task VirtualCameraInstaller_ValidatesDll_AndRegistersUnregistersWithoutShadowingExistingCameras()
    {
        var installer = new VirtualCameraInstaller();

        // 1. Verify native DLL binary exists and passes PE validation
        string dllPath = installer.FilterDllPath;
        Assert.False(string.IsNullOrWhiteSpace(dllPath));
        Assert.True(File.Exists(dllPath), $"Expected MirrorCameraVCam.dll at '{dllPath}'");

        bool hadPreExistingHklm = HasRegistryRegistration(Microsoft.Win32.RegistryHive.LocalMachine);
        _output.WriteLine($"Pre-existing HKLM registration: {hadPreExistingHklm}");

        // Snapshot non-MirrorCamera DirectShow devices before touching registration
        List<string> baselineOtherCameras = EnumerateDirectShowCameraNames()
            .Where(n => !n.Contains("MirrorCamera", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _output.WriteLine($"Baseline existing DirectShow cameras ({baselineOtherCameras.Count}): {string.Join(", ", baselineOtherCameras)}");

        // 2. Register in CurrentUserNoAdmin (HKCU)
        var (regSuccess, regMsg) = await installer.RegisterVirtualCameraAsync(VirtualCameraRegistrationScope.CurrentUserNoAdmin);
        _output.WriteLine($"Register HKCU: Success={regSuccess}, Message={regMsg}");
        Assert.True(regSuccess, regMsg);
        Assert.True(HasRegistryRegistration(Microsoft.Win32.RegistryHive.CurrentUser),
            "Expected HKCU CLSID and DirectShow Instance keys to be created by CurrentUserNoAdmin registration.");

        var statusAfterReg = installer.GetStatus();
        Assert.True(statusAfterReg.IsFilterBinaryPresent);
        Assert.True(statusAfterReg.IsRegisteredInDirectShow);
        Assert.Equal(hadPreExistingHklm ? "HKLM" : "HKCU", statusAfterReg.RegistrationScope);

        // Verify MirrorCamera Virtual Camera appears in DirectShow CLSID_VideoInputDeviceCategory
        // alongside all baseline cameras (e.g. OBS / NVIDIA Broadcast) without shadowing any of them
        List<string> camerasAfterReg = EnumerateDirectShowCameraNames();
        _output.WriteLine($"DirectShow cameras after HKCU register ({camerasAfterReg.Count}): {string.Join(", ", camerasAfterReg)}");
        int mirrorCamCount = camerasAfterReg.Count(n => string.Equals(n, MirrorCamShmConstants.FilterFriendlyName, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, mirrorCamCount);

        foreach (string existingCam in baselineOtherCameras)
        {
            Assert.Contains(camerasAfterReg, n => string.Equals(n, existingCam, StringComparison.OrdinalIgnoreCase));
        }

        // Verify 4-point diagnostics report passes DLL & DirectShow checks
        var diag = await installer.RunDiagnosticsAsync();
        Assert.Equal(4, diag.Checks.Count);
        Assert.Equal(DiagnosticCheckSeverity.Pass, diag.Checks.Single(c => c.Id == "dll-binary").Severity);
        Assert.Equal(DiagnosticCheckSeverity.Pass, diag.Checks.Single(c => c.Id == "dshow-registry").Severity);

        // 3. Unregister HKCU cleanly (non-elevated) and verify HKCU cleanup + preservation of baseline cameras
        var (unregSuccess, unregMsg) = await installer.UnregisterVirtualCameraAsync(includeSystemWideIfElevated: false);
        _output.WriteLine($"Unregister (non-elevated): Success={unregSuccess}, Message={unregMsg}");
        Assert.False(HasRegistryRegistration(Microsoft.Win32.RegistryHive.CurrentUser),
            "Expected HKCU registration keys to be completely removed after UnregisterVirtualCameraAsync.");

        List<string> camerasAfterUnreg = EnumerateDirectShowCameraNames();
        _output.WriteLine($"DirectShow cameras after HKCU unregister ({camerasAfterUnreg.Count}): {string.Join(", ", camerasAfterUnreg)}");
        foreach (string existingCam in baselineOtherCameras)
        {
            Assert.Contains(camerasAfterUnreg, n => string.Equals(n, existingCam, StringComparison.OrdinalIgnoreCase));
        }

        if (!hadPreExistingHklm)
        {
            Assert.True(unregSuccess, unregMsg);
            Assert.False(installer.GetStatus().IsRegisteredInDirectShow);
            Assert.DoesNotContain(camerasAfterUnreg, n => string.Equals(n, MirrorCamShmConstants.FilterFriendlyName, StringComparison.OrdinalIgnoreCase));

            // 4. Re-register in CurrentUserNoAdmin so system is left cleanly registered
            var (reRegSuccess, reRegMsg) = await installer.RegisterVirtualCameraAsync(VirtualCameraRegistrationScope.CurrentUserNoAdmin);
            _output.WriteLine($"Re-register HKCU: Success={reRegSuccess}, Message={reRegMsg}");
            Assert.True(reRegSuccess, reRegMsg);

            List<string> finalCameras = EnumerateDirectShowCameraNames();
            Assert.Contains(finalCameras, n => string.Equals(n, MirrorCamShmConstants.FilterFriendlyName, StringComparison.OrdinalIgnoreCase));
            foreach (string existingCam in baselineOtherCameras)
            {
                Assert.Contains(finalCameras, n => string.Equals(n, existingCam, StringComparison.OrdinalIgnoreCase));
            }
        }
        else
        {
            // Pre-existing system-wide HKLM remains active (non-elevated unregister must not pop UAC)
            Assert.Contains(camerasAfterUnreg, n => string.Equals(n, MirrorCamShmConstants.FilterFriendlyName, StringComparison.OrdinalIgnoreCase));
            Assert.True(installer.GetStatus().IsRegisteredInDirectShow);
            Assert.Equal("HKLM", installer.GetStatus().RegistrationScope);
        }
    }

    private static bool HasRegistryRegistration(Microsoft.Win32.RegistryHive hive)
    {
        using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, Microsoft.Win32.RegistryView.Registry64);
        string instPath = $@"Software\Classes\CLSID\{MirrorCamShmConstants.VideoInputDeviceCategoryClsidString}\Instance\{MirrorCamShmConstants.FilterClsidString}";
        string inprocPath = $@"Software\Classes\CLSID\{MirrorCamShmConstants.FilterClsidString}\InprocServer32";
        using var instKey = baseKey.OpenSubKey(instPath, writable: false);
        using var inprocKey = baseKey.OpenSubKey(inprocPath, writable: false);
        return instKey is not null && inprocKey is not null;
    }

    private static List<string> EnumerateDirectShowCameraNames()
    {
        var names = new List<string>();
        DsDevice[]? devices = DsDevice.GetDevicesOfCat(FilterCategory.VideoInputDevice);
        if (devices is null)
        {
            return names;
        }

        foreach (DsDevice dev in devices)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(dev.Name))
                {
                    names.Add(dev.Name.Trim());
                }
            }
            finally
            {
                dev.Dispose();
            }
        }

        return names;
    }
}
