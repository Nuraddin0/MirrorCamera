using MirrorCamera.Core.Contracts;
using MirrorCamera.Core.Models;

namespace MirrorCamera.Infrastructure;

/// <summary>
/// Persists user studio preferences atomically in %LOCALAPPDATA%\MirrorCamera\settings.json
/// with resilient fallback to AppPreferences.CreateDefault() if missing or corrupt.
/// </summary>
public sealed class JsonAppSettingsService : IAppSettingsService
{
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly string _storageFilePath;

    public JsonAppSettingsService()
        : this(Path.Combine(AtomicJsonFileStore.GetAppDataDirectory(), "settings.json"))
    {
    }

    internal JsonAppSettingsService(string storageFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageFilePath);
        _storageFilePath = Path.GetFullPath(storageFilePath);
    }

    public string StorageFilePath => _storageFilePath;

    public static JsonAppSettingsService CreateForPath(string storageFilePath)
        => new(storageFilePath);

    public async Task<AppPreferences> LoadAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            AppPreferences? loaded = await AtomicJsonFileStore
                .TryReadAsync<AppPreferences>(_storageFilePath, ct)
                .ConfigureAwait(false);

            if (loaded is null)
            {
                return AppPreferences.CreateDefault();
            }

            return Normalize(loaded);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(AppPreferences preferences, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ct.ThrowIfCancellationRequested();

        AppPreferences normalized = Normalize(preferences);
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await AtomicJsonFileStore.WriteAtomicallyAsync(_storageFilePath, normalized, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static AppPreferences Normalize(AppPreferences prefs)
    {
        int width = prefs.PreferredWidth is >= 160 and <= 7680 ? prefs.PreferredWidth : 1280;
        int height = prefs.PreferredHeight is >= 120 and <= 4320 ? prefs.PreferredHeight : 720;
        int fps = prefs.PreferredFps is >= 1 and <= 240 ? prefs.PreferredFps : 30;
        string activeProfileId = string.IsNullOrWhiteSpace(prefs.ActiveProfileId)
            ? JsonPresetProfileService.StudioDefaultId
            : prefs.ActiveProfileId.Trim();

        return prefs with
        {
            PreferredWidth = width,
            PreferredHeight = height,
            PreferredFps = fps,
            ActiveProfileId = activeProfileId,
            Audio = prefs.EffectiveAudio
        };
    }
}
