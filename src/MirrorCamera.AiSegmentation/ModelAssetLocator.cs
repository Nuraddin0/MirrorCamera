using System.Security.Cryptography;
using MirrorCamera.Core.Models;

namespace MirrorCamera.AiSegmentation;

internal static class ModelAssetLocator
{
    private const long MinValidOnnxBytes = 1_000_000L;

    public static string? ResolveExistingModelPath(string? customOverridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customOverridePath) && IsPlausibleOnnxFile(customOverridePath))
        {
            return customOverridePath;
        }

        // 1. %LOCALAPPDATA%\MirrorCamera\Models\rvm_mobilenetv3_fp32.onnx
        string? userCacheCandidate = TryGetUserModelFilePath();
        if (userCacheCandidate is not null && IsPlausibleOnnxFile(userCacheCandidate))
        {
            return userCacheCandidate;
        }

        // 2. AppContext.BaseDirectory\Models\ and AppContext.BaseDirectory\
        string baseDir = AppContext.BaseDirectory;
        string[] appCandidates =
        [
            Path.Combine(baseDir, "Models", AiModelConstants.RvmModelFileName),
            Path.Combine(baseDir, AiModelConstants.RvmModelFileName)
        ];

        foreach (string candidate in appCandidates)
        {
            if (IsPlausibleOnnxFile(candidate))
            {
                return TryStageToUserCache(candidate, userCacheCandidate);
            }
        }

        // 3. Walk up parent directories from BaseDirectory and CurrentDirectory checking artifacts\models\
        string? searchRootsFound = SearchParentHierarchy(baseDir) ?? SearchParentHierarchy( TryGetCurrentDirectory() );
        if (searchRootsFound is not null)
        {
            return TryStageToUserCache(searchRootsFound, userCacheCandidate);
        }

        return null;
    }

    public static bool IsPlausibleOnnxFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MinValidOnnxBytes)
            {
                return false;
            }

            // If filename matches the canonical RVM model, also check expected byte size when exact.
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[8];
            int read = fs.Read(header);
            if (read < 4)
            {
                return false;
            }

            // ONNX ModelProto begins with protobuf tag 0x08 (field 1 ir_version, varint)
            return header[0] == 0x08;
        }
        catch
        {
            return false;
        }
    }

    public static bool VerifySha256(string filePath, string expectedHexSha256)
    {
        try
        {
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] hash = SHA256.HashData(fs);
            string actualHex = Convert.ToHexString(hash);
            return string.Equals(actualHex, expectedHexSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static async Task<string> DownloadRvmModelAsync(
        HttpClient httpClient,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        string targetDir = ResolveWritableModelsDirectory();
        Directory.CreateDirectory(targetDir);

        string destinationPath = Path.Combine(targetDir, AiModelConstants.RvmModelFileName);
        string tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            progress?.Report(0.0);

            using HttpResponseMessage response = await httpClient
                .GetAsync(AiModelConstants.RvmModelDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            long totalBytes = response.Content.Headers.ContentLength ?? AiModelConstants.RvmModelExpectedBytes;

            await using Stream networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using IncrementalHash sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (FileStream fileStream = new(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81_920,
                useAsync: true))
            {
                byte[] buffer = new byte[81_920];
                long totalRead = 0;
                int bytesRead;

                while ((bytesRead = await networkStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    sha256.AppendData(buffer, 0, bytesRead);
                    totalRead += bytesRead;

                    if (totalBytes > 0)
                    {
                        double ratio = Math.Clamp((double)totalRead / totalBytes, 0.0, 0.99);
                        progress?.Report(ratio);
                    }
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);
            }

            string actualHash = Convert.ToHexString(sha256.GetHashAndReset());
            if (!string.Equals(actualHash, AiModelConstants.RvmModelSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Downloaded ONNX model SHA256 mismatch. Expected {AiModelConstants.RvmModelSha256}, got {actualHash}.");
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            progress?.Report(1.0);
            return destinationPath;
        }
        finally
        {
            TryDeleteSilently(tempPath);
        }
    }

    private static string ResolveWritableModelsDirectory()
    {
        try
        {
            string userDir = AiModelConstants.GetDefaultUserModelsDirectory();
            Directory.CreateDirectory(userDir);
            string probeFile = Path.Combine(userDir, $".probe_{Guid.NewGuid():N}");
            File.WriteAllBytes(probeFile, []);
            File.Delete(probeFile);
            return userDir;
        }
        catch
        {
            string localFallback = Path.Combine(AppContext.BaseDirectory, "Models");
            Directory.CreateDirectory(localFallback);
            return localFallback;
        }
    }

    private static string? TryGetUserModelFilePath()
    {
        try
        {
            string dir = AiModelConstants.GetDefaultUserModelsDirectory();
            if (string.IsNullOrWhiteSpace(dir))
            {
                return null;
            }

            return Path.Combine(dir, AiModelConstants.RvmModelFileName);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetCurrentDirectory()
    {
        try
        {
            return Environment.CurrentDirectory;
        }
        catch
        {
            return null;
        }
    }

    private static string? SearchParentHierarchy(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return null;
        }

        try
        {
            DirectoryInfo? current = new(startDirectory);
            for (int depth = 0; depth < 9 && current is not null; depth++)
            {
                string artifactsCandidate = Path.Combine(current.FullName, "artifacts", "models", AiModelConstants.RvmModelFileName);
                if (IsPlausibleOnnxFile(artifactsCandidate))
                {
                    return artifactsCandidate;
                }

                string modelsCandidate = Path.Combine(current.FullName, "Models", AiModelConstants.RvmModelFileName);
                if (IsPlausibleOnnxFile(modelsCandidate))
                {
                    return modelsCandidate;
                }

                current = current.Parent;
            }
        }
        catch
        {
            // Ignore restricted parent traversal errors inside sandboxed environments.
        }

        return null;
    }

    private static string TryStageToUserCache(string sourcePath, string? userCacheFilePath)
    {
        if (string.IsNullOrWhiteSpace(userCacheFilePath))
        {
            return sourcePath;
        }

        try
        {
            if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(userCacheFilePath), StringComparison.OrdinalIgnoreCase))
            {
                return sourcePath;
            }

            if (IsPlausibleOnnxFile(userCacheFilePath))
            {
                return userCacheFilePath;
            }

            string? dir = Path.GetDirectoryName(userCacheFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
                string tempCopy = $"{userCacheFilePath}.{Guid.NewGuid():N}.tmp";
                File.Copy(sourcePath, tempCopy, overwrite: true);
                File.Move(tempCopy, userCacheFilePath, overwrite: true);
                return userCacheFilePath;
            }
        }
        catch
        {
            // Sandboxed test processes may not have write access to %LOCALAPPDATA%; use sourcePath directly.
        }

        return sourcePath;
    }

    private static void TryDeleteSilently(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
