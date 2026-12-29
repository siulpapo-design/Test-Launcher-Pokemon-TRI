# Pokémon TRI Launcher (Windows · C# / .NET 8 WPF)

Launcher independiente para Windows diseñado para juegos hechos en **RPG Maker XP**, conectado a **GitHub Releases** para realizar actualizaciones incrementales verificadas por **SHA-256**.

No modifica ni depende de la estructura interna del proyecto de RPG Maker XP, y el jugador final **no necesita Python** ni instalar `.NET` (compilando en modo *self-contained*).

---

## 1. Estructura del proyecto

```text
Launcher PokemonTRI/
├── src/
│   └── PokemonTRILauncher/
│       ├── PokemonTRILauncher.csproj
│       ├── app.manifest
│       ├── launcher.config.json
│       ├── App.xaml / App.xaml.cs
│       ├── MainWindow.xaml / MainWindow.xaml.cs
│       ├── Helpers/
│       │   └── FormatHelper.cs
│       ├── Models/
│       │   ├── LauncherConfig.cs
│       │   ├── LocalState.cs
│       │   └── ManifestModels.cs
│       └── Services/
│           ├── ExclusionRules.cs
│           ├── GameLaunchService.cs
│           ├── GitHubReleaseService.cs
│           └── UpdateService.cs
├── tools/
│   └── generate-manifest.ps1          # Generador de manifest.json (sin Python)
├── .github/
│   └── workflows/
│       ├── release-manifest.yml       # Workflow para generar y subir manifest.json
│       └── build-launcher.yml         # Workflow para compilar el .exe portable
└── README.md
```

### Separación en la PC del jugador

El launcher y el juego viven en carpetas separadas:

```text
CarpetaDistribucion/
├── PokemonTRILauncher.exe
├── launcher.config.json
├── launcher_state.json       (se crea automáticamente)
└── Game/                     (carpeta configurable en launcher.config.json)
    ├── Game.exe
    ├── Data/
    ├── Graphics/
    ├── Audio/
    └── Saves/                (intacto durante actualizaciones)
```

---

## 2. Configuración (`launcher.config.json`)

Edita `src/PokemonTRILauncher/launcher.config.json` (o el archivo que queda junto al `.exe` compilado):

```json
{
  "gameName": "Pokémon TRI",
  "githubOwner": "TU_USUARIO",
  "githubRepo": "TU_REPOSITORIO",
  "manifestAssetName": "manifest.json",
  "gameDirectory": "Game",
  "gameExecutable": "Game.exe",
  "stagingDirectory": "_staging",
  "stateFileName": "launcher_state.json",
  "autoCheckOnStartup": true,
  "allowOfflinePlay": true,
  "minimizeOnGameLaunch": false,
  "excludeAllRxdata": false,
  "excludeRootRxdata": true
}
```

### Nota importante sobre archivos `.rxdata` en RPG Maker XP

En RPG Maker XP, la extensión `.rxdata` se usa para **dos cosas distintas**:
- **Partidas guardadas / opciones del jugador**: `Save1.rxdata`, `Save2.rxdata`, `Game.rxdata`, `options.rxdata` o archivos dentro de `Saves/` / `Save/`.
- **Datos compilados del juego**: `Data/Scripts.rxdata`, `Data/Map001.rxdata`, `Data/System.rxdata`, etc.

Por defecto, tanto el launcher como `generate-manifest.ps1`:
- **Siempre protegen** `Saves/`, `Save/`, `Backups/`, `Screenshots/`, `Save*.rxdata`, `Game.rxdata`, `*save*.rxdata`, `options.rxdata`, `*.rxdata.bak`, cualquier `.rxdata` en la raíz (`excludeRootRxdata: true`), y configuraciones locales (`settings.ini`, `local.cfg`, `local_config.json`, `user_config.json`, `mkxp.json`, `launcher.config.json`, `launcher_state.json`).
- **Permiten actualizar** `Data/*.rxdata` para que los parches de mapas y scripts funcionen.
- Si deseas bloquear **absolutamente todos** los `.rxdata` (incluida la carpeta `Data/`), cambia `"excludeAllRxdata": true` y usa `-ExcludeAllRxdata` al generar el manifiesto.

---

## 3. Cómo funciona la actualización segura

1. Consulta `https://api.github.com/repos/{owner}/{repo}/releases/latest`.
2. Descarga el asset `manifest.json` del último Release.
3. Compara cada archivo local contra `manifest.json` (existencia, tamaño y **SHA-256**).
4. Ignora cualquier archivo excluido (reglas locales + `excludedPatterns` del manifiesto).
5. Descarga **únicamente** los archivos nuevos o modificados a una carpeta temporal (`_staging/<id>/files/`).
6. Verifica el **SHA-256** y el tamaño de cada archivo descargado **antes** de reemplazar nada.
7. Si `Game.exe` está cerrado, realiza respaldo temporal de los archivos a reemplazar y los sustituye de forma segura (con *rollback* automático si ocurre un error a mitad del proceso).
8. Limpia `_staging/` y actualiza `launcher_state.json`.
9. Si no hay internet pero `Game.exe` existe y `allowOfflinePlay` es `true`, permite jugar en modo sin conexión.

