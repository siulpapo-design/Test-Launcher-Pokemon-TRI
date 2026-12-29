<#
.SYNOPSIS
    Genera manifest.json con hashes SHA-256 y tamaños para el juego compilado de RPG Maker XP.

.DESCRIPTION
    Escanea la carpeta del juego compilado (separada del proyecto del launcher),
    excluye partidas guardadas y configuraciones locales, calcula SHA-256 y tamaño
    en bytes de cada archivo y produce manifest.json compatible con PokemonTRILauncher.

    Funciona en Windows PowerShell 5.1 y PowerShell 7+ (Windows/Linux/macOS) sin requerir Python.

.EXAMPLE
    .\tools\generate-manifest.ps1 -GameDir "C:\Builds\PokemonTRI" -Version "v1.0.0" -BaseUrl "https://cdn.ejemplo.com/pokemontri/v1.0.0/"

.EXAMPLE
    .\tools\generate-manifest.ps1 -GameDir "C:\Builds\PokemonTRI" -Version "v1.0.1" -AssetNameMode FlattenDoubleUnderscore -StageAssetsDir ".\dist\assets"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$GameDir,

    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$OutputPath = ".\dist\manifest.json",

    [string]$GameName = "Pokémon TRI",

    [string]$Executable = "Game.exe",

    [string]$Notes = "",

    [string]$NotesFile = "",

    [string]$BaseUrl = "",

    [ValidateSet("None", "FlattenDoubleUnderscore", "Sha256Prefix")]
    [string]$AssetNameMode = "None",

    [string]$StageAssetsDir = "",

    [switch]$ExcludeAllRxdata,

    [bool]$ExcludeRootRxdata = $true,

    [string[]]$ExcludedExtensions = @(".sav", ".save", ".bak", ".tmp", ".log"),

    [string[]]$ExcludedPaths = @(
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
    ),

    [string[]]$ExcludedPatterns = @(
        "Save*.rxdata",
        "Game.rxdata",
        "*save*.rxdata",
        "options.rxdata",
        "*.rxdata.bak"
    )
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$resolvedGameDir = (Resolve-Path -LiteralPath $GameDir).Path
if (-not (Test-Path -LiteralPath $resolvedGameDir -PathType Container)) {
    throw "La carpeta del juego no existe o no es un directorio: $GameDir"
}

if (-not [string]::IsNullOrWhiteSpace($NotesFile)) {
    if (-not (Test-Path -LiteralPath $NotesFile -PathType Leaf)) {
        throw "No se encontró el archivo de notas: $NotesFile"
    }
    $Notes = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $NotesFile).Path, [System.Text.Encoding]::UTF8)
}

