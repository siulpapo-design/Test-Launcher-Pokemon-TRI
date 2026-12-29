using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using PokemonTRILauncher.Models;

namespace PokemonTRILauncher.Services;

public enum UpdatePhase
{
    CheckingRelease,
    ComparingFiles,
    Downloading,
    Verifying,
    Applying,
    Completed
}

public sealed record UpdateProgress(
    UpdatePhase Phase,
    string StatusText,
    string? CurrentFile = null,
    int FilesCompleted = 0,
    int TotalFiles = 0,
    long BytesDownloaded = 0,
    long TotalBytes = 0,
    double SpeedBytesPerSecond = 0)
{
    public double Percentage => Phase switch
    {
        UpdatePhase.Completed => 100.0,
        UpdatePhase.ComparingFiles when TotalFiles > 0 => Math.Clamp(FilesCompleted * 100.0 / TotalFiles, 0, 100),
        UpdatePhase.Downloading when TotalBytes > 0 => Math.Clamp(BytesDownloaded * 100.0 / TotalBytes, 0, 100),
        UpdatePhase.Downloading when TotalFiles > 0 => Math.Clamp(FilesCompleted * 100.0 / TotalFiles, 0, 100),
        UpdatePhase.Verifying when TotalFiles > 0 => Math.Clamp(FilesCompleted * 100.0 / TotalFiles, 0, 100),
        UpdatePhase.Applying when TotalFiles > 0 => Math.Clamp(FilesCompleted * 100.0 / TotalFiles, 0, 100),
        _ => 0.0
    };
}

public sealed record PlannedFileUpdate(
    ManifestFileEntry Entry,
    string NormalizedRelativePath,
    string DestinationFullPath,
    string DownloadUrl,
    bool IsNew);

public sealed record UpdatePlan(
    GitHubReleaseInfo Release,
    GameManifest Manifest,
    List<PlannedFileUpdate> FilesToUpdate,
    int SkippedExcludedCount,
    int UpToDateCount)
{
    public long TotalDownloadBytes => FilesToUpdate.Sum(f => Math.Max(0, f.Entry.Size));
    public bool HasUpdates => FilesToUpdate.Count > 0;
}

public sealed class UpdateService
{
    private const int StreamBufferSize = 81920;

    private readonly LauncherConfig _config;
    private readonly GitHubReleaseService _gitHubService;
    private readonly string _launcherBaseDir;

    public UpdateService(LauncherConfig config, GitHubReleaseService gitHubService, string launcherBaseDir)
    {
        _config = config;
        _gitHubService = gitHubService;
        _launcherBaseDir = launcherBaseDir;
    }

