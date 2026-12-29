using System.IO;
using System.Text.Json;

namespace PokemonTRILauncher.Models;

public sealed class LocalLauncherState
{
    public string? InstalledVersion { get; set; }
    public DateTimeOffset? LastCheckedUtc { get; set; }
    public DateTimeOffset? LastUpdatedUtc { get; set; }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static LocalLauncherState Load(string stateFilePath)
    {
        if (!File.Exists(stateFilePath))
        {
            return new LocalLauncherState();
        }

        try
        {
            var json = File.ReadAllText(stateFilePath);
            return JsonSerializer.Deserialize<LocalLauncherState>(json, SerializerOptions) ?? new LocalLauncherState();
        }
        catch
        {
            return new LocalLauncherState();
        }
    }

    public void Save(string stateFilePath)
    {
        var directory = Path.GetDirectoryName(stateFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = stateFilePath + ".tmp";
        var json = JsonSerializer.Serialize(this, SerializerOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, stateFilePath, overwrite: true);
    }
}
