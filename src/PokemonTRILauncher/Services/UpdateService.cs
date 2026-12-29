using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using PokemonTRILauncher.Models;

namespace PokemonTRILauncher.Services;

public enum UpdatePhase
{
    CheckingRelease,
    ComparingFiles,
    Downloading,
    Verifying,
    Extracting,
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
        UpdatePhase.Verifying when TotalBytes > 0 && TotalFiles <= 1 => 95.0,
        UpdatePhase.Verifying when TotalFiles > 0 => Math.Clamp(FilesCompleted * 100.0 / TotalFiles, 0, 100),
        UpdatePhase.Extracting when TotalFiles > 0 => Math.Clamp(FilesCompleted * 100.0 / TotalFiles, 0, 100),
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
    int UpToDateCount,
    string? FullPackageDownloadUrl = null)
{
    public long TotalDownloadBytes => FilesToUpdate.Sum(f => Math.Max(0, f.Entry.Size));
    public bool HasUpdates => FilesToUpdate.Count > 0;
    public bool HasValidFullPackage =>
        !string.IsNullOrWhiteSpace(FullPackageDownloadUrl) &&
        Manifest.FullPackage is { Size: > 0 } pkg &&
        HashService.IsValidSha256Hex(pkg.Sha256);
}

internal sealed class RollingSpeedTracker
{
    private const long WindowMs = 2000;
    private readonly Queue<(long TimestampMs, long TotalBytes)> _samples = new();
    private readonly object _lock = new();

    public double RecordAndCompute(long timestampMs, long totalBytes)
    {
        lock (_lock)
        {
            _samples.Enqueue((timestampMs, totalBytes));
            while (_samples.Count > 2 && timestampMs - _samples.Peek().TimestampMs > WindowMs)
            {
                _samples.Dequeue();
            }

            if (_samples.Count < 2)
            {
                return 0;
            }

            var oldest = _samples.Peek();
            var dtMs = timestampMs - oldest.TimestampMs;
            var dBytes = totalBytes - oldest.TotalBytes;
            if (dtMs <= 0 || dBytes < 0)
            {
                return 0;
            }

            return dBytes * 1000.0 / dtMs;
        }
    }
}

public sealed class UpdateService
{
    private const int StreamBufferSize = 131072; // 128 KB
    private const long MinChunkSizeForRangeDownload = 2 * 1024 * 1024; // 2 MB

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

        LauncherLogger.Info($"Buscando último Release en {_config.GithubOwner}/{_config.GithubRepo}...");

        var fetchResult = await _gitHubService
            .FetchLatestReleaseAndManifestAsync(cancellationToken)
            .ConfigureAwait(false);

        LauncherLogger.Info(
            $"Manifiesto obtenido: versión={fetchResult.Manifest.Version}, archivos={fetchResult.Manifest.Files.Count}, " +
            $"fullPackage={fetchResult.Manifest.FullPackage?.AssetName ?? "ninguno"}.");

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

            if (i % 50 == 0 || i == totalEntries - 1)
            {
                progress?.Report(new UpdateProgress(
                    UpdatePhase.ComparingFiles,
                    $"Verificando archivos locales ({i + 1}/{totalEntries})...",
                    CurrentFile: normalized,
                    FilesCompleted: i,
                    TotalFiles: totalEntries));
            }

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

        var fullPackageUrl = _gitHubService.ResolveFullPackageUrl(manifest, release);

        progress?.Report(new UpdateProgress(
            UpdatePhase.ComparingFiles,
            filesToUpdate.Count == 0
                ? "Todos los archivos están actualizados."
                : $"{filesToUpdate.Count} archivo(s) requieren actualización.",
            FilesCompleted: totalEntries,
            TotalFiles: totalEntries));

        return new UpdatePlan(release, manifest, filesToUpdate, skippedExcluded, upToDate, fullPackageUrl);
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
        var sessionDir = Path.Combine(stagingRoot, sessionId);
        var downloadStagingDir = Path.Combine(sessionDir, "files");
        var backupDir = Path.Combine(sessionDir, "backup");

        Directory.CreateDirectory(downloadStagingDir);
        Directory.CreateDirectory(gameDir);

        var appliedItems = new List<(string DestPath, string? BackupPath, bool WasNew)>();
        var totalFiles = plan.FilesToUpdate.Count;
        var totalBytes = plan.TotalDownloadBytes;