    public async Task<UpdatePlan> CheckForUpdatesAsync(
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(new UpdateProgress(
            UpdatePhase.CheckingRelease,
            "Consultando el último Release en GitHub..."));

        var fetchResult = await _gitHubService
            .FetchLatestReleaseAndManifestAsync(cancellationToken)
            .ConfigureAwait(false);

        return await BuildPlanAsync(fetchResult.Release, fetchResult.Manifest, progress, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<UpdatePlan> BuildPlanAsync(
        GitHubReleaseInfo release,
        GameManifest manifest,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var gameDir = _config.ResolveGameDirectory(_launcherBaseDir);
        var exclusions = new ExclusionRules(_config, manifest.ExcludedPatterns);

        var filesToUpdate = new List<PlannedFileUpdate>();
        var skippedExcluded = 0;
        var upToDate = 0;
        var totalEntries = manifest.Files.Count;

        for (var i = 0; i < totalEntries; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entry = manifest.Files[i];
            var normalized = ExclusionRules.NormalizeRelativePath(entry.Path);

            progress?.Report(new UpdateProgress(
                UpdatePhase.ComparingFiles,
                $"Verificando archivos locales ({i + 1}/{totalEntries})...",
                CurrentFile: normalized,
                FilesCompleted: i,
                TotalFiles: totalEntries));

            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            if (exclusions.IsExcluded(normalized))
            {
                skippedExcluded++;
                continue;
            }

            if (!ExclusionRules.IsSafeRelativePath(normalized, gameDir, out var fullPath))
            {
                throw new InvalidOperationException(
                    $"El manifiesto contiene una ruta no válida o insegura: '{entry.Path}'.");
            }

            if (!HashService.IsValidSha256Hex(entry.Sha256))
            {
                throw new InvalidOperationException(
                    $"El manifiesto tiene un hash SHA-256 inválido para '{normalized}'.");
            }

            var isNew = !File.Exists(fullPath);
            var needsDownload = isNew;

            if (!isNew)
            {
                var fileInfo = new FileInfo(fullPath);
                if (entry.Size >= 0 && fileInfo.Length != entry.Size)
                {
                    needsDownload = true;
                }
                else if (_config.VerifyExistingFilesWithSha256)
                {
                    var localHash = await HashService.ComputeSha256Async(fullPath, cancellationToken)
                        .ConfigureAwait(false);
                    if (!HashService.AreHashesEqual(localHash, entry.Sha256))
                    {
                        needsDownload = true;
                    }
                }
            }

            if (!needsDownload)
            {
                upToDate++;
                continue;
            }

            var url = GitHubReleaseService.ResolveFileDownloadUrl(entry, manifest, release);
            if (string.IsNullOrWhiteSpace(url))
            {
                throw new LauncherNetworkException(
                    $"No se encontró URL de descarga para '{normalized}' en el Release '{release.TagName}'.",
                    "Incluye 'url', 'assetName' o 'baseUrl' en manifest.json, o verifica los assets subidos.");
            }

            filesToUpdate.Add(new PlannedFileUpdate(entry, normalized, fullPath, url, isNew));
        }

        progress?.Report(new UpdateProgress(
            UpdatePhase.ComparingFiles,
            filesToUpdate.Count == 0
                ? "Todos los archivos están actualizados."
                : $"{filesToUpdate.Count} archivo(s) requieren actualización.",
            FilesCompleted: totalEntries,
            TotalFiles: totalEntries));

        return new UpdatePlan(release, manifest, filesToUpdate, skippedExcluded, upToDate);
    }

    public async Task ApplyUpdateAsync(
        UpdatePlan plan,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!plan.HasUpdates)
        {
            SaveUpdatedState(plan.Manifest.Version);
            return;
        }

        var gameDir = _config.ResolveGameDirectory(_launcherBaseDir);
        var exeName = string.IsNullOrWhiteSpace(plan.Manifest.Executable)
            ? _config.GameExecutable
            : plan.Manifest.Executable;

        if (GameLaunchService.IsGameRunning(Path.Combine(gameDir, exeName)))
        {
            throw new InvalidOperationException(
                $"'{exeName}' está abierto. Cierra el juego antes de aplicar la actualización.");
        }

        var stagingRoot = _config.ResolveStagingDirectory(_launcherBaseDir);
        var sessionId = $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}";
        var downloadStagingDir = Path.Combine(stagingRoot, sessionId, "files");
        var backupDir = Path.Combine(stagingRoot, sessionId, "backup");

        Directory.CreateDirectory(downloadStagingDir);
        Directory.CreateDirectory(gameDir);

        var appliedItems = new List<(string DestPath, string? BackupPath, bool WasNew)>();
        var totalFiles = plan.FilesToUpdate.Count;
        var totalBytes = plan.TotalDownloadBytes;
        long bytesDownloaded = 0;
        var filesDownloaded = 0;
        var speedWatch = Stopwatch.StartNew();
        long lastReportMs = 0;
        var reportLock = new object();

        void ReportThrottled(UpdatePhase phase, string statusText, string? currentFile, bool force = false)
        {
            var elapsedMs = speedWatch.ElapsedMilliseconds;
            var shouldReport = force;

            if (!shouldReport)
            {
                lock (reportLock)
                {
                    if (elapsedMs - lastReportMs >= 80)
                    {
                        lastReportMs = elapsedMs;
                        shouldReport = true;
                    }
                }
            }
            else
            {
                lock (reportLock)
                {
                    lastReportMs = elapsedMs;
                }
            }

            if (!shouldReport)
            {
                return;
            }

            var currentBytes = Interlocked.Read(ref bytesDownloaded);
            var currentFiles = Volatile.Read(ref filesDownloaded);
            var speed = elapsedMs > 0 ? currentBytes * 1000.0 / elapsedMs : 0;

            progress?.Report(new UpdateProgress(
                phase,
                statusText,
                CurrentFile: currentFile,
                FilesCompleted: currentFiles,
                TotalFiles: totalFiles,
                BytesDownloaded: currentBytes,
                TotalBytes: Math.Max(totalBytes, currentBytes),
                SpeedBytesPerSecond: speed));
        }

        try
        {
            // 1. Descargar TODOS los archivos en paralelo a la carpeta temporal antes de reemplazar nada.
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = _config.MaxConcurrentDownloads,
                CancellationToken = cancellationToken
            };

            var createdDirs = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(
                StringComparer.OrdinalIgnoreCase);

            await Parallel.ForEachAsync(plan.FilesToUpdate, parallelOptions, async (item, ct) =>
            {
                var relativeOsPath = item.NormalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
                var tempFilePath = Path.Combine(downloadStagingDir, relativeOsPath);
                var tempParent = Path.GetDirectoryName(tempFilePath);
                if (!string.IsNullOrEmpty(tempParent) && createdDirs.TryAdd(tempParent, 0))
                {
                    Directory.CreateDirectory(tempParent);
                }

                await DownloadAndVerifyFileWithRetryAsync(
                    item,
                    tempFilePath,
                    onBytesAdded: delta =>
                    {
                        Interlocked.Add(ref bytesDownloaded, delta);
                        var doneCount = Volatile.Read(ref filesDownloaded);
                        ReportThrottled(
                            UpdatePhase.Downloading,
                            $"Descargando ({doneCount}/{totalFiles}): {item.NormalizedRelativePath}",
                            item.NormalizedRelativePath);
                    },
                    onFileVerified: () =>
                    {
                        var doneCount = Interlocked.Increment(ref filesDownloaded);
                        ReportThrottled(
                            UpdatePhase.Verifying,
                            $"Descargando y verificando SHA-256 ({doneCount}/{totalFiles})...",
                            item.NormalizedRelativePath,
                            force: doneCount == totalFiles);
                    },
                    ct).ConfigureAwait(false);
            }).ConfigureAwait(false);

            // 2. Reemplazar los archivos locales con respaldo para rollback en caso de error.
            var exclusions = new ExclusionRules(_config, plan.Manifest.ExcludedPatterns);
            for (var i = 0; i < totalFiles; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var item = plan.FilesToUpdate[i];

                // Defensa en profundidad: nunca sobrescribir un archivo excluido.
                if (exclusions.IsExcluded(item.NormalizedRelativePath))
                {
                    continue;
                }

                progress?.Report(new UpdateProgress(
                    UpdatePhase.Applying,
                    $"Instalando actualización ({i + 1}/{totalFiles})...",
                    CurrentFile: item.NormalizedRelativePath,
                    FilesCompleted: i,
                    TotalFiles: totalFiles,
                    BytesDownloaded: bytesDownloaded,
                    TotalBytes: totalBytes));

                var relativeOsPath = item.NormalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
                var stagedPath = Path.Combine(downloadStagingDir, relativeOsPath);
                var destParent = Path.GetDirectoryName(item.DestinationFullPath);
                if (!string.IsNullOrEmpty(destParent))
                {
                    Directory.CreateDirectory(destParent);
                }

                string? backupPath = null;
                var existedBefore = File.Exists(item.DestinationFullPath);

                if (existedBefore)
                {
                    backupPath = Path.Combine(backupDir, relativeOsPath);
                    var backupParent = Path.GetDirectoryName(backupPath);
                    if (!string.IsNullOrEmpty(backupParent))
                    {
                        Directory.CreateDirectory(backupParent);
                    }

                    File.Copy(item.DestinationFullPath, backupPath, overwrite: true);
                }

                MoveOrReplaceFile(stagedPath, item.DestinationFullPath);
                appliedItems.Add((item.DestinationFullPath, backupPath, !existedBefore));
            }

            SaveUpdatedState(plan.Manifest.Version);

            progress?.Report(new UpdateProgress(
                UpdatePhase.Completed,
                $"Actualización completada a la versión {plan.Manifest.Version}.",
                FilesCompleted: totalFiles,
                TotalFiles: totalFiles,
                BytesDownloaded: bytesDownloaded,
                TotalBytes: totalBytes));
        }
        catch
        {
            RollbackAppliedFiles(appliedItems);
            throw;
        }
        finally
        {
            TryDeleteDirectory(Path.Combine(stagingRoot, sessionId));
            TryDeleteDirectoryIfEmpty(stagingRoot);
        }
    }

    public void SaveCheckedState()
    {
        var statePath = _config.ResolveStatePath(_launcherBaseDir);
        var state = LocalLauncherState.Load(statePath);
        state.LastCheckedUtc = DateTimeOffset.UtcNow;
        state.Save(statePath);
    }

    public void SaveUpdatedState(string version)
    {
        var statePath = _config.ResolveStatePath(_launcherBaseDir);
        var state = LocalLauncherState.Load(statePath);
        state.InstalledVersion = version;
        state.LastCheckedUtc = DateTimeOffset.UtcNow;
        state.LastUpdatedUtc = DateTimeOffset.UtcNow;
        state.Save(statePath);
    }

    private async Task DownloadAndVerifyFileWithRetryAsync(
        PlannedFileUpdate item,
        string tempFilePath,
        Action<long> onBytesAdded,
        Action onFileVerified,
        CancellationToken cancellationToken)
    {
        var maxRetries = _config.MaxDownloadRetries;
        for (var attempt = 0; ; attempt++)
        {
            long bytesAddedThisAttempt = 0;
            try
            {
                await DownloadAndVerifyFileAsync(
                    item,
                    tempFilePath,
                    delta =>
                    {
                        bytesAddedThisAttempt += delta;
                        onBytesAdded(delta);
                    },
                    cancellationToken).ConfigureAwait(false);

                onFileVerified();
                return;
            }
            catch (Exception ex) when (attempt < maxRetries && IsTransientDownloadError(ex, cancellationToken))
            {
                if (bytesAddedThisAttempt > 0)
                {
                    onBytesAdded(-bytesAddedThisAttempt);
                }

                var delayMs = (int)Math.Min(4000, 400 * Math.Pow(2, attempt));
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransientDownloadError(Exception ex, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (ex is LauncherNetworkException netEx)
        {
            return netEx.InnerException is HttpRequestException ||
                   netEx.UserMessage.Contains("HTTP 429", StringComparison.Ordinal) ||
                   netEx.UserMessage.Contains("HTTP 408", StringComparison.Ordinal) ||
                   netEx.UserMessage.Contains("HTTP 5", StringComparison.Ordinal) ||
                   netEx.UserMessage.Contains("Tiempo de espera", StringComparison.Ordinal);
        }

        return ex is HttpRequestException || ex is IOException;
    }

    private async Task DownloadAndVerifyFileAsync(
        PlannedFileUpdate item,
        string tempFilePath,
        Action<long> onBytesAdded,
        CancellationToken cancellationToken)
    {
        long currentFileBytes = 0;

        try
        {
            using var response = await _gitHubService.DownloadClient
                .GetAsync(item.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var suggestion = response.StatusCode == HttpStatusCode.NotFound
                    ? $"Verifica que la ruta exista en GitHub: {item.DownloadUrl}"
                    : "Intenta actualizar nuevamente más tarde.";

                throw new LauncherNetworkException(
                    $"No se pudo descargar '{item.NormalizedRelativePath}' (HTTP {status}).",
                    suggestion);
            }

            await using var remoteStream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);

            await using var localStream = new FileStream(
                tempFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                StreamBufferSize,
                useAsync: true);

            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[StreamBufferSize];

            while (true)
            {
                var read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await localStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                sha256.AppendData(buffer, 0, read);
                currentFileBytes += read;
                onBytesAdded(read);
            }

            await localStream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var actualHash = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
            if (!HashService.AreHashesEqual(actualHash, item.Entry.Sha256))
            {
                throw new InvalidDataException(
                    $"El hash SHA-256 de '{item.NormalizedRelativePath}' no coincide. " +
                    $"Esperado: {item.Entry.Sha256}, recibido: {actualHash}.");
            }

            if (item.Entry.Size > 0 && currentFileBytes != item.Entry.Size)
            {
                throw new InvalidDataException(
                    $"El tamaño de '{item.NormalizedRelativePath}' no coincide. " +
                    $"Esperado: {item.Entry.Size} bytes, recibido: {currentFileBytes} bytes.");
            }
        }
        catch (LauncherNetworkException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LauncherNetworkException(
                $"Tiempo de espera agotado al descargar '{item.NormalizedRelativePath}'.",
                "Comprueba tu conexión a internet e inténtalo de nuevo.");
        }
        catch (HttpRequestException ex)
        {
            throw new LauncherNetworkException(
                $"Error de red al descargar '{item.NormalizedRelativePath}'.",
                "Comprueba tu conexión a internet e inténtalo de nuevo.",
                ex);
        }
    }

    private static void MoveOrReplaceFile(string sourcePath, string destinationPath)
    {
        var sourceRoot = Path.GetPathRoot(sourcePath);
        var destRoot = Path.GetPathRoot(destinationPath);

        if (string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase))
        {
            File.Move(sourcePath, destinationPath, overwrite: true);
        }
        else
        {
            var tempBesideDest = destinationPath + ".launcher_tmp";
            File.Copy(sourcePath, tempBesideDest, overwrite: true);
            File.Move(tempBesideDest, destinationPath, overwrite: true);
            File.Delete(sourcePath);
        }
    }

    private static void RollbackAppliedFiles(List<(string DestPath, string? BackupPath, bool WasNew)> appliedItems)
    {
        for (var i = appliedItems.Count - 1; i >= 0; i--)
        {
            var (destPath, backupPath, wasNew) = appliedItems[i];
            try
            {
                if (wasNew)
                {
                    if (File.Exists(destPath))
                    {
                        File.Delete(destPath);
                    }
                }
                else if (!string.IsNullOrEmpty(backupPath) && File.Exists(backupPath))
                {
                    File.Copy(backupPath, destPath, overwrite: true);
                }
            }
            catch
            {
                // Mejor esfuerzo durante rollback.
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // No bloquear al usuario si Windows mantiene un handle temporal.
        }
    }

    private static void TryDeleteDirectoryIfEmpty(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path, recursive: false);
            }
        }
        catch
        {
            // Ignorar.
        }
    }
}
