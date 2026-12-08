using MirrorCamera.Core.Models;

namespace MirrorCamera.Core.Contracts;

public interface IAppSettingsService
{
    Task<AppPreferences> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(AppPreferences preferences, CancellationToken ct = default);
}
