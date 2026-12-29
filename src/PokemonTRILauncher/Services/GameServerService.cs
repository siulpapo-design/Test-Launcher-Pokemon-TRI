using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PokemonTRILauncher.Services;

public sealed record ServerStatus(bool IsRunning, int? ProcessId, int Port, bool ExecutableExists, string ExecutablePath);

public sealed record LocalIpEntry(string InterfaceName, string Address);

public sealed class GameServerService
{
    private readonly string _executablePath;
    private readonly int _port;
    private readonly bool _showConsole;

    public GameServerService(string executablePath, int port, bool showConsole)
    {
        _executablePath = Path.GetFullPath(executablePath);
        _port = port;
        _showConsole = showConsole;
    }

    public string ServerDirectory => Path.GetDirectoryName(_executablePath) ?? string.Empty;
    public int Port => _port;

    public ServerStatus GetStatus()
    {
        var exists = File.Exists(_executablePath);
        var processes = FindServerProcesses();
        var pid = processes.FirstOrDefault()?.Id;
        var running = pid.HasValue || IsPortListening(_port);

        foreach (var proc in processes)
        {
            proc.Dispose();
        }

        return new ServerStatus(running, pid, _port, exists, _executablePath);
    }

    public async Task<ServerStatus> StartAsync(CancellationToken cancellationToken = default)
    {
        var status = GetStatus();
        if (status.IsRunning)
        {
            return status;
        }

        if (!File.Exists(_executablePath))
        {
            throw new FileNotFoundException(
                $"No se encontró el ejecutable del servidor: '{_executablePath}'.",
                _executablePath);
        }

        var workingDir = ServerDirectory;
        var startInfo = new ProcessStartInfo
        {
            FileName = _executablePath,
            Arguments = _port.ToString(),
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = !_showConsole
        };

        LauncherLogger.Info($"Iniciando servidor cooperativo: {_executablePath} {_port}");
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("No se pudo iniciar el proceso del servidor.");

        // Esperar brevemente a que el puerto TCP abra.
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 4000)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"El servidor se cerró inesperadamente (código {process.ExitCode}).");
            }

            if (IsPortListening(_port))
            {
                LauncherLogger.Info($"Servidor activo en el puerto {_port} (PID {process.Id}).");
                return new ServerStatus(true, process.Id, _port, true, _executablePath);
            }

            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }

        return GetStatus();
    }

    public async Task<ServerStatus> StopAsync(CancellationToken cancellationToken = default)
    {
        var processes = FindServerProcesses();
        if (processes.Count == 0 && !IsPortListening(_port))
        {
            return GetStatus();
        }

        LauncherLogger.Info($"Deteniendo servidor cooperativo ({processes.Count} proceso(s))...");

        foreach (var process in processes)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.CloseMainWindow();
                }
            }
            catch
            {
                // Ignorar y continuar con Wait/Kill.
            }
        }

        var waitSw = Stopwatch.StartNew();
        while (waitSw.ElapsedMilliseconds < 2000)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (processes.All(p => SafeHasExited(p)))
            {
                break;
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        foreach (var process in processes)
        {
            try
            {
                if (!SafeHasExited(process))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(2000);
                }
            }
            catch
            {
                // Mejor esfuerzo.
            }
            finally
            {
                process.Dispose();
            }
        }

        // Esperar brevemente a que el SO libere el puerto TCP.
        var portSw = Stopwatch.StartNew();
        while (portSw.ElapsedMilliseconds < 2000 && IsPortListening(_port))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        return GetStatus();
    }

    public async Task<ServerStatus> RestartAsync(CancellationToken cancellationToken = default)
    {
        LauncherLogger.Info("Reiniciando servidor cooperativo...");
        await StopAsync(cancellationToken).ConfigureAwait(false);
        await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        return await StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public static List<LocalIpEntry> GetLocalIpv4Addresses()
    {
        var results = new List<LocalIpEntry>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                var props = ni.GetIPProperties();
                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    var ip = addr.Address.ToString();
                    if (ip.StartsWith("127.", StringComparison.Ordinal) ||
                        ip.StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    results.Add(new LocalIpEntry(ni.Name, ip));
                }
            }
        }
        catch
        {
            // Ignorar errores de consulta de red.
        }

        // Priorizar Radmin VPN / ZeroTier / Wi-Fi / Ethernet.
        return results
            .OrderByDescending(e =>
                e.InterfaceName.Contains("Radmin", StringComparison.OrdinalIgnoreCase) ||
                e.InterfaceName.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(e =>
                e.InterfaceName.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase) ||
                e.InterfaceName.Contains("Ethernet", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private List<Process> FindServerProcesses()
    {
        var matched = new List<Process>();
        var processName = Path.GetFileNameWithoutExtension(_executablePath);

        foreach (var proc in Process.GetProcessesByName(processName))
        {
            try
            {
                var modulePath = proc.MainModule?.FileName;
                if (!string.IsNullOrEmpty(modulePath) &&
                    string.Equals(Path.GetFullPath(modulePath), _executablePath, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(proc);
                    continue;
                }
            }
            catch
            {
                // Si el proceso no expone MainModule (p. ej. elevado), verificamos por nombre si coincide exactamente.
                if (string.Equals(proc.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(proc);
                    continue;
                }
            }

            proc.Dispose();
        }

        return matched;
    }

    private static bool SafeHasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsPortListening(int port)
    {
        try
        {
            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            return listeners.Any(ep => ep.Port == port);
        }
        catch
        {
            return false;
        }
    }
}
