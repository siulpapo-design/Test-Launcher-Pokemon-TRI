using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using PokemonTRILauncher.Models;

namespace PokemonTRILauncher.Services;

public sealed class LauncherNetworkException : Exception
{
    public string UserMessage { get; }
    public string? Suggestion { get; }

    public LauncherNetworkException(string userMessage, string? suggestion = null, Exception? inner = null)
        : base(userMessage, inner)
    {
        UserMessage = userMessage;
        Suggestion = suggestion;
    }
}

public sealed record ReleaseFetchResult(GitHubReleaseInfo Release, GameManifest Manifest);

public sealed class GitHubReleaseService : IDisposable
{
    private readonly LauncherConfig _config;
    private readonly HttpClient _apiClient;
    private readonly HttpClient _downloadClient;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public GitHubReleaseService(LauncherConfig config)
    {
        _config = config;

        _apiClient = CreateClient(TimeSpan.FromSeconds(config.RequestTimeoutSeconds), maxConnectionsPerServer: 4);
        _apiClient.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _apiClient.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        _downloadClient = CreateClient(
            TimeSpan.FromMinutes(config.DownloadTimeoutMinutes),
            maxConnectionsPerServer: Math.Max(8, config.MaxConcurrentDownloads * 2));
    }

    public HttpClient DownloadClient => _downloadClient;

    public async Task<ReleaseFetchResult> FetchLatestReleaseAndManifestAsync(CancellationToken cancellationToken = default)
    {
        if (!_config.IsGitHubConfigured)
        {
            throw new LauncherNetworkException(
                "El launcher todavía no tiene configurado el repositorio de GitHub.",
                $"Edita '{LauncherConfig.DefaultFileName}' y reemplaza 'githubOwner' y 'githubRepo'.");
        }

        var apiUrl = $"https://api.github.com/repos/{Uri.EscapeDataString(_config.GithubOwner)}/{Uri.EscapeDataString(_config.GithubRepo)}/releases/latest";

        GitHubReleaseInfo release;
        try
        {
            using var response = await _apiClient.GetAsync(apiUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            EnsureGitHubResponseSucceeded(response, "consultar el último Release en GitHub");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            release = await JsonSerializer.DeserializeAsync<GitHubReleaseInfo>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new LauncherNetworkException("GitHub devolvió una respuesta vacía para el último Release.");
        }
        catch (LauncherNetworkException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LauncherNetworkException(
                "Tiempo de espera agotado al conectar con GitHub.",
                "Comprueba tu conexión a internet e inténtalo de nuevo.");
        }
        catch (HttpRequestException ex)
        {
            throw new LauncherNetworkException(
                "No se pudo conectar con GitHub.",
                "Verifica tu conexión a internet o que no haya un firewall bloqueando el acceso.",
                ex);
        }
        catch (JsonException ex)
        {
            throw new LauncherNetworkException(
                "La respuesta de GitHub no tiene un formato JSON válido.",
                "Inténtalo de nuevo más tarde.",
                ex);
        }

        var manifestAsset = release.Assets.FirstOrDefault(a =>
            a.Name.Equals(_config.ManifestAssetName, StringComparison.OrdinalIgnoreCase));

        if (manifestAsset is null || string.IsNullOrWhiteSpace(manifestAsset.BrowserDownloadUrl))
        {
            throw new LauncherNetworkException(
                $"El Release '{release.TagName}' no contiene el archivo '{_config.ManifestAssetName}'.",
                "Sube un manifest.json válido como asset del último Release en GitHub.");
        }

        var manifest = await DownloadManifestAsync(manifestAsset.BrowserDownloadUrl, release, cancellationToken)
            .ConfigureAwait(false);

        return new ReleaseFetchResult(release, manifest);
    }

    private async Task<GameManifest> DownloadManifestAsync(
        string manifestUrl,
        GitHubReleaseInfo release,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _apiClient.GetAsync(manifestUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            EnsureGitHubResponseSucceeded(response, $"descargar '{_config.ManifestAssetName}'");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var manifest = await JsonSerializer.DeserializeAsync<GameManifest>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            if (manifest is null)
            {
                throw new LauncherNetworkException($"El archivo '{_config.ManifestAssetName}' está vacío.");
            }

            if (string.IsNullOrWhiteSpace(manifest.Version))
            {
                manifest.Version = release.TagName;
            }

            if (string.IsNullOrWhiteSpace(manifest.Notes))
            {
                manifest.Notes = release.Body;
            }

            if (string.IsNullOrWhiteSpace(manifest.ReleaseDate) && release.PublishedAt.HasValue)
            {
                manifest.ReleaseDate = release.PublishedAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            }

            manifest.Files ??= [];
            return manifest;
        }
        catch (LauncherNetworkException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LauncherNetworkException(
                $"Tiempo de espera agotado al descargar '{_config.ManifestAssetName}'.",
                "Intenta buscar actualizaciones nuevamente.");
        }
        catch (HttpRequestException ex)
        {
            throw new LauncherNetworkException(
                $"No se pudo descargar '{_config.ManifestAssetName}' desde GitHub.",
                "Comprueba tu conexión a internet.",
                ex);
        }
        catch (JsonException ex)
        {
            throw new LauncherNetworkException(
                $"El archivo '{_config.ManifestAssetName}' del Release está corrupto o mal formado.",
                "Revisa la generación de manifest.json antes de publicar el Release.",
                ex);
        }
    }

    public static string? ResolveFileDownloadUrl(
        ManifestFileEntry entry,
        GameManifest manifest,
        GitHubReleaseInfo release)
    {
        if (!string.IsNullOrWhiteSpace(entry.Url))
        {
            return entry.Url.Trim();
        }

        if (!string.IsNullOrWhiteSpace(entry.AssetName))
        {
            var matched = release.Assets.FirstOrDefault(a =>
                a.Name.Equals(entry.AssetName, StringComparison.OrdinalIgnoreCase));
            if (matched is not null && !string.IsNullOrWhiteSpace(matched.BrowserDownloadUrl))
            {
                return matched.BrowserDownloadUrl;
            }
        }

        var normalized = ExclusionRules.NormalizeRelativePath(entry.Path);
        var flattenedCandidates = new[]
        {
            normalized,
            normalized.Replace('/', '.'),
            normalized.Replace('/', '_'),
            normalized.Replace("/", "__")
        };

        foreach (var candidate in flattenedCandidates)
        {
            var matched = release.Assets.FirstOrDefault(a =>
                a.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase));
            if (matched is not null && !string.IsNullOrWhiteSpace(matched.BrowserDownloadUrl))
            {
                return matched.BrowserDownloadUrl;
            }
        }

        if (!string.IsNullOrWhiteSpace(manifest.BaseUrl))
        {
            var baseUrl = manifest.BaseUrl.Trim().TrimEnd('/') + "/";
            var encodedPath = string.Join('/', normalized.Split('/').Select(Uri.EscapeDataString));
            return baseUrl + encodedPath;
        }

        return null;
    }

