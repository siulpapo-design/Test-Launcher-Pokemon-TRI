namespace PokemonTRILauncher.Helpers;

public static class FormatHelper
{
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unitIndex = 0;

        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{value:0} {units[unitIndex]}"
            : $"{value:0.0} {units[unitIndex]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0 || double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond))
        {
            return "—";
        }

        var mbps = bytesPerSecond * 8.0 / 1_000_000.0;
        if (mbps >= 1.0)
        {
            return $"{FormatBytes((long)bytesPerSecond)}/s ({mbps:0.#} Mbps)";
        }

        return $"{FormatBytes((long)bytesPerSecond)}/s";
    }
}