function Convert-GlobToRegex {
    param([string]$Pattern)
    $normalized = ($Pattern -replace '\\', '/').Trim().TrimStart('.', '/')
    $escaped = [regex]::Escape($normalized)
    $escaped = $escaped -replace '\\\*\\\*', '.*'
    $escaped = $escaped -replace '\\\*', '[^/]*'
    $escaped = $escaped -replace '\\\?', '[^/]'
    return [regex]::new("^$escaped$", [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
}

$patternRegexes = @($ExcludedPatterns | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { Convert-GlobToRegex $_ })
$extSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($ext in $ExcludedExtensions) {
    if ([string]::IsNullOrWhiteSpace($ext)) { continue }
    $t = $ext.Trim()
    if (-not $t.StartsWith(".")) { $t = ".$t" }
    [void]$extSet.Add($t)
}

$prefixList = [System.Collections.Generic.List[string]]::new()
$exactSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($p in $ExcludedPaths) {
    if ([string]::IsNullOrWhiteSpace($p)) { continue }
    $raw = $p.Trim()
    $norm = ($raw -replace '\\', '/').TrimStart('.', '/')
    if ($raw.EndsWith('/') -or $raw.EndsWith('\')) {
        $prefixList.Add($norm.TrimEnd('/') + '/')
    } else {
        [void]$exactSet.Add($norm)
        $prefixList.Add($norm + '/')
    }
}

function Test-IsExcluded {
    param([string]$RelativePath)
    $norm = ($RelativePath -replace '\\', '/').TrimStart('.', '/')
    $fileName = [System.IO.Path]::GetFileName($norm)
    $ext = [System.IO.Path]::GetExtension($fileName)
    $isRootFile = -not $norm.Contains('/')

    if ($ExcludeAllRxdata -and $ext.Equals(".rxdata", [System.StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    if ($ExcludeRootRxdata -and $isRootFile -and $ext.Equals(".rxdata", [System.StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    if (-not [string]::IsNullOrEmpty($ext) -and $extSet.Contains($ext)) {
        return $true
    }
    if ($exactSet.Contains($norm)) {
        return $true
    }
    foreach ($prefix in $prefixList) {
        if ($norm.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }
    foreach ($rx in $patternRegexes) {
        if ($rx.IsMatch($norm) -or $rx.IsMatch($fileName)) {
            return $true
        }
    }
    return $false
}

function Get-FileSha256Hex {
    param([string]$FilePath)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::OpenRead($FilePath)
        try {
            $hashBytes = $sha.ComputeHash($stream)
            return ([System.BitConverter]::ToString($hashBytes) -replace '-', '').ToLowerInvariant()
        } finally {
            $stream.Dispose()
        }
    } finally {
        $sha.Dispose()
    }
}

$shouldStageAssets = ($AssetNameMode -ne "None") -and (-not [string]::IsNullOrWhiteSpace($StageAssetsDir))
if ($shouldStageAssets) {
    if (Test-Path -LiteralPath $StageAssetsDir) {
        Remove-Item -LiteralPath $StageAssetsDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $StageAssetsDir -Force | Out-Null
}

$rootNormalized = $resolvedGameDir.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
$allFiles = Get-ChildItem -LiteralPath $resolvedGameDir -Recurse -File | Sort-Object FullName

$entries = [System.Collections.Generic.List[object]]::new()
$excludedCount = 0
[long]$totalBytes = 0

foreach ($file in $allFiles) {
    $relative = $file.FullName.Substring($rootNormalized.Length) -replace '\\', '/'
    if (Test-IsExcluded -RelativePath $relative) {
        $excludedCount++
        continue
    }

    $sha256 = Get-FileSha256Hex -FilePath $file.FullName
    $size = [long]$file.Length
    $totalBytes += $size

    $entry = [ordered]@{
        path   = $relative
        sha256 = $sha256
        size   = $size
    }

    if ($AssetNameMode -eq "FlattenDoubleUnderscore") {
        $assetName = ($relative -replace '/', '__') -replace '[^A-Za-z0-9._-]', '_'
        $entry["assetName"] = $assetName
        if ($shouldStageAssets) {
            Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $StageAssetsDir $assetName) -Force
        }
    } elseif ($AssetNameMode -eq "Sha256Prefix") {
        $ext = [System.IO.Path]::GetExtension($file.Name)
        $assetName = "{0}_{1}{2}" -f $sha256.Substring(0, 12), ([System.IO.Path]::GetFileNameWithoutExtension($file.Name) -replace '[^A-Za-z0-9._-]', '_'), $ext
        $entry["assetName"] = $assetName
        if ($shouldStageAssets) {
            Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $StageAssetsDir $assetName) -Force
        }
    }

    $entries.Add($entry)
}

# Ordenar de forma determinista por ruta
$sortedEntries = @($entries | Sort-Object { $_.path })

$manifest = [ordered]@{
    schemaVersion    = 1
    game             = $GameName
    version          = $Version
    releaseDate      = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    executable       = $Executable
    notes            = $Notes
    excludedPatterns = $ExcludedPatterns
    files            = $sortedEntries
}

if (-not [string]::IsNullOrWhiteSpace($BaseUrl)) {
    $manifest["baseUrl"] = $BaseUrl.Trim()
}

$outputFullPath = [System.IO.Path]::GetFullPath($OutputPath)
$outputParent = [System.IO.Path]::GetDirectoryName($outputFullPath)
if (-not [string]::IsNullOrEmpty($outputParent) -and -not (Test-Path -LiteralPath $outputParent)) {
    New-Item -ItemType Directory -Path $outputParent -Force | Out-Null
}

$json = $manifest | ConvertTo-Json -Depth 10
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[System.IO.File]::WriteAllText($outputFullPath, $json, $utf8NoBom)

$totalMb = [math]::Round($totalBytes / 1MB, 2)
Write-Host "Manifiesto generado: $outputFullPath" -ForegroundColor Green
Write-Host "  Versión:           $Version"
Write-Host "  Archivos incluidos:$($sortedEntries.Count) ($totalMb MB)"
Write-Host "  Archivos excluidos:$excludedCount"
if ($shouldStageAssets) {
    Write-Host "  Assets preparados: $StageAssetsDir"
}

if ($sortedEntries.Count -gt 999) {
    Write-Warning "El manifiesto contiene $($sortedEntries.Count) archivos. GitHub Releases permite máximo 1,000 assets por release. Usa -BaseUrl (GitHub Pages, Cloudflare R2, S3 o raw.githubusercontent.com) para servir archivos individuales."
}
