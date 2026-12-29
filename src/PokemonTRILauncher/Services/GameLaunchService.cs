using System.Diagnostics;
using System.IO;

namespace PokemonTRILauncher.Services;

public static class GameLaunchService
{
    public static bool IsGameRunning(string gameExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(gameExecutablePath))
        {
            return false;
        }

        var processName = Path.GetFileNameWithoutExtension(gameExecutablePath);
        var fullExePath = Path.GetFullPath(gameExecutablePath);

        foreach (var process in Process.GetProcessesByName(processName))
        {
            try
            {
                var modulePath = process.MainModule?.FileName;
                if (!string.IsNullOrEmpty(modulePath) &&
                    string.Equals(Path.GetFullPath(modulePath), fullExePath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // Algunos procesos protegidos no exponen MainModule; no asumimos que sean nuestro juego.
            }
            finally
            {
                process.Dispose();
            }
        }

        return false;
    }

    public static Process LaunchGame(string gameExecutablePath)
    {
        var fullExePath = Path.GetFullPath(gameExecutablePath);
        if (!File.Exists(fullExePath))
        {
            throw new FileNotFoundException(
                $"No se encontró el ejecutable del juego: '{fullExePath}'.",
                fullExePath);
        }

        var workingDirectory = Path.GetDirectoryName(fullExePath)
            ?? throw new InvalidOperationException("No se pudo determinar la carpeta del juego.");

        var startInfo = new ProcessStartInfo
        {
            FileName = fullExePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = true
        };

        return Process.Start(startInfo)
            ?? throw new InvalidOperationException($"No se pudo iniciar '{Path.GetFileName(fullExePath)}'.");
    }
}
