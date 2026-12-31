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

El launcher, el juego y el servidor cooperativo viven en carpetas separadas (la carpeta original de RPG Maker XP nunca se modifica):

```text
CarpetaDistribucion/
├── PokemonTRILauncher.exe
├── launcher.config.json
├── launcher_state.json       (se crea automáticamente)
├── launcher.log              (registro de diagnóstico)
├── Servidor/                 (opcional, para alojar partidas cooperativas)
│   ├── ServidorPokemonTRI.exe
│   └── party_save.json       (progreso cooperativo, nunca se sobrescribe)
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

## 3. Cómo funciona la actualización rápida y segura

1. Consulta el último Release en GitHub (si la API REST alcanza su límite de 60 peticiones/hora, cambia automáticamente a la descarga directa `/releases/latest/download/manifest.json` sin límite de API).
2. Descarga `manifest.json` y compara cada archivo local por existencia, tamaño y **SHA-256**.
3. Ignora cualquier archivo excluido (saves, `party_save*.json` y configs locales).
4. **Modo rápido (instalación inicial o actualizaciones grandes):** si el manifiesto incluye `fullPackage` (ej. `PokemonTRI-v1.0.0.zip`), descarga ese único archivo mediante **8 conexiones HTTP Range en paralelo** (aprovechando conexiones de 600 Mbps en pocos segundos), verifica su SHA-256 y extrae únicamente los archivos necesarios a `_staging/`.
5. **Modo incremental (actualizaciones pequeñas o respaldo automático):** descarga únicamente los archivos nuevos o modificados en paralelo (**24 conexiones simultáneas**, HTTP/2 si está disponible, reintentos automáticos con backoff) hacia `_staging/`.
6. Si `Game.exe` está cerrado, realiza respaldo temporal de los archivos a reemplazar y los sustituye de forma segura (con *rollback* automático si ocurre un error).
7. Limpia `_staging/` y actualiza `launcher_state.json`. Todos los errores de red se registran en `launcher.log`.
8. Incluye un panel **Servidor cooperativo** para iniciar, detener y reiniciar `ServidorPokemonTRI.exe` (puerto `5000`), además de mostrar y copiar la IPv4 local (Radmin VPN / ZeroTier / LAN).

---

## 4. Publicar actualizaciones (juego y/o launcher) en un solo comando

Usa `tools/prepare-release.ps1` para **cada actualización futura** (juego, launcher o ambos). Lee `C:\PokemonTRI\Essentials FRLG` en **modo solo lectura**, compila el `.exe` con `ICON.ico`, sincroniza solo archivos cambiados a `GameBuild/` y genera `dist/manifest.json` con SHA-256 **tanto del juego como del launcher** (auto-actualización integrada):

```powershell
# Actualización completa (juego + launcher + paquete ZIP rápido):
powershell -ExecutionPolicy Bypass -File .\tools\prepare-release.ps1 `
    -Version "v1.2.0" `
    -LauncherVersion "1.2.0" `
    -CreatePackageZip `
    -Notes "Resumen de cambios del parche."

# Solo actualización del launcher (sin tocar archivos de GameBuild):
powershell -ExecutionPolicy Bypass -File .\tools\prepare-release.ps1 `
    -Version "v1.2.0" `
    -LauncherVersion "1.2.0" `
    -SkipGameSync `
    -Notes "Mejoras en el launcher."
```

Luego:
1. En **GitHub Desktop**: haz **Commit & Push** a `main` (`GameBuild/` y código fuente).
2. En **GitHub Releases**: sube `dist/manifest.json`, `dist/PokemonTRILauncher.exe`, `dist/PokemonTRILauncher-win-x64.zip` (y `dist/PokemonTRI-<version>.zip` si usaste `-CreatePackageZip`).

> Los jugadores con launcher v1.1.0 o superior recibirán un banner **Actualizar launcher** y se actualizarán automáticamente en segundos sin volver a descargar el juego ni perder sus partidas.

---

## 5. Generación manual de `manifest.json` (sin Python)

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

Usa `-BaseUrl` para las actualizaciones incrementales **y** `-CreatePackageZip` para generar el paquete ZIP rápido de instalación inicial (se sube junto con `manifest.json` al Release de GitHub):

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\generate-manifest.ps1 `
    -GameDir "C:\PokemonTRI\Essentials FRLG" `
    -Version "v1.0.1" `
    -OutputPath ".\dist\manifest.json" `
    -BaseUrl "https://raw.githubusercontent.com/TU_USUARIO/TU_REPOSITORIO/main/GameBuild/" `
    -CreatePackageZip `
    -PackageUrlPrefix "https://github.com/TU_USUARIO/TU_REPOSITORIO/releases/download/v1.0.1/" `
    -SyncGameBuildDir ".\GameBuild" `
    -Notes "Parche v1.0.1"
```

La carpeta original `C:\PokemonTRI\Essentials FRLG` se lee siempre en **modo solo lectura** (no se modifica).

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
