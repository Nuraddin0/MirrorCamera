using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MirrorCamera.App.Services;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OverlayShape
{
    Wide16x9 = 0,
    Classic4x3 = 1,
    Square1x1 = 2,
    Circle = 3
}

public sealed record OverlaySettings(
    double Width = 300.0,
    double? Left = null,
    double? Top = null,
    OverlayShape Shape = OverlayShape.Wide16x9,
    int CornerIndex = 0);

public static class OverlaySettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static string GetFilePath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "MirrorCamera", "overlay.json");
    }

    public static OverlaySettings Load()
    {
        try
        {
            string path = GetFilePath();
            if (!File.Exists(path))
            {
                return new OverlaySettings();
            }

            string json = File.ReadAllText(path);
            OverlaySettings? parsed = JsonSerializer.Deserialize<OverlaySettings>(json, JsonOptions);
            if (parsed is null)
            {
                return new OverlaySettings();
            }

            return parsed with
            {
                Width = Math.Clamp(parsed.Width, 180.0, 560.0),
                CornerIndex = ((parsed.CornerIndex % 4) + 4) % 4
            };
        }
        catch
        {
            return new OverlaySettings();
        }
    }

    public static void Save(OverlaySettings settings)
    {
        try
        {
            string path = GetFilePath();
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmp = path + ".tmp";
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Non-fatal persistence failure (e.g. sandboxed/read-only environment)
        }
    }
}
