using System.IO;
using System.Text.RegularExpressions;
using PokemonTRILauncher.Models;

namespace PokemonTRILauncher.Services;

public sealed class ExclusionRules
{
    private readonly bool _excludeAllRxdata;
    private readonly bool _excludeRootRxdata;
    private readonly HashSet<string> _excludedExtensions;
    private readonly List<string> _excludedPrefixes;
    private readonly List<string> _excludedExactPaths;
    private readonly List<Regex> _excludedPatternRegexes;

    public ExclusionRules(LauncherConfig config, IEnumerable<string>? additionalPatterns = null)
    {
        _excludeAllRxdata = config.ExcludeAllRxdata;
        _excludeRootRxdata = config.ExcludeRootRxdata;

        _excludedExtensions = new HashSet<string>(
            config.ExcludedExtensions
                .Where(ext => !string.IsNullOrWhiteSpace(ext))
                .Select(ext =>
                {
                    var trimmed = ext.Trim();
                    return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
                }),
            StringComparer.OrdinalIgnoreCase);

        _excludedPrefixes = [];
        _excludedExactPaths = [];
        _excludedPatternRegexes = [];

        foreach (var rawPath in config.ExcludedPaths)
        {
            var normalized = NormalizeRulePath(rawPath);
            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            if (rawPath.TrimEnd().EndsWith('/') || rawPath.TrimEnd().EndsWith('\\'))
            {
                _excludedPrefixes.Add(normalized.TrimEnd('/') + "/");
            }
            else
            {
                _excludedExactPaths.Add(normalized);
                _excludedPrefixes.Add(normalized + "/");
            }
        }

        // Siempre proteger archivos internos del launcher incluso si alguien los borra del config.
        AddExactIfMissing(LauncherConfig.DefaultFileName);
        AddExactIfMissing(config.StateFileName);

        var allPatterns = config.ExcludedPatterns.AsEnumerable();
        if (additionalPatterns is not null)
        {
            allPatterns = allPatterns.Concat(additionalPatterns);
        }

        foreach (var pattern in allPatterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            var normalizedPattern = NormalizeRulePath(pattern);
            _excludedPatternRegexes.Add(GlobToRegex(normalizedPattern));
        }
    }

    private void AddExactIfMissing(string fileName)
    {
        var normalized = NormalizeRulePath(fileName);
        if (!string.IsNullOrEmpty(normalized) &&
            !_excludedExactPaths.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            _excludedExactPaths.Add(normalized);
        }
    }

    public static string NormalizeRelativePath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        normalized = normalized.TrimStart('/');
        return normalized;
    }

    /// <summary>
    /// Valida que la ruta relativa no salga de la carpeta del juego ni use rutas absolutas.
    /// </summary>
    public static bool IsSafeRelativePath(string relativePath, string gameDirectory, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        if (Path.IsPathRooted(relativePath) || relativePath.Contains('\0'))
        {
            return false;
        }

        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);

        if (normalized.Contains(":"))
        {
            return false;
        }

        var baseFull = Path.GetFullPath(gameDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(baseFull, normalized));

        if (!candidate.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        fullPath = candidate;
        return true;
    }

    public bool IsExcluded(string relativePath)
    {
        var normalized = NormalizeRelativePath(relativePath);
        if (string.IsNullOrEmpty(normalized))
        {
            return true;
        }

        var fileName = Path.GetFileName(normalized);
        var extension = Path.GetExtension(fileName);
        var isRootFile = !normalized.Contains('/');

        if (_excludeAllRxdata && extension.Equals(".rxdata", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_excludeRootRxdata && isRootFile && extension.Equals(".rxdata", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(extension) && _excludedExtensions.Contains(extension))
        {
            return true;
        }

        if (_excludedExactPaths.Any(p => normalized.Equals(p, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (_excludedPrefixes.Any(prefix => normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        foreach (var regex in _excludedPatternRegexes)
        {
            // Comprobamos tanto la ruta completa como el nombre de archivo para patrones tipo "Save*.rxdata".
            if (regex.IsMatch(normalized) || regex.IsMatch(fileName))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeRulePath(string path) =>
        path.Replace('\\', '/').Trim().TrimStart('.', '/');

    private static Regex GlobToRegex(string pattern)
    {
        var escaped = Regex.Escape(pattern)
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]");

        return new Regex($"^{escaped}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }
}
