using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PokemonTRILauncher.Models;

public sealed class LauncherConfig
{
    public const string DefaultFileName = "launcher.config.json";

    public string GameName { get; set; } = "Pokémon TRI";
    public string GithubOwner { get; set; } = "TU_USUARIO";
    public string GithubRepo { get; set; } = "TU_REPOSITORIO";
    public string ManifestAssetName { get; set; } = "manifest.json";

    /// <summary>
    /// Carpeta donde vive el juego compilado (separada del launcher).
    /// Puede ser una ruta relativa al ejecutable del launcher o absoluta.
    /// </summary>
    public string GameDirectory { get; set; } = "Game";

    public string GameExecutable { get; set; } = "Game.exe";
    public string StagingDirectory { get; set; } = "_staging";
    public string StateFileName { get; set; } = "launcher_state.json";
    public string LogFileName { get; set; } = "launcher.log";

    public bool AutoCheckOnStartup { get; set; } = true;
    public bool AllowOfflinePlay { get; set; } = true;
    public bool MinimizeOnGameLaunch { get; set; } = false;
    public int RequestTimeoutSeconds { get; set; } = 30;
    public int DownloadTimeoutMinutes { get; set; } = 15;
    public int MaxConcurrentDownloads { get; set; } = 24;
    public int ParallelRangeStreams { get; set; } = 8;
    public int FullPackageThresholdFiles { get; set; } = 50;
    public int MaxDownloadRetries { get; set; } = 5;

    // Servidor cooperativo local (independiente de la carpeta original del juego)
    public string ServerDirectory { get; set; } = "Servidor";
    public string ServerExecutable { get; set; } = "ServidorPokemonTRI.exe";
    public int ServerPort { get; set; } = 5000;
    public bool ShowServerConsole { get; set; } = true;

    /// <summary>
    /// Si es true, excluye TODOS los archivos .rxdata (incluso Data/*.rxdata).
    /// En RPG Maker XP, Data/*.rxdata son archivos compilados del juego;
    /// mantenlo en false para actualizar mapas/scripts mientras proteges partidas guardadas.
    /// </summary>
    public bool ExcludeAllRxdata { get; set; } = false;

    /// <summary>
    /// Si es true, excluye cualquier archivo .rxdata ubicado en la raíz de la carpeta del juego
    /// (por ejemplo Game.rxdata, Save1.rxdata, etc.) sin bloquear Data/*.rxdata.
    /// </summary>
    public bool ExcludeRootRxdata { get; set; } = true;

    public List<string> ExcludedExtensions { get; set; } =
    [
        ".sav",
        ".save",
        ".bak",
        ".tmp",
        ".log"
    ];

    public List<string> ExcludedPaths { get; set; } =
    [
        "Saves/",
        "Save/",
        "Backups/",
        "Screenshots/",
        "launcher.config.json",
        "launcher_state.json",
        "local_config.json",
        "user_config.json",
        "local.cfg",
        "settings.ini",
        "mkxp.json"
    ];

    public List<string> ExcludedPatterns { get; set; } =
    [
        "Save*.rxdata",
        "Game.rxdata",
        "*save*.rxdata",
        "options.rxdata",
        "*.rxdata.bak"
    ];

    public bool VerifyExistingFilesWithSha256 { get; set; } = true;

    [JsonIgnore]
    public bool IsGitHubConfigured =>
        !string.IsNullOrWhiteSpace(GithubOwner) &&
        !string.IsNullOrWhiteSpace(GithubRepo) &&
        !GithubOwner.Equals("TU_USUARIO", StringComparison.OrdinalIgnoreCase) &&
        !GithubRepo.Equals("TU_REPOSITORIO", StringComparison.OrdinalIgnoreCase);

    public string ResolveGameDirectory(string baseDir) =>
        Path.GetFullPath(Path.IsPathRooted(GameDirectory)
            ? GameDirectory
            : Path.Combine(baseDir, GameDirectory));

    public string ResolveStagingDirectory(string baseDir) =>
        Path.GetFullPath(Path.IsPathRooted(StagingDirectory)
            ? StagingDirectory
            : Path.Combine(baseDir, StagingDirectory));

    public string ResolveStatePath(string baseDir) =>
        Path.GetFullPath(Path.Combine(baseDir, StateFileName));