        try
        {
            var usedFullPackage = false;

            if (ShouldUseFullPackage(plan))
            {
                try
                {
                    LauncherLogger.Info(
                        $"Usando descarga rápida de paquete completo ({plan.Manifest.FullPackage!.AssetName}) para {totalFiles} archivos.");
                    await DownloadAndExtractFullPackageAsync(
                        plan,
                        sessionDir,
                        downloadStagingDir,
                        progress,
                        cancellationToken).ConfigureAwait(false);
                    usedFullPackage = true;
                }
                catch (LauncherNetworkException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    LauncherLogger.Warn(
                        $"Paquete completo no encontrado (404). Cambiando a descarga paralela por archivo: {ex.Message}");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LauncherLogger.Warn(
                        $"Falló el paquete completo ({ex.GetType().Name}: {ex.Message}). Cambiando a descarga paralela por archivo.");
                    TryDeleteDirectory(downloadStagingDir);
                    Directory.CreateDirectory(downloadStagingDir);
                }
            }

            if (!usedFullPackage)
            {
                LauncherLogger.Info(
                    $"Descargando {totalFiles} archivo(s) en paralelo (concurrencia={_config.MaxConcurrentDownloads})...");
                await DownloadFilesInParallelAsync(
                    plan,
                    downloadStagingDir,
                    progress,
                    cancellationToken).ConfigureAwait(false);
            }

            // Reemplazar los archivos locales con respaldo para rollback en caso de error.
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

                var relativeOsPath = item.NormalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
                var stagedPath = Path.Combine(downloadStagingDir, relativeOsPath);

                if (!File.Exists(stagedPath))
                {
                    throw new FileNotFoundException(
                        $"No se encontró el archivo preparado '{item.NormalizedRelativePath}' antes de instalar.");
                }

                if (i % 40 == 0 || i == totalFiles - 1)
                {
                    progress?.Report(new UpdateProgress(
                        UpdatePhase.Applying,
                        $"Instalando actualización ({i + 1}/{totalFiles})...",
                        CurrentFile: item.NormalizedRelativePath,
                        FilesCompleted: i,
                        TotalFiles: totalFiles,
                        BytesDownloaded: totalBytes,
                        TotalBytes: totalBytes));
                }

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
            LauncherLogger.Info($"Actualización completada a la versión {plan.Manifest.Version}.");

            progress?.Report(new UpdateProgress(
                UpdatePhase.Completed,
                $"Actualización completada a la versión {plan.Manifest.Version}.",
                FilesCompleted: totalFiles,
                TotalFiles: totalFiles,
                BytesDownloaded: totalBytes,
                TotalBytes: totalBytes));
        }
        catch (Exception ex)
        {
            LauncherLogger.Error("Error al aplicar la actualización", ex);
            RollbackAppliedFiles(appliedItems);
            throw;
        }
        finally
        {
            TryDeleteDirectory(sessionDir);
            TryDeleteDirectoryIfEmpty(stagingRoot);
        }
    }

    private bool ShouldUseFullPackage(UpdatePlan plan)
    {
        if (!plan.HasValidFullPackage)
        {
            return false;
        }

        var pkgSize = plan.Manifest.FullPackage!.Size;
        return plan.FilesToUpdate.Count >= _config.FullPackageThresholdFiles ||
               plan.TotalDownloadBytes >= (long)(pkgSize * 0.6);
    }

    private async Task DownloadAndExtractFullPackageAsync(
        UpdatePlan plan,
        string sessionDir,
        string downloadStagingDir,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        var pkg = plan.Manifest.FullPackage!;
        var url = plan.FullPackageDownloadUrl!;
        var zipPath = Path.Combine(sessionDir, "package.zip");
        var totalSize = pkg.Size;

        await DownloadSingleFileMultiRangeAsync(
            url,
            zipPath,
            totalSize,
            progress,
            cancellationToken).ConfigureAwait(false);

        progress?.Report(new UpdateProgress(
            UpdatePhase.Verifying,
            "Verificando integridad SHA-256 del paquete completo...",
            CurrentFile: pkg.AssetName ?? "package.zip",
            FilesCompleted: 0,
            TotalFiles: 1,
            BytesDownloaded: totalSize,
            TotalBytes: totalSize));

        var actualZipHash = await HashService.ComputeSha256Async(zipPath, cancellationToken).ConfigureAwait(false);
        if (!HashService.AreHashesEqual(actualZipHash, pkg.Sha256))
        {
            throw new InvalidDataException(
                $"El hash SHA-256 del paquete completo no coincide. Esperado: {pkg.Sha256}, recibido: {actualZipHash}.");
        }

        var neededPaths = new HashSet<string>(
            plan.FilesToUpdate.Select(f => f.NormalizedRelativePath),
            StringComparer.OrdinalIgnoreCase);
        var exclusions = new ExclusionRules(_config, plan.Manifest.ExcludedPatterns);

        var extracted = 0;
        var totalNeeded = plan.FilesToUpdate.Count;

        await Task.Run(() =>
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue; // Entrada de directorio
                }

                var normalized = ExclusionRules.NormalizeRelativePath(entry.FullName);
                if (exclusions.IsExcluded(normalized) || !neededPaths.Contains(normalized))
                {
                    continue;
                }

                if (!ExclusionRules.IsSafeRelativePath(normalized, downloadStagingDir, out var targetPath))
                {
                    throw new InvalidOperationException($"El paquete ZIP contiene una ruta insegura: '{entry.FullName}'.");
                }

                var parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent) && createdDirs.Add(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                entry.ExtractToFile(targetPath, overwrite: true);
                extracted++;

                if (extracted % 100 == 0 || extracted == totalNeeded)
                {
                    progress?.Report(new UpdateProgress(
                        UpdatePhase.Extracting,
                        $"Extrayendo archivos del paquete ({extracted}/{totalNeeded})...",
                        CurrentFile: normalized,
                        FilesCompleted: extracted,
                        TotalFiles: totalNeeded,
                        BytesDownloaded: totalSize,
                        TotalBytes: totalSize));
                }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task DownloadSingleFileMultiRangeAsync(
        string url,
        string destinationPath,
        long expectedSize,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        var speedWatch = Stopwatch.StartNew();
        var speedTracker = new RollingSpeedTracker();
        long bytesDownloaded = 0;
        long lastReportMs = 0;
        var reportLock = new object();

        void ReportProgress(long deltaBytes, bool force = false)
        {
            var currentBytes = Interlocked.Add(ref bytesDownloaded, deltaBytes);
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

            if (!shouldReport)
            {
                return;
            }

            var speed = speedTracker.RecordAndCompute(elapsedMs, currentBytes);
            progress?.Report(new UpdateProgress(
                UpdatePhase.Downloading,
                "Descargando paquete rápido del juego...",
                CurrentFile: Path.GetFileName(destinationPath),
                FilesCompleted: 0,
                TotalFiles: 1,
                BytesDownloaded: currentBytes,
                TotalBytes: Math.Max(expectedSize, currentBytes),
                SpeedBytesPerSecond: speed));
        }

        // Comprobar soporte de Range y tamaño real del archivo.
        var (resolvedUrl, contentLength, supportsRanges) =
            await ProbeDownloadAsync(url, cancellationToken).ConfigureAwait(false);

        var totalSize = contentLength > 0 ? contentLength : expectedSize;
        var streamCount = Math.Clamp(_config.ParallelRangeStreams, 1, 16);

        if (!supportsRanges || totalSize < MinChunkSizeForRangeDownload * 2 || streamCount <= 1)
        {
            LauncherLogger.Info($"Descargando paquete en flujo único ({totalSize} bytes)...");
            using var response = await _gitHubService.DownloadClient
                .GetAsync(resolvedUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            EnsureDownloadResponseOk(response, resolvedUrl, "paquete completo");

            await using var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var localStream = new FileStream(
                destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize, useAsync: true);

            var buffer = new byte[StreamBufferSize];
            while (true)
            {
                var read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                await localStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                ReportProgress(read);
            }

            ReportProgress(0, force: true);
            return;
        }

        // Preasignar archivo y descargar rangos en paralelo (satura conexiones simétricas rápidas).
        var chunkCount = (int)Math.Min(streamCount, Math.Max(1, totalSize / MinChunkSizeForRangeDownload));
        var chunkSize = totalSize / chunkCount;
        LauncherLogger.Info($"Descargando paquete en {chunkCount} conexiones paralelas ({totalSize} bytes)...");

        await using (var prealloc = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            prealloc.SetLength(totalSize);
        }

        var ranges = new List<(long Start, long End)>(chunkCount);
        for (var i = 0; i < chunkCount; i++)
        {
            var start = i * chunkSize;
            var end = (i == chunkCount - 1) ? totalSize - 1 : (start + chunkSize - 1);
            ranges.Add((start, end));
        }

        using var fileHandle = File.OpenHandle(
            destinationPath,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite,
            FileOptions.Asynchronous | FileOptions.RandomAccess);

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = chunkCount,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(ranges, parallelOptions, async (range, ct) =>
        {
            for (var attempt = 0; ; attempt++)
            {
                long chunkBytesWritten = 0;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, resolvedUrl);
                    request.Headers.Range = new RangeHeaderValue(range.Start, range.End);

                    using var response = await _gitHubService.DownloadClient
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);

                    if (response.StatusCode != HttpStatusCode.PartialContent && !response.IsSuccessStatusCode)
                    {
                        EnsureDownloadResponseOk(response, resolvedUrl, "paquete completo");
                    }

                    await using var remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var buffer = new byte[StreamBufferSize];
                    var offset = range.Start;

                    while (offset <= range.End)
                    {
                        var read = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read == 0) break;

                        var remaining = (int)Math.Min(read, range.End - offset + 1);
                        await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, remaining), offset, ct)
                            .ConfigureAwait(false);

                        offset += remaining;
                        chunkBytesWritten += remaining;
                        ReportProgress(remaining);
                    }

                    var expectedChunk = range.End - range.Start + 1;
                    if (chunkBytesWritten != expectedChunk)
                    {
                        throw new IOException($"Rango incompleto ({chunkBytesWritten}/{expectedChunk} bytes).");
                    }

                    return;
                }
                catch (Exception ex) when (attempt < _config.MaxDownloadRetries && IsTransientDownloadError(ex, ct))
                {
                    if (chunkBytesWritten > 0)
                    {
                        ReportProgress(-chunkBytesWritten);
                    }

                    var delayMs = ComputeRetryDelayMs(attempt);
                    LauncherLogger.Warn($"Reintentando rango {range.Start}-{range.End} (intento {attempt + 1}): {ex.Message}");
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
            }
        }).ConfigureAwait(false);

        ReportProgress(0, force: true);
    }

    private async Task<(string FinalUrl, long ContentLength, bool SupportsRanges)> ProbeDownloadAsync(
        string url,
        CancellationToken cancellationToken)
    {
        using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
        using var headResp = await _gitHubService.DownloadClient
            .SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        EnsureDownloadResponseOk(headResp, url, "paquete completo");

        var finalUrl = headResp.RequestMessage?.RequestUri?.ToString() ?? url;
        var length = headResp.Content.Headers.ContentLength ?? 0;
        var acceptRanges = headResp.Headers.AcceptRanges.Any(v =>
            v.Equals("bytes", StringComparison.OrdinalIgnoreCase));

        return (finalUrl, length, acceptRanges);
    }

    private async Task DownloadFilesInParallelAsync(
        UpdatePlan plan,
        string downloadStagingDir,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        var totalFiles = plan.FilesToUpdate.Count;
        var totalBytes = plan.TotalDownloadBytes;
        long bytesDownloaded = 0;
        var filesDownloaded = 0;
        var speedWatch = Stopwatch.StartNew();
        var speedTracker = new RollingSpeedTracker();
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
            var speed = speedTracker.RecordAndCompute(elapsedMs, currentBytes);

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

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _config.MaxConcurrentDownloads,
            CancellationToken = cancellationToken
        };

        var createdDirs = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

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
            catch (Exception ex) when (ShouldRetryFileError(ex, attempt, maxRetries, cancellationToken))
            {
                if (bytesAddedThisAttempt > 0)
                {
                    onBytesAdded(-bytesAddedThisAttempt);
                }

                var delayMs = ComputeRetryDelayMs(attempt);
                LauncherLogger.Warn(
                    $"Reintento {attempt + 1}/{maxRetries} para '{item.NormalizedRelativePath}' en {delayMs}ms: {ex.Message}");
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool ShouldRetryFileError(
        Exception ex,
        int attempt,
        int maxRetries,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || attempt >= maxRetries)
        {
            return false;
        }

        // Permitimos 1 reintento breve ante 404 por si fuera un caché momentáneo del CDN.
        if (ex is LauncherNetworkException { StatusCode: HttpStatusCode.NotFound })
        {
            return attempt == 0;
        }

        return IsTransientDownloadError(ex, cancellationToken);
    }

    private static bool IsTransientDownloadError(Exception ex, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (ex is LauncherNetworkException netEx)
        {
            if (netEx.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout ||
                (netEx.StatusCode.HasValue && (int)netEx.StatusCode.Value >= 500))
            {
                return true;
            }

            return netEx.InnerException is HttpRequestException or IOException or SocketException ||
                   netEx.UserMessage.Contains("Tiempo de espera", StringComparison.Ordinal);
        }

        return ex is HttpRequestException or IOException or SocketException or InvalidDataException;
    }

    private static int ComputeRetryDelayMs(int attempt)
    {
        var baseMs = (int)Math.Min(5000, 350 * Math.Pow(2, attempt));
        return baseMs + Random.Shared.Next(50, 250);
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

            EnsureDownloadResponseOk(response, item.DownloadUrl, item.NormalizedRelativePath);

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

    private static void EnsureDownloadResponseOk(HttpResponseMessage response, string url, string label)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = (int)response.StatusCode;
        var suggestion = response.StatusCode == HttpStatusCode.NotFound
            ? $"Verifica que la ruta exista en GitHub: {url}"
            : response.StatusCode == HttpStatusCode.TooManyRequests
                ? "GitHub limitó temporalmente las descargas. Reintenta en unos segundos."
                : "Intenta actualizar nuevamente más tarde.";

        throw new LauncherNetworkException(
            $"No se pudo descargar '{label}' (HTTP {status}).",
            suggestion,
            statusCode: response.StatusCode);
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
