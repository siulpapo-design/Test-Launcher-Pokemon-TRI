using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using PokemonTRILauncher.Models;

namespace PokemonTRILauncher.Services;

public sealed record LauncherUpdateInfo(
    LauncherPackageInfo Package,
    string DownloadUrl,
    string CurrentVersion);

public sealed class LauncherSelfUpdateService
{
    private const int StreamBufferSize = 131072;

    private readonly LauncherConfig _config;
    private readonly GitHubReleaseService _gitHubService;
    private readonly string _launcherBaseDir;

    public LauncherSelfUpdateService(
        LauncherConfig config,
        GitHubReleaseService gitHubService,
        string launcherBaseDir)
    {
        _config = config;
        _gitHubService = gitHubService;
        _launcherBaseDir = launcherBaseDir;
    }

    public static string GetCurrentVersion()
    {
        var infoVer = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+');
            return (plusIdx >= 0 ? infoVer[..plusIdx] : infoVer).Trim().TrimStart('v', 'V');
        }

        var asmVer = Assembly.GetExecutingAssembly().GetName().Version;
        return asmVer is not null ? $"{asmVer.Major}.{asmVer.Minor}.{asmVer.Build}" : "1.0.0";
    }

    public async Task<LauncherUpdateInfo?> CheckLauncherUpdateAsync(
        GameManifest manifest,
        GitHubReleaseInfo release,
        CancellationToken cancellationToken = default)
    {
        var pkg = manifest.Launcher;
        if (pkg is null || !HashService.IsValidSha256Hex(pkg.Sha256))
        {
            return null;
        }

        var downloadUrl = _gitHubService.ResolveLauncherPackageUrl(manifest, release);
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            return null;
        }

        var currentExePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
        {
            return null;
        }

        // Si se ejecuta con "dotnet run" (dotnet.exe), no intentamos auto-reemplazar dotnet.exe.
        if (Path.GetFileName(currentExePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var currentVersion = GetCurrentVersion();
        var versionComparison = CompareVersions(pkg.Version, currentVersion);

        // No degradar si la versión local es estrictamente más nueva.
        if (versionComparison < 0)
        {
            return null;
        }

        // Si las versiones coinciden o el remoto es mayor, verificamos SHA-256 exacto del exe en disco.
        var localHash = await HashService.ComputeSha256Async(currentExePath, cancellationToken)
            .ConfigureAwait(false);
        if (HashService.AreHashesEqual(localHash, pkg.Sha256))
        {
            return null;
        }

        LauncherLogger.Info(
            $"Actualización del launcher detectada: local={currentVersion} -> remoto={pkg.Version} ({pkg.Size} bytes).");
        return new LauncherUpdateInfo(pkg, downloadUrl, currentVersion);
    }

    public async Task DownloadAndLaunchUpdaterAsync(
        LauncherUpdateInfo update,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var currentExePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("No se pudo determinar la ruta del ejecutable actual.");

        if (!File.Exists(currentExePath))
        {
            throw new FileNotFoundException("No se encontró el ejecutable actual del launcher.", currentExePath);
        }

        var stagingDir = Path.Combine(_config.ResolveStagingDirectory(_launcherBaseDir), "launcher_update");
        Directory.CreateDirectory(stagingDir);

        var tempExePath = Path.Combine(stagingDir, "PokemonTRILauncher.new.exe");
        var totalExpected = update.Package.Size;
        long bytesDownloaded = 0;
        var speedWatch = Stopwatch.StartNew();
        var speedTracker = new RollingSpeedTracker();
        long lastReportMs = 0;

        LauncherLogger.Info($"Descargando actualización del launcher desde {update.DownloadUrl}...");

        try
        {
            using var response = await _gitHubService.DownloadClient
                .GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new LauncherNetworkException(
                    $"No se pudo descargar el nuevo launcher (HTTP {(int)response.StatusCode}).",
                    "Inténtalo de nuevo más tarde.",
                    statusCode: response.StatusCode);
            }

            if (totalExpected <= 0 && response.Content.Headers.ContentLength.HasValue)
            {
                totalExpected = response.Content.Headers.ContentLength.Value;
            }

            await using var remoteStream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);

            await using (var localStream = new FileStream(
                tempExePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                StreamBufferSize,
                useAsync: true))
            {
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
                    bytesDownloaded += read;

                    var elapsedMs = speedWatch.ElapsedMilliseconds;
                    if (elapsedMs - lastReportMs >= 80)
                    {
                        lastReportMs = elapsedMs;
                        var speed = speedTracker.RecordAndCompute(elapsedMs, bytesDownloaded);
                        progress?.Report(new UpdateProgress(
                            UpdatePhase.Downloading,
                            $"Descargando launcher v{update.Package.Version}...",
                            CurrentFile: Path.GetFileName(currentExePath),
                            FilesCompleted: 0,
                            TotalFiles: 1,
                            BytesDownloaded: bytesDownloaded,
                            TotalBytes: Math.Max(totalExpected, bytesDownloaded),
                            SpeedBytesPerSecond: speed));
                    }
                }

                await localStream.FlushAsync(cancellationToken).ConfigureAwait(false);

                progress?.Report(new UpdateProgress(
                    UpdatePhase.Verifying,
                    "Verificando SHA-256 del nuevo launcher...",
                    CurrentFile: Path.GetFileName(currentExePath),
                    FilesCompleted: 0,
                    TotalFiles: 1,
                    BytesDownloaded: bytesDownloaded,
                    TotalBytes: Math.Max(totalExpected, bytesDownloaded)));

                var actualHash = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
                if (!HashService.AreHashesEqual(actualHash, update.Package.Sha256))
                {
                    throw new InvalidDataException(
                        $"El hash SHA-256 del nuevo launcher no coincide. Esperado: {update.Package.Sha256}, recibido: {actualHash}.");
                }

                if (update.Package.Size > 0 && bytesDownloaded != update.Package.Size)
                {
                    throw new InvalidDataException(
                        $"El tamaño del nuevo launcher no coincide. Esperado: {update.Package.Size}, recibido: {bytesDownloaded}.");
                }
            }

            var scriptPath = WriteUpdaterScript(stagingDir, currentExePath, tempExePath, Environment.ProcessId);
            LauncherLogger.Info("Iniciando reemplazo seguro del launcher y reinicio automático...");

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{scriptPath}\"\"",
                WorkingDirectory = Path.GetDirectoryName(currentExePath) ?? _launcherBaseDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            Process.Start(psi);
        }
        catch
        {
            TryDeleteFile(tempExePath);
            throw;
        }
    }

    private static string WriteUpdaterScript(
        string stagingDir,
        string targetExePath,
        string newExePath,
        int parentPid)
    {
        var scriptPath = Path.Combine(stagingDir, "apply_launcher_update.cmd");
        var backupExePath = targetExePath + ".bak";
        var targetDir = Path.GetDirectoryName(targetExePath) ?? string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal enabledelayedexpansion");
        sb.AppendLine($"set \"TARGET={targetExePath}\"");
        sb.AppendLine($"set \"NEWEXE={newExePath}\"");
        sb.AppendLine($"set \"BACKUP={backupExePath}\"");
        sb.AppendLine($"set \"STAGING={stagingDir}\"");
        sb.AppendLine($"set \"WORKDIR={targetDir}\"");
        sb.AppendLine();
        sb.AppendLine("rem Esperar a que el launcher actual cierre");
        sb.AppendLine("set /a WAITCOUNT=0");
        sb.AppendLine(":waitloop");
        sb.AppendLine($"tasklist /FI \"PID eq {parentPid}\" 2>NUL | find \"{parentPid}\" >NUL");
        sb.AppendLine("if %ERRORLEVEL%==0 (");
        sb.AppendLine("    set /a WAITCOUNT+=1");
        sb.AppendLine("    if !WAITCOUNT! GEQ 60 goto apply");
        sb.AppendLine("    timeout /t 1 /nobreak >NUL");
        sb.AppendLine("    goto waitloop");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine(":apply");
        sb.AppendLine("set /a RETRIES=0");
        sb.AppendLine("if exist \"%BACKUP%\" del /f /q \"%BACKUP%\" >NUL 2>&1");
        sb.AppendLine(":moveloop");
        sb.AppendLine("move /y \"%TARGET%\" \"%BACKUP%\" >NUL 2>&1");
        sb.AppendLine("if exist \"%TARGET%\" (");
        sb.AppendLine("    set /a RETRIES+=1");
        sb.AppendLine("    if !RETRIES! GEQ 15 goto fail");
        sb.AppendLine("    timeout /t 1 /nobreak >NUL");
        sb.AppendLine("    goto moveloop");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("move /y \"%NEWEXE%\" \"%TARGET%\" >NUL 2>&1");
        sb.AppendLine("if not exist \"%TARGET%\" (");
        sb.AppendLine("    if exist \"%BACKUP%\" move /y \"%BACKUP%\" \"%TARGET%\" >NUL 2>&1");
        sb.AppendLine("    goto fail");
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("if exist \"%BACKUP%\" del /f /q \"%BACKUP%\" >NUL 2>&1");
        sb.AppendLine("cd /d \"%WORKDIR%\"");
        sb.AppendLine("start \"\" \"%TARGET%\"");
        sb.AppendLine("rmdir /s /q \"%STAGING%\" >NUL 2>&1");
        sb.AppendLine("exit /b 0");
        sb.AppendLine();
        sb.AppendLine(":fail");
        sb.AppendLine("cd /d \"%WORKDIR%\"");
        sb.AppendLine("if exist \"%TARGET%\" start \"\" \"%TARGET%\"");
        sb.AppendLine("exit /b 1");

        // Escribir en ANSI/UTF-8 sin BOM para cmd.exe
        File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(false));
        return scriptPath;
    }

    private static int CompareVersions(string? remoteRaw, string? localRaw)
    {
        var remote = ParseVersionParts(remoteRaw);
        var local = ParseVersionParts(localRaw);
        var len = Math.Max(remote.Length, local.Length);

        for (var i = 0; i < len; i++)
        {
            var r = i < remote.Length ? remote[i] : 0;
            var l = i < local.Length ? local[i] : 0;
            if (r != l)
            {
                return r.CompareTo(l);
            }
        }

        return 0;
    }

    private static int[] ParseVersionParts(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [0];
        }

        var cleaned = raw.Trim().TrimStart('v', 'V');
        var dashIdx = cleaned.IndexOf('-');
        if (dashIdx >= 0)
        {
            cleaned = cleaned[..dashIdx];
        }

        var parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var numbers = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            numbers[i] = int.TryParse(parts[i], out var n) ? n : 0;
        }

        return numbers.Length == 0 ? [0] : numbers;
    }

    private static void TryDeleteFile(string path)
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
            // Ignorar.
        }
    }
}
