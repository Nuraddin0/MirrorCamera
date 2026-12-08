using System.Runtime.InteropServices;
using MirrorCamera.Core.Models;
using Xunit;

namespace MirrorCamera.Tests;

public class CoreContractTests
{
    [Fact]
    public unsafe void MirrorCamShmHeader_HasExact128ByteLayout()
    {
        Assert.Equal(128, sizeof(MirrorCamShmHeader));
        Assert.Equal(128, Marshal.SizeOf<MirrorCamShmHeader>());
        Assert.Equal(8_294_400, MirrorCamShmConstants.SlotCapacityBytes);
        Assert.Equal(128, MirrorCamShmConstants.Slot0Offset);
        Assert.Equal(8_294_528, MirrorCamShmConstants.Slot1Offset);
        Assert.Equal(16_588_928, MirrorCamShmConstants.TotalMappingBytes);
        Assert.Equal(0x4D435631u, MirrorCamShmConstants.Magic);
    }

    [Fact]
    public void StudioEffectState_Default_SupportsImmutableWithUpdates()
    {
        var initial = StudioEffectState.Default;
        var updated = initial with
        {
            Transform = initial.Transform with { MirrorHorizontal = false, Zoom = 1.5 },
            Background = initial.Background with { Mode = BackgroundEffectMode.PortraitBokeh, BlurStrength = 70 }
        };

        Assert.True(initial.Transform.MirrorHorizontal);
        Assert.False(updated.Transform.MirrorHorizontal);
        Assert.Equal(1.5, updated.Transform.Zoom);
        Assert.Equal(BackgroundEffectMode.PortraitBokeh, updated.Background.Mode);
    }
}
