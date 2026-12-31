<#
.SYNOPSIS
    Genera manifest.json (SHA-256 + tamaños) y opcionalmente el paquete ZIP completo para descargas rápidas.

.DESCRIPTION
    Lee la carpeta original del juego en modo SOLO LECTURA (sin modificarla),
    excluye partidas guardadas y configuraciones locales, calcula SHA-256 y tamaño
    en bytes de cada archivo, y produce manifest.json compatible con PokemonTRILauncher.

    Opciones adicionales:
    - -CreatePackageZip: crea dist/PokemonTRI-<Version>.zip con los archivos exactos del
      manifiesto y agrega el bloque "fullPackage" (assetName, url, sha256, size) para que
      el launcher descargue instalaciones iniciales o actualizaciones grandes a máxima velocidad
      (600+ Mbps) en lugar de hacer miles de peticiones HTTP.
    - -SyncGameBuildDir: sincroniza (copia) los archivos incluidos hacia una carpeta GameBuild/
      separada para mantener actualizadas las descargas incrementales por archivo.

.EXAMPLE
    .\tools\generate-manifest.ps1 `
        -GameDir "C:\PokemonTRI\Essentials FRLG" `
        -Version "v1.0.0" `
        -BaseUrl "https://raw.githubusercontent.com/siulpapo-design/Test-Launcher-Pokemon-TRI/main/GameBuild/" `
        -CreatePackageZip `
        -PackageUrlPrefix "https://github.com/siulpapo-design/Test-Launcher-Pokemon-TRI/releases/download/v1.0.0/"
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

    [switch]$CreatePackageZip,

    [string]$PackageOutputPath = "",

    [string]$PackageUrlPrefix = "",

    [string]$LauncherExePath = "",

    [string]$LauncherVersion = "",

    [string]$LauncherUrlPrefix = "",

    [string]$LauncherNotes = "",

    [string]$SyncGameBuildDir = "",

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
        "Servidor/party_save.json",
        "Servidor/party_save.bak.json",
        "launcher.config.json",
        "launcher_state.json",
        "launcher.log",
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
        "party_save*.json",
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
$includedFiles = [System.Collections.Generic.List[object]]::new()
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
    $includedFiles.Add([pscustomobject]@{
        Relative = $relative
        FullName = $file.FullName
        Size     = $size
        Sha256   = $sha256
    })
}

# Ordenar de forma determinista por ruta
$sortedEntries = @($entries | Sort-Object { $_.path })
$sortedIncluded = @($includedFiles | Sort-Object Relative)

# Sincronización opcional de carpeta GameBuild/ (copia incremental sin tocar la carpeta original)
if (-not [string]::IsNullOrWhiteSpace($SyncGameBuildDir)) {
    $syncFull = [System.IO.Path]::GetFullPath($SyncGameBuildDir)
    New-Item -ItemType Directory -Path $syncFull -Force | Out-Null
    $createdDirs = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $validRelSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $copied = 0
    $skippedSame = 0

    foreach ($item in $sortedIncluded) {
        [void]$validRelSet.Add($item.Relative)
        $dstPath = Join-Path $syncFull ($item.Relative -replace '/', '\')
        $dstDir = [System.IO.Path]::GetDirectoryName($dstPath)
        if ($createdDirs.Add($dstDir) -and -not [System.IO.Directory]::Exists($dstDir)) {
            [void][System.IO.Directory]::CreateDirectory($dstDir)
        }

        if (Test-Path -LiteralPath $dstPath -PathType Leaf) {
            $dstLen = (Get-Item -LiteralPath $dstPath).Length
            if ($dstLen -eq $item.Size) {
                $dstHash = Get-FileSha256Hex -FilePath $dstPath
                if ($dstHash -eq $item.Sha256) {
                    $skippedSame++
                    continue
                }
            }
        }

        [System.IO.File]::Copy($item.FullName, $dstPath, $true)
        $copied++
    }

    Write-Host "GameBuild sincronizado en: $syncFull (copiados=$copied, sin cambios=$skippedSame)" -ForegroundColor Cyan
}

$outputFullPath = [System.IO.Path]::GetFullPath($OutputPath)
$outputParent = [System.IO.Path]::GetDirectoryName($outputFullPath)
if (-not [string]::IsNullOrEmpty($outputParent) -and -not (Test-Path -LiteralPath $outputParent)) {
    New-Item -ItemType Directory -Path $outputParent -Force | Out-Null
}

# Creación opcional del paquete ZIP completo para descargas rápidas
$fullPackageObj = $null
if ($CreatePackageZip) {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $safeVersion = ($Version -replace '[^A-Za-z0-9._-]', '_')
    if ([string]::IsNullOrWhiteSpace($PackageOutputPath)) {
        $PackageOutputPath = Join-Path $outputParent "PokemonTRI-$safeVersion.zip"
    }
    $pkgFullPath = [System.IO.Path]::GetFullPath($PackageOutputPath)
    $pkgParent = [System.IO.Path]::GetDirectoryName($pkgFullPath)
    if (-not [string]::IsNullOrEmpty($pkgParent) -and -not (Test-Path -LiteralPath $pkgParent)) {
        New-Item -ItemType Directory -Path $pkgParent -Force | Out-Null
    }
    if (Test-Path -LiteralPath $pkgFullPath) {
        Remove-Item -LiteralPath $pkgFullPath -Force
    }

    Write-Host "Creando paquete ZIP rápido: $pkgFullPath ..." -ForegroundColor Cyan
    $zipStream = [System.IO.File]::Open($pkgFullPath, [System.IO.FileMode]::Create)
    try {
        $archive = [System.IO.Compression.ZipArchive]::new($zipStream, [System.IO.Compression.ZipArchiveMode]::Create, $false)
        try {
            foreach ($item in $sortedIncluded) {
                $ext = [System.IO.Path]::GetExtension($item.Relative).ToLowerInvariant()
                # Archivos ya comprimidos (.ogg, .png, .mp3) se empaquetan rápido con NoCompression/Fastest.
                $level = if ($ext -in @(".ogg", ".mp3", ".png", ".jpg", ".jpeg", ".gif", ".zip", ".rar")) {
                    [System.IO.Compression.CompressionLevel]::NoCompression
                } else {
                    [System.IO.Compression.CompressionLevel]::Optimal
                }
                [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $item.FullName, $item.Relative, $level)
            }
        } finally {
            $archive.Dispose()
        }
    } finally {
        $zipStream.Dispose()
    }

    $pkgFileInfo = Get-Item -LiteralPath $pkgFullPath
    $pkgSha256 = Get-FileSha256Hex -FilePath $pkgFullPath
    $pkgAssetName = $pkgFileInfo.Name
    $pkgUrl = ""
    if (-not [string]::IsNullOrWhiteSpace($PackageUrlPrefix)) {
        $pkgUrl = $PackageUrlPrefix.Trim().TrimEnd('/') + "/" + $pkgAssetName
    }

    $fullPackageObj = [ordered]@{
        assetName = $pkgAssetName
        sha256    = $pkgSha256
        size      = [long]$pkgFileInfo.Length
    }
    if (-not [string]::IsNullOrWhiteSpace($pkgUrl)) {
        $fullPackageObj["url"] = $pkgUrl
    }

    $pkgMb = [math]::Round($pkgFileInfo.Length / 1MB, 2)
    Write-Host "  Paquete ZIP creado: $pkgAssetName ($pkgMb MB, SHA-256=$pkgSha256)" -ForegroundColor Green
}

# Metadatos opcionales del launcher para auto-actualización sin reinstalar el juego
$launcherObj = $null
if (-not [string]::IsNullOrWhiteSpace($LauncherExePath)) {
    if (-not (Test-Path -LiteralPath $LauncherExePath -PathType Leaf)) {
        throw "No se encontró el ejecutable del launcher en: $LauncherExePath"
    }
    $launcherInfo = Get-Item -LiteralPath (Resolve-Path -LiteralPath $LauncherExePath).Path
    $launcherSha = Get-FileSha256Hex -FilePath $launcherInfo.FullName
    $resolvedLauncherVer = if ([string]::IsNullOrWhiteSpace($LauncherVersion)) { $Version.TrimStart('v', 'V') } else { $LauncherVersion.Trim().TrimStart('v', 'V') }
    $launcherAssetName = $launcherInfo.Name

    $launcherObj = [ordered]@{
        version   = $resolvedLauncherVer
        assetName = $launcherAssetName
        sha256    = $launcherSha
        size      = [long]$launcherInfo.Length
    }
    if (-not [string]::IsNullOrWhiteSpace($LauncherUrlPrefix)) {
        $launcherObj["url"] = $LauncherUrlPrefix.Trim().TrimEnd('/') + "/" + $launcherAssetName
    } elseif (-not [string]::IsNullOrWhiteSpace($PackageUrlPrefix)) {
        $launcherObj["url"] = $PackageUrlPrefix.Trim().TrimEnd('/') + "/" + $launcherAssetName
    }
    if (-not [string]::IsNullOrWhiteSpace($LauncherNotes)) {
        $launcherObj["notes"] = $LauncherNotes
    }

    $launcherMb = [math]::Round($launcherInfo.Length / 1MB, 2)
    Write-Host "  Launcher incluido: $launcherAssetName v$resolvedLauncherVer ($launcherMb MB, SHA-256=$launcherSha)" -ForegroundColor Cyan
}

$manifest = [ordered]@{
    schemaVersion    = 1
    game             = $GameName
    version          = $Version
    releaseDate      = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    executable       = $Executable
    notes            = $Notes
    excludedPatterns = $ExcludedPatterns
}

if (-not [string]::IsNullOrWhiteSpace($BaseUrl)) {
    $manifest["baseUrl"] = $BaseUrl.Trim()
}
if ($null -ne $fullPackageObj) {
    $manifest["fullPackage"] = $fullPackageObj
}
if ($null -ne $launcherObj) {
    $manifest["launcher"] = $launcherObj
}
$manifest["files"] = $sortedEntries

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

if ($sortedEntries.Count -gt 999 -and [string]::IsNullOrWhiteSpace($BaseUrl) -and $null -eq $fullPackageObj) {
    Write-Warning "El manifiesto contiene $($sortedEntries.Count) archivos. GitHub Releases permite máximo 1,000 assets por release. Usa -BaseUrl o -CreatePackageZip."
}