    public string ResolveLogPath(string baseDir) =>
        Path.GetFullPath(Path.Combine(baseDir, LogFileName));

    public string ResolveGameExecutablePath(string baseDir) =>
        Path.Combine(ResolveGameDirectory(baseDir), GameExecutable);

    public string ResolveServerDirectory(string baseDir) =>
        Path.GetFullPath(Path.IsPathRooted(ServerDirectory)
            ? ServerDirectory
            : Path.Combine(baseDir, ServerDirectory));

    public string ResolveServerExecutablePath(string baseDir) =>
        Path.Combine(ResolveServerDirectory(baseDir), ServerExecutable);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    public static (LauncherConfig Config, string? Warning) Load(string baseDir)
    {
        var configPath = Path.Combine(baseDir, DefaultFileName);
        if (!File.Exists(configPath))
        {
            var defaultConfig = new LauncherConfig();
            try
            {
                File.WriteAllText(configPath, JsonSerializer.Serialize(defaultConfig, SerializerOptions));
            }
            catch
            {
                // Si el directorio es de solo lectura, usamos defaults en memoria.
            }

            return (defaultConfig,
                $"No se encontró '{DefaultFileName}'. Se creó una plantilla; configura githubOwner y githubRepo.");
        }

        try
        {
            var json = File.ReadAllText(configPath);
            var config = JsonSerializer.Deserialize<LauncherConfig>(json, SerializerOptions);
            if (config is null)
            {
                return (new LauncherConfig(),
                    $"'{DefaultFileName}' estaba vacío. Se usarán valores predeterminados.");
            }

            NormalizeConfig(config);
            return (config, null);
        }
        catch (Exception ex)
        {
            return (new LauncherConfig(),
                $"Error al leer '{DefaultFileName}': {ex.Message}. Se usarán valores predeterminados.");
        }
    }

    private static void NormalizeConfig(LauncherConfig config)
    {
        config.GameName = string.IsNullOrWhiteSpace(config.GameName) ? "Pokémon TRI" : config.GameName.Trim();
        config.GithubOwner = config.GithubOwner?.Trim() ?? string.Empty;
        config.GithubRepo = config.GithubRepo?.Trim() ?? string.Empty;
        config.ManifestAssetName = string.IsNullOrWhiteSpace(config.ManifestAssetName)
            ? "manifest.json"
            : config.ManifestAssetName.Trim();
        config.GameDirectory = string.IsNullOrWhiteSpace(config.GameDirectory) ? "Game" : config.GameDirectory.Trim();
        config.GameExecutable = string.IsNullOrWhiteSpace(config.GameExecutable) ? "Game.exe" : config.GameExecutable.Trim();
        config.StagingDirectory = string.IsNullOrWhiteSpace(config.StagingDirectory) ? "_staging" : config.StagingDirectory.Trim();
        config.StateFileName = string.IsNullOrWhiteSpace(config.StateFileName) ? "launcher_state.json" : config.StateFileName.Trim();
        config.LogFileName = string.IsNullOrWhiteSpace(config.LogFileName) ? "launcher.log" : config.LogFileName.Trim();
        config.ServerDirectory = string.IsNullOrWhiteSpace(config.ServerDirectory) ? "Servidor" : config.ServerDirectory.Trim();
        config.ServerExecutable = string.IsNullOrWhiteSpace(config.ServerExecutable) ? "ServidorPokemonTRI.exe" : config.ServerExecutable.Trim();
        config.ServerPort = Math.Clamp(config.ServerPort, 1, 65535);
        config.RequestTimeoutSeconds = Math.Clamp(config.RequestTimeoutSeconds, 5, 300);
        config.DownloadTimeoutMinutes = Math.Clamp(config.DownloadTimeoutMinutes, 1, 120);
        config.MaxConcurrentDownloads = Math.Clamp(config.MaxConcurrentDownloads, 1, 64);
        config.ParallelRangeStreams = Math.Clamp(config.ParallelRangeStreams, 1, 16);
        config.FullPackageThresholdFiles = Math.Clamp(config.FullPackageThresholdFiles, 1, 100000);
        config.MaxDownloadRetries = Math.Clamp(config.MaxDownloadRetries, 0, 10);
        config.ExcludedExtensions ??= [];
        config.ExcludedPaths ??= [];
        config.ExcludedPatterns ??= [];
    }
}