    private static void EnsureGitHubResponseSucceeded(HttpResponseMessage response, string actionDescription)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                throw new LauncherNetworkException(
                    $"No se encontró el repositorio o un Release publicado al {actionDescription} (HTTP 404).",
                    "Verifica githubOwner/githubRepo y que exista al menos un Release público (no borrador).");

            case HttpStatusCode.Forbidden:
            case HttpStatusCode.TooManyRequests:
                var resetHint = "Espera unos minutos antes de reintentar.";
                if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values) &&
                    long.TryParse(values.FirstOrDefault(), out var epoch))
                {
                    var resetTime = DateTimeOffset.FromUnixTimeSeconds(epoch).ToLocalTime();
                    resetHint = $"Límite de la API de GitHub alcanzado. Disponible de nuevo aprox. a las {resetTime:HH:mm}.";
                }
                throw new LauncherNetworkException(
                    $"GitHub rechazó la solicitud al {actionDescription} (HTTP {(int)response.StatusCode}).",
                    resetHint);

            case HttpStatusCode.Unauthorized:
                throw new LauncherNetworkException(
                    "El repositorio requiere autenticación (HTTP 401).",
                    "Asegúrate de que el repositorio de Releases sea público.");

            default:
                throw new LauncherNetworkException(
                    $"Error de servidor al {actionDescription} (HTTP {(int)response.StatusCode} {response.ReasonPhrase}).",
                    "Inténtalo de nuevo más tarde.");
        }
    }

    private static HttpClient CreateClient(TimeSpan timeout, int maxConnectionsPerServer)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = maxConnectionsPerServer,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        var client = new HttpClient(handler)
        {
            Timeout = timeout
        };

        // GitHub API exige User-Agent en todas las peticiones.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PokemonTRILauncher/1.0 (+https://github.com)");
        return client;
    }

    public void Dispose()
    {
        _apiClient.Dispose();
        _downloadClient.Dispose();
    }
}
