<#
.SYNOPSIS
    Prepara un Release completo (juego + launcher + manifest.json con auto-actualización) en un solo comando.

.DESCRIPTION
    Workflow estándar para cada actualización de Pokémon TRI (juego, launcher o ambos):
    1. Lee la carpeta original del juego en modo SOLO LECTURA (sin modificarla).
    2. Compila y publica PokemonTRILauncher.exe (con ICON.ico, single-file portable y auto-update).
    3. Sincroniza únicamente los archivos modificados hacia GameBuild/ (para parches incrementales).
    4. Genera dist/manifest.json con hashes SHA-256 tanto del juego ("files") como del launcher ("launcher").
    5. Copia dist/PokemonTRILauncher.exe (para auto-actualización directa) y genera
       dist/PokemonTRILauncher-win-x64.zip (para instalaciones nuevas).
    6. Opcionalmente genera dist/PokemonTRI-<Version>.zip (-CreatePackageZip) para instalaciones iniciales rápidas.

.EXAMPLE
    # Actualización normal (juego + launcher):
    powershell -ExecutionPolicy Bypass -File .\tools\prepare-release.ps1 `
        -Version "v1.1.0" `
        -Notes "Nuevo diseño Pokédex Táctica Oscura, ICON.ico y auto-actualización del launcher."

.EXAMPLE
    # Solo actualización de launcher (no re-sube archivos de GameBuild ni crea ZIP del juego):
    powershell -ExecutionPolicy Bypass -File .\tools\prepare-release.ps1 `
        -Version "v1.2.0" `
        -LauncherVersion "1.2.0" `
        -SkipGameSync `
        -Notes "Mejoras visuales del launcher."
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$GameDir = "C:\PokemonTRI\Essentials FRLG",

    [string]$GithubOwner = "siulpapo-design",

    [string]$GithubRepo = "Test-Launcher-Pokemon-TRI",

    [string]$LauncherVersion = "",

    [string]$Notes = "",

    [string]$LauncherNotes = "",

    [switch]$CreatePackageZip,

    [switch]$SkipLauncherBuild,

    [switch]$SkipGameSync
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$csprojPath = Join-Path $repoRoot "src\PokemonTRILauncher\PokemonTRILauncher.csproj"
$publishDir = Join-Path $repoRoot "publish\win-x64"
$distDir = Join-Path $repoRoot "dist"
$gameBuildDir = Join-Path $repoRoot "GameBuild"
$manifestScript = Join-Path $PSScriptRoot "generate-manifest.ps1"

New-Item -ItemType Directory -Path $distDir -Force | Out-Null

# Leer versión del .csproj si no se especificó
[xml]$csprojXml = Get-Content -LiteralPath $csprojPath -Raw -Encoding UTF8
$csprojVersionNode = $csprojXml.Project.PropertyGroup.Version | Select-Object -First 1
if ([string]::IsNullOrWhiteSpace($LauncherVersion)) {
    $LauncherVersion = if (-not [string]::IsNullOrWhiteSpace($csprojVersionNode)) {
        [string]$csprojVersionNode
    } else {
        $Version.Trim().TrimStart('v', 'V')
    }
}
$LauncherVersion = $LauncherVersion.Trim().TrimStart('v', 'V')

# 1. Compilar y publicar el launcher portable
$publishedExe = Join-Path $publishDir "PokemonTRILauncher.exe"
if (-not $SkipLauncherBuild) {
    Write-Host "`n[1/4] Compilando PokemonTRILauncher v$LauncherVersion..." -ForegroundColor Cyan
    $publishArgs = @(
        "publish", $csprojPath,
        "--source", "https://api.nuget.org/v3/index.json",
        "-c", "Release",
        "-r", "win-x64",
        "--self-contained", "true",
        "-p:PublishSingleFile=true",
        "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:EnableCompressionInSingleFile=true",
        "-p:DebugType=none",
        "-p:Version=$LauncherVersion",
        "-o", $publishDir
    )
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Falló dotnet publish (código $LASTEXITCODE)."
    }

    # Copiar/actualizar ServidorPokemonTRI.exe (solo lectura desde la carpeta del juego)
    $serverSrc = Join-Path $GameDir "Servidor\ServidorPokemonTRI.exe"
    $serverDstDir = Join-Path $publishDir "Servidor"
    $serverDst = Join-Path $serverDstDir "ServidorPokemonTRI.exe"
    if (Test-Path -LiteralPath $serverSrc -PathType Leaf) {
        New-Item -ItemType Directory -Path $serverDstDir -Force | Out-Null
        $needServerCopy = -not (Test-Path -LiteralPath $serverDst -PathType Leaf)
        if (-not $needServerCopy) {
            $srcHash = (Get-FileHash -LiteralPath $serverSrc -Algorithm SHA256).Hash
            $dstHash = (Get-FileHash -LiteralPath $serverDst -Algorithm SHA256).Hash
            $needServerCopy = ($srcHash -ne $dstHash)
        }
        if ($needServerCopy) {
            Copy-Item -LiteralPath $serverSrc -Destination $serverDst -Force
            Write-Host "  [OK] ServidorPokemonTRI.exe actualizado en publish/win-x64/Servidor/." -ForegroundColor Green
        }
    }
} else {
    Write-Host "`n[1/4] Omitiendo compilación del launcher (-SkipLauncherBuild)." -ForegroundColor Yellow
}

if (-not (Test-Path -LiteralPath $publishedExe -PathType Leaf)) {
    throw "No se encontró $publishedExe. Ejecuta sin -SkipLauncherBuild."
}

