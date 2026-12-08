using MirrorCamera.Core.Models;

namespace MirrorCamera.Core.Contracts;

public interface IPresetProfileService
{
    Task<IReadOnlyList<StudioProfile>> GetProfilesAsync(CancellationToken ct = default);
    Task<StudioProfile> SaveUserProfileAsync(
        string name,
        StudioEffectState videoState,
        AudioDenoiseSettings audioState,
        string? existingId = null,
        CancellationToken ct = default);
    Task DeleteUserProfileAsync(string profileId, CancellationToken ct = default);
}
