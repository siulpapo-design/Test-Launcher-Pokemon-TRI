using System.Text.Json.Serialization;

namespace PokemonTRILauncher.Models;

public sealed class GameManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("game")]
    public string? Game { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("releaseDate")]
    public string? ReleaseDate { get; set; }

    [JsonPropertyName("executable")]
    public string? Executable { get; set; }

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }

    /// <summary>
    /// URL base opcional desde donde se pueden descargar archivos individuales por su ruta relativa
    /// (por ejemplo, GitHub Pages, CDN o raw.githubusercontent.com/{owner}/{repo}/{tag}/).
    /// </summary>
    [JsonPropertyName("baseUrl")]
    public string? BaseUrl { get; set; }

    [JsonPropertyName("excludedPatterns")]
    public List<string>? ExcludedPatterns { get; set; }

    /// <summary>
    /// Paquete completo ZIP opcional en el Release para instalaciones iniciales y actualizaciones grandes
    /// a máxima velocidad (evita miles de peticiones HTTP para archivos pequeños).
    /// </summary>
    [JsonPropertyName("fullPackage")]
    public FullPackageInfo? FullPackage { get; set; }

    /// <summary>
    /// Metadatos opcionales del ejecutable del launcher para auto-actualización sin reinstalar el juego.
    /// </summary>
    [JsonPropertyName("launcher")]
    public LauncherPackageInfo? Launcher { get; set; }

    [JsonPropertyName("files")]
    public List<ManifestFileEntry> Files { get; set; } = [];
}

public sealed class LauncherPackageInfo
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("assetName")]
    public string? AssetName { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }
}

public sealed class FullPackageInfo
{
    [JsonPropertyName("assetName")]
    public string? AssetName { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

public sealed class ManifestFileEntry
{
    /// <summary>
    /// Ruta relativa al directorio del juego usando barras '/'. Ej: "Data/Scripts.rxdata"
    /// </summary>
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// Hash SHA-256 en hexadecimal (minúsculas).
    /// </summary>
    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>
    /// Tamaño exacto del archivo en bytes.
    /// </summary>
    [JsonPropertyName("size")]
    public long Size { get; set; }

    /// <summary>
    /// Nombre opcional del asset subido al Release de GitHub (útil porque GitHub no permite '/' en nombres de assets).
    /// </summary>
    [JsonPropertyName("assetName")]
    public string? AssetName { get; set; }

    /// <summary>
    /// URL directa opcional de descarga (tiene prioridad sobre assetName y baseUrl).
    /// </summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

public sealed class GitHubReleaseInfo
{
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubReleaseAsset> Assets { get; set; } = [];
}

public sealed class GitHubReleaseAsset
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string BrowserDownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("digest")]
    public string? Digest { get; set; }
}