---

## 4. Generación de `manifest.json` (sin Python)

### Opción A: Script local en PowerShell (`tools/generate-manifest.ps1`)

Funciona en Windows PowerShell 5.1 (incluido en Windows) y en PowerShell 7+.

> Si Windows bloquea la ejecución de scripts locales por directiva de seguridad, antepón `powershell -ExecutionPolicy Bypass -File` (ejemplo: `powershell -ExecutionPolicy Bypass -File .\tools\generate-manifest.ps1 ...`).

#### Si tu juego tiene menos de 1,000 archivos (assets directos en GitHub Releases)

GitHub Releases no permite `/` en el nombre de los assets y tiene un límite de 1,000 assets por release. Usa `-AssetNameMode FlattenDoubleUnderscore`:

```powershell
.\tools\generate-manifest.ps1 `
    -GameDir "C:\Builds\PokemonTRI" `
    -Version "v1.0.1" `
    -OutputPath ".\dist\manifest.json" `
    -AssetNameMode FlattenDoubleUnderscore `
    -StageAssetsDir ".\dist\assets" `
    -Notes "Corrección de bugs en Ruta 2 y mejoras de audio."
```

Luego sube `dist/manifest.json` y el contenido de `dist/assets/` al Release `v1.0.1` en GitHub.

#### Si tu juego tiene 1,000 archivos o más (recomendado para RPG Maker XP / Essentials)

Usa `-BaseUrl` apuntando al host estático donde subas la carpeta compilada del juego (por ejemplo, una rama/carpeta de GitHub con `raw.githubusercontent.com`, GitHub Pages, Cloudflare R2 o S3), y sube únicamente `manifest.json` al Release de GitHub:

```powershell
.\tools\generate-manifest.ps1 `
    -GameDir "C:\Builds\PokemonTRI" `
    -Version "v1.0.1" `
    -OutputPath ".\dist\manifest.json" `
    -BaseUrl "https://raw.githubusercontent.com/TU_USUARIO/TU_REPOSITORIO/v1.0.1/GameBuild/" `
    -Notes "Parche v1.0.1"
```

### Opción B: GitHub Actions (`.github/workflows/release-manifest.yml`)

1. Publica la carpeta compilada del juego (por defecto `GameBuild/`) en tu repositorio de GitHub (separada del proyecto del launcher o en el repo de distribución).
2. Crea un tag `v1.0.0` (o ejecuta manualmente el workflow desde la pestaña **Actions** → *Generar manifest.json del Release*).
3. El workflow ejecuta `tools/generate-manifest.ps1`, guarda `manifest.json` como artefacto y lo adjunta automáticamente al Release.

---

## 5. Compilar un `.exe` portable (sin Python para el usuario final)

### Opción A: Compilar localmente en Windows con .NET 8 SDK

1. Instala el **.NET 8 SDK** (solo necesario en la PC que compila, **no** en la del jugador):
   ```powershell
   winget install Microsoft.DotNet.SDK.8
   ```
   Cierra y vuelve a abrir la terminal, luego verifica con `dotnet --version`.

2. Publica un único `.exe` portable *self-contained* (no exige `.NET` ni Python en la PC del jugador):
   ```powershell
   dotnet publish src/PokemonTRILauncher/PokemonTRILauncher.csproj `
       -c Release `
       -r win-x64 `
       --self-contained true `
       -p:PublishSingleFile=true `
       -p:IncludeNativeLibrariesForSelfExtract=true `
       -p:EnableCompressionInSingleFile=true `
       -p:DebugType=none `
       -o publish/win-x64
   ```

3. Distribuye al jugador estos dos archivos juntos:
   - `publish/win-x64/PokemonTRILauncher.exe`
   - `publish/win-x64/launcher.config.json` (ya configurado con tu `githubOwner` y `githubRepo`)

> **Alternativa más liviana (requiere .NET 8 Desktop Runtime en la PC del jugador):** cambia `--self-contained true` por `--self-contained false`.

### Opción B: Compilar en la nube con GitHub Actions (sin instalar .NET SDK)

Se incluye el workflow `.github/workflows/build-launcher.yml`:
1. Sube este repositorio a GitHub.
2. Ve a **Actions** → **Compilar Launcher portable (.exe)** → **Run workflow** (o crea un tag `launcher-v1.0.0`).
3. Descarga el artefacto `PokemonTRILauncher-win-x64` con el `.exe` portable y `launcher.config.json`.
