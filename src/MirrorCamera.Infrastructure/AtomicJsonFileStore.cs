using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MirrorCamera.Infrastructure;

/// <summary>
/// Provides crash-safe atomic JSON persistence (%LOCALAPPDATA%\MirrorCamera) using temporary
/// sibling files flushed to disk and atomically renamed via File.Move(..., overwrite: true).
/// </summary>
internal static class AtomicJsonFileStore
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters =
        {
            new JsonStringEnumConverter()
        }
    };

    public static string GetAppDataDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.Combine(Path.GetTempPath(), "MirrorCameraLocalAppData");
        }

        return Path.Combine(localAppData, "MirrorCamera");
    }

    public static async Task<T?> TryReadAsync<T>(string filePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(filePath))
        {
            return default;
        }

        try
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 4096,
                useAsync: true);

            if (stream.Length == 0)
            {
                return default;
            }

            return await JsonSerializer.DeserializeAsync<T>(stream, SerializerOptions, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Corrupt JSON or transient lock -> caller falls back safely to defaults
            return default;
        }
    }

    public static async Task WriteAtomicallyAsync<T>(string filePath, T value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string fullPath = Path.GetFullPath(filePath);
        string directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException($"Invalid storage path: '{filePath}'.");

        Directory.CreateDirectory(directory);

        string tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(value, SerializerOptions);
            byte[] utf8Bytes = Encoding.UTF8.GetBytes(json);

            await using (var tempStream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                options: FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await tempStream.WriteAsync(utf8Bytes, ct).ConfigureAwait(false);
                await tempStream.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of orphan temporary file
                }
            }
        }
    }
}