# 2. Copiar exe suelto y generar ZIP limpio para nuevos jugadores en dist/
Write-Host "`n[2/4] Preparando artefactos del launcher en dist/..." -ForegroundColor Cyan
$distExe = Join-Path $distDir "PokemonTRILauncher.exe"
Copy-Item -LiteralPath $publishedExe -Destination $distExe -Force

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$launcherZipPath = Join-Path $distDir "PokemonTRILauncher-win-x64.zip"
if (Test-Path -LiteralPath $launcherZipPath) {
    Remove-Item -LiteralPath $launcherZipPath -Force
}

$zipEntries = @(
    @{ Src = $publishedExe; Entry = "PokemonTRILauncher.exe" },
    @{ Src = (Join-Path $publishDir "launcher.config.json"); Entry = "launcher.config.json" }
)
$serverExeForZip = Join-Path $publishDir "Servidor\ServidorPokemonTRI.exe"
if (Test-Path -LiteralPath $serverExeForZip -PathType Leaf) {
    $zipEntries += @{ Src = $serverExeForZip; Entry = "Servidor/ServidorPokemonTRI.exe" }
}

$zipStream = [System.IO.File]::Open($launcherZipPath, [System.IO.FileMode]::Create)
try {
    $archive = [System.IO.Compression.ZipArchive]::new($zipStream, [System.IO.Compression.ZipArchiveMode]::Create, $false)
    try {
        foreach ($entry in $zipEntries) {
            if (-not (Test-Path -LiteralPath $entry.Src -PathType Leaf)) {
                throw "Falta archivo requerido para el ZIP del launcher: $($entry.Src)"
            }
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, $entry.Src, $entry.Entry, [System.IO.Compression.CompressionLevel]::Optimal)
        }
    } finally {
        $archive.Dispose()
    }
} finally {
    $zipStream.Dispose()
}

# 3. Generar manifest.json (juego + launcher + opcional ZIP completo del juego)
Write-Host "`n[3/4] Generando dist/manifest.json (SHA-256 juego + launcher)..." -ForegroundColor Cyan
$baseUrl = "https://raw.githubusercontent.com/$GithubOwner/$GithubRepo/main/GameBuild/"
$releasePrefix = "https://github.com/$GithubOwner/$GithubRepo/releases/download/$Version/"

$excludedPaths = @(
    "Saves/", "Save/", "Backups/", "Screenshots/",
    "PBS/", "Plugins/", "OPTIONAL/", "Referencias/", "Servidor/", "_backup_pre_frlg_restore/",
    "Parche_PokemonTRI/", "Release_GitHub/",
    "Parche_PokemonTRI.zip", "crear_parche.bat", "generar_manifest_parche.ps1",
    "ICON.ico", "ICON.png",
    "launcher.config.json", "launcher_state.json", "launcher.log",
    "local_config.json", "user_config.json", "local.cfg", "settings.ini", "mkxp.json",
    "Game.rxproj", "animmaker.exe", "animmaker.txt", "extendtext.exe", "extendtext.txt",
    "errorlog.txt", "townmapgen.html", "knownpoint.bmp", "selpoint.bmp"
)
$excludedExts = @(".sav", ".save", ".bak", ".tmp", ".log", ".pdf", ".url", ".rxproj")

$genParams = @{
    GameDir            = $GameDir
    Version            = $Version
    OutputPath         = (Join-Path $distDir "manifest.json")
    BaseUrl            = $baseUrl
    LauncherExePath    = $distExe
    LauncherVersion    = $LauncherVersion
    LauncherUrlPrefix  = $releasePrefix
    LauncherNotes      = $LauncherNotes
    ExcludedPaths      = $excludedPaths
    ExcludedExtensions = $excludedExts
    Notes              = $Notes
}

if (-not $SkipGameSync) {
    $genParams["SyncGameBuildDir"] = $gameBuildDir
}
if ($CreatePackageZip) {
    $genParams["CreatePackageZip"] = $true
    $genParams["PackageUrlPrefix"] = $releasePrefix
}

& $manifestScript @genParams

# 4. Resumen de pasos para subir a GitHub
Write-Host "`n[4/4] ¡Listo! Artefactos generados en: $distDir" -ForegroundColor Green
Get-ChildItem -LiteralPath $distDir -File | Select-Object Name, @{N='SizeMB';E={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize

Write-Host "Pasos para publicar en GitHub ($GithubOwner/$GithubRepo · $Version):" -ForegroundColor Cyan
if (-not $SkipGameSync) {
    Write-Host "  1. En GitHub Desktop: Commit & Push de GameBuild/ y cambios de código en 'main'."
} else {
    Write-Host "  1. En GitHub Desktop: Commit & Push de cambios de código en 'main'."
}
Write-Host "  2. En GitHub -> Releases -> '$Version' (Edit o New Release con tag $Version):"
Write-Host "     - Sube dist/manifest.json (reemplazando el anterior si editas)"
Write-Host "     - Sube dist/PokemonTRILauncher.exe (para auto-actualización de jugadores actuales)"
Write-Host "     - Sube dist/PokemonTRILauncher-win-x64.zip (para nuevos jugadores)"
if ($CreatePackageZip) {
    $safeVer = ($Version -replace '[^A-Za-z0-9._-]', '_')
    Write-Host "     - Sube dist/PokemonTRI-$safeVer.zip (paquete rápido de instalación inicial)"
}
