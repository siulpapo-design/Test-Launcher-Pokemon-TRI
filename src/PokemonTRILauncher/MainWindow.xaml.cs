using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PokemonTRILauncher.Helpers;
using PokemonTRILauncher.Models;
using PokemonTRILauncher.Services;

namespace PokemonTRILauncher;

public partial class MainWindow : Window
{
    private readonly string _baseDir;
    private readonly LauncherConfig _config;
    private readonly GitHubReleaseService _gitHubService;
    private readonly UpdateService _updateService;
    private readonly LauncherSelfUpdateService _launcherUpdateService;
    private readonly GameServerService _serverService;
    private readonly DispatcherTimer _serverStatusTimer;
    private readonly DispatcherTimer _copyFeedbackTimer;

    private UpdatePlan? _pendingPlan;
    private LauncherUpdateInfo? _pendingLauncherUpdate;
    private CancellationTokenSource? _activeCts;
    private bool _isBusy;
    private bool _isServerBusy;
    private string? _primaryServerIp;

    public MainWindow()
    {
        InitializeComponent();

        _baseDir = AppContext.BaseDirectory;
        var (config, configWarning) = LauncherConfig.Load(_baseDir);
        _config = config;
        LauncherLogger.Initialize(_config.ResolveLogPath(_baseDir));
        LauncherLogger.Info($"Iniciando {_config.GameName} Launcher (baseDir={_baseDir})");

        _gitHubService = new GitHubReleaseService(_config);
        _updateService = new UpdateService(_config, _gitHubService, _baseDir);
        _launcherUpdateService = new LauncherSelfUpdateService(_config, _gitHubService, _baseDir);
        _serverService = new GameServerService(
            _config.ResolveServerExecutablePath(_baseDir),
            _config.ServerPort,
            _config.ShowServerConsole);

        _serverStatusTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _serverStatusTimer.Tick += (_, _) => RefreshServerStatusUi();

        _copyFeedbackTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _copyFeedbackTimer.Tick += (_, _) => ResetCopyIpButton();

        StateChanged += MainWindow_StateChanged;
        ApplyInitialUiState(configWarning);

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void ApplyInitialUiState(string? configWarning)
    {
        Title = $"{_config.GameName} Launcher";
        GameTitleText.Text = _config.GameName;

        var gameDir = _config.ResolveGameDirectory(_baseDir);
        GamePathHintText.Text = $"Juego: {_config.GameDirectory}\\";
        GamePathHintText.ToolTip = gameDir;

        var state = LocalLauncherState.Load(_config.ResolveStatePath(_baseDir));
        InstalledVersionText.Text = string.IsNullOrWhiteSpace(state.InstalledVersion)
            ? (GameExecutableExists() ? "Sin registrar" : "No instalado")
            : state.InstalledVersion;

        RefreshServerIpDisplay();
        RefreshServerStatusUi();

        if (!string.IsNullOrWhiteSpace(configWarning))
        {
            ShowError(configWarning, $"Revisa '{LauncherConfig.DefaultFileName}' junto al ejecutable.");
        }

        RefreshPrimaryButton();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _serverStatusTimer.Start();

        if (!_config.IsGitHubConfigured)
        {
            SetBadge("Sin configurar", "#F59E0B", "#2B2110", "#78350F");
            ShowError(
                "Repositorio de GitHub no configurado.",
                $"Abre '{LauncherConfig.DefaultFileName}' junto al launcher y reemplaza 'githubOwner' y 'githubRepo'.");
            ProgressStatusText.Text = "Configuración pendiente.";
            RefreshPrimaryButton();
            return;
        }

        if (_config.AutoCheckOnStartup)
        {
            await CheckForUpdatesAsync();
        }
        else
        {
            SetBadge("Listo", "#94A3B8", "#1E293B", "#243248");
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _serverStatusTimer.Stop();
        _copyFeedbackTimer.Stop();
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        _gitHubService.Dispose();
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            // Evita el recorte de ~7px en los bordes con WindowChrome al maximizar.
            WindowBorder.Margin = new Thickness(7);
            WindowBorder.BorderThickness = new Thickness(0);
            MaximizeRestoreIcon.Data = Geometry.Parse("M 2,0.5 L 9.5,0.5 L 9.5,8 M 0.5,2.5 L 8,2.5 L 8,10 L 0.5,10 Z");
            MaximizeRestoreButton.ToolTip = "Restaurar";
        }
        else
        {
            WindowBorder.Margin = new Thickness(0);
            WindowBorder.BorderThickness = new Thickness(1);
            MaximizeRestoreIcon.Data = Geometry.Parse("M 0.5,0.5 L 9.5,0.5 L 9.5,9.5 L 0.5,9.5 Z");
            MaximizeRestoreButton.ToolTip = "Maximizar";
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeRestoreButton_Click(object sender, RoutedEventArgs e) =>
        ToggleMaximizeRestore();

    private void CloseButton_Click(object sender, RoutedEventArgs e) =>
        Close();

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private async void CheckButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            _activeCts?.Cancel();
            ProgressStatusText.Text = "Cancelando operación...";
            return;
        }

        await CheckForUpdatesAsync();
    }

    private async void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        await CheckForUpdatesAsync();
    }

    private async void PrimaryActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        if (_pendingPlan is { HasUpdates: true })
        {
            await ApplyPendingUpdateAsync(_pendingPlan);
            return;
        }

        LaunchInstalledGame();
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var gameDir = _config.ResolveGameDirectory(_baseDir);
        try
        {
            Directory.CreateDirectory(gameDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = gameDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowError($"No se pudo abrir la carpeta del juego: {ex.Message}", gameDir);
        }
    }

    private async void ToggleServerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isServerBusy)
        {
            return;
        }

        _isServerBusy = true;
        SetServerButtonsEnabled(false);

        try
        {
            var status = _serverService.GetStatus();
            if (status.IsRunning)
            {
                SetServerBadge("Deteniendo...", "#F59E0B", "#2B2110", "#78350F");
                await _serverService.StopAsync();
            }
            else
            {
                SetServerBadge("Iniciando...", "#38BDF8", "#0F2436", "#1D4D73");
                await _serverService.StartAsync();
            }

            HideError();
        }
        catch (Exception ex)
        {
            LauncherLogger.Error("Error al iniciar/detener el servidor", ex);
            ShowError(
                $"No se pudo cambiar el estado del servidor: {ex.Message}",
                $"Verifica que '{_config.ServerExecutable}' exista dentro de '{_serverService.ServerDirectory}'.");
        }
        finally
        {
            _isServerBusy = false;
            RefreshServerStatusUi();
        }
    }

    private async void RestartServerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isServerBusy)
        {
            return;
        }

        _isServerBusy = true;
        SetServerButtonsEnabled(false);
        SetServerBadge("Reiniciando...", "#38BDF8", "#0F2436", "#1D4D73");

        try
        {
            await _serverService.RestartAsync();
            HideError();
        }
        catch (Exception ex)
        {
            LauncherLogger.Error("Error al reiniciar el servidor", ex);
            ShowError(
                $"No se pudo reiniciar el servidor: {ex.Message}",
                $"Verifica que '{_config.ServerExecutable}' exista dentro de '{_serverService.ServerDirectory}'.");
        }
        finally
        {
            _isServerBusy = false;
            RefreshServerStatusUi();
        }
    }

    private void CopyServerIpButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshServerIpDisplay();
        var valueToCopy = _primaryServerIp ?? $"127.0.0.1:{_serverService.Port}";
        try
        {
            Clipboard.SetText(valueToCopy);
            ProgressDetailText.Text = $"Dirección copiada al portapapeles: {valueToCopy}";
            ShowCopyIpFeedback();
        }
        catch (Exception ex)
        {
            ShowError($"No se pudo copiar la IP: {ex.Message}", valueToCopy);
        }
    }

    private void ShowCopyIpFeedback()
    {
        _copyFeedbackTimer.Stop();
        CopyServerIpButton.Tag = "Copied";
        SetCopyButtonLabel("¡Copiado!");
        _copyFeedbackTimer.Start();
    }

    private void ResetCopyIpButton()
    {
        _copyFeedbackTimer.Stop();
        CopyServerIpButton.Tag = null;
        SetCopyButtonLabel("Copiar IP");
    }

    private void SetCopyButtonLabel(string label)
    {
        if (CopyServerIpButton.Content is StackPanel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is TextBlock tb)
                {
                    tb.Text = label;
                    return;
                }
            }
        }
    }

    private void ServerFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dir = _serverService.ServerDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowError($"No se pudo abrir la carpeta del servidor: {ex.Message}", dir);
        }
    }

    private void RefreshServerIpDisplay()
    {
        var ips = GameServerService.GetLocalIpv4Addresses();
        if (ips.Count == 0)
        {
            _primaryServerIp = $"127.0.0.1:{_serverService.Port}";
            ServerIpText.Text = $"Local: 127.0.0.1:{_serverService.Port} (sin red LAN/VPN detectada)";
            return;
        }

        _primaryServerIp = $"{ips[0].Address}:{_serverService.Port}";
        var summary = string.Join(" · ", ips.Take(3).Select(e => $"{e.InterfaceName}: {e.Address}:{_serverService.Port}"));
        ServerIpText.Text = summary;
        ServerIpText.ToolTip = string.Join(Environment.NewLine, ips.Select(e => $"{e.InterfaceName}: {e.Address}:{_serverService.Port}"));
    }

    private void RefreshServerStatusUi()
    {
        if (_isServerBusy)
        {
            return;
        }

        var status = _serverService.GetStatus();
        if (!status.ExecutableExists && !status.IsRunning)
        {
            SetServerBadge("No encontrado", "#F87171", "#2A1219", "#7F1D1D");
            ToggleServerButton.Content = "Iniciar servidor";
            ToggleServerButton.Tag = "Stopped";
            ToggleServerButton.IsEnabled = false;
            RestartServerButton.IsEnabled = false;
            ServerIpText.Text = $"Coloca '{_config.ServerExecutable}' en: {_serverService.ServerDirectory}";
            ServerIpText.ToolTip = ServerIpText.Text;
            return;
        }

        if (status.IsRunning)
        {
            var label = status.ProcessId.HasValue
                ? $"Activo · Puerto {status.Port} (PID {status.ProcessId})"
                : $"Activo · Puerto {status.Port}";
            SetServerBadge(label, "#22C55E", "#0C2920", "#14533E");
            ToggleServerButton.Content = "Detener servidor";
            ToggleServerButton.Tag = "Running";
            ToggleServerButton.IsEnabled = true;
            RestartServerButton.IsEnabled = true;
        }
        else
        {
            SetServerBadge("Detenido", "#93A8C6", "#1A253A", "#2A3C5B");
            ToggleServerButton.Content = "Iniciar servidor";
            ToggleServerButton.Tag = "Stopped";
            ToggleServerButton.IsEnabled = true;
            RestartServerButton.IsEnabled = false;
        }
    }

    private void SetServerButtonsEnabled(bool enabled)
    {
        ToggleServerButton.IsEnabled = enabled;
        RestartServerButton.IsEnabled = enabled;
    }

    private async Task CheckForUpdatesAsync()
    {
        HideError();
        BeginOperation("Verificando...", isIndeterminate: true);
        SetBadge("Verificando...", "#38BDF8", "#0F2436", "#1D4D73");

        _activeCts = new CancellationTokenSource();
        var progress = new Progress<UpdateProgress>(OnProgressReported);

        try
        {
            var plan = await _updateService.CheckForUpdatesAsync(progress, _activeCts.Token);
            _updateService.SaveCheckedState();

            _pendingLauncherUpdate = await _launcherUpdateService
                .CheckLauncherUpdateAsync(plan.Manifest, plan.Release, _activeCts.Token);
            RefreshLauncherUpdateBanner();

            LatestVersionText.Text = plan.Manifest.Version;
            var rawDate = plan.Manifest.ReleaseDate;
            ReleaseDateText.Text = FormatReleaseDateForDisplay(rawDate);
            ReleaseDateText.ToolTip = string.IsNullOrWhiteSpace(rawDate) ? null : rawDate;
            ReleaseNotesBox.Text = string.IsNullOrWhiteSpace(plan.Manifest.Notes)
                ? "Este Release no incluye notas adicionales."
                : plan.Manifest.Notes;

            if (plan.HasUpdates)
            {
                _pendingPlan = plan;
                var displayBytes = (plan.HasValidFullPackage &&
                                    (plan.FilesToUpdate.Count >= _config.FullPackageThresholdFiles ||
                                     plan.TotalDownloadBytes >= (long)(plan.Manifest.FullPackage!.Size * 0.6)))
                    ? plan.Manifest.FullPackage!.Size
                    : plan.TotalDownloadBytes;

                PendingSizeText.Text = FormatHelper.FormatBytes(displayBytes);
                SetBadge("Actualización disponible", "#F59E0B", "#2B2110", "#78350F");
                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = 0;
                ProgressPercentText.Text = "0%";
                ProgressPercentText.Foreground = BrushFromHex("#38BDF8");
                ProgressStatusText.Text =
                    $"Se encontraron {plan.FilesToUpdate.Count} archivo(s) nuevos o modificados ({FormatHelper.FormatBytes(displayBytes)}).";
                ProgressDetailText.Text = plan.HasValidFullPackage && plan.FilesToUpdate.Count >= _config.FullPackageThresholdFiles
                    ? "Modo descarga rápida activado (paquete ZIP con conexiones paralelas)."
                    : plan.SkippedExcludedCount > 0
                        ? $"Archivos omitidos/protegidos (saves y configs locales): {plan.SkippedExcludedCount}."
                        : "Listo para descargar en carpeta temporal antes de reemplazar.";
                ProgressStatsText.Text = $"{plan.UpToDateCount} sin cambios";
            }
            else
            {
                _pendingPlan = null;
                PendingSizeText.Text = "0 MB";
                if (GameExecutableExists() || plan.UpToDateCount > 0)
                {
                    _updateService.SaveUpdatedState(plan.Manifest.Version);
                    InstalledVersionText.Text = plan.Manifest.Version;
                }
                SetBadge("Actualizado", "#10B981", "#0C2920", "#14533E");
                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = 100;
                ProgressPercentText.Text = "100%";
                ProgressPercentText.Foreground = BrushFromHex("#22C55E");
                ProgressStatusText.Text = $"Tu juego está actualizado ({plan.Manifest.Version}).";
                ProgressDetailText.Text =
                    $"{plan.UpToDateCount} archivo(s) verificados por SHA-256 · {plan.SkippedExcludedCount} protegido(s).";
                ProgressStatsText.Text = string.Empty;
            }
        }
        catch (OperationCanceledException)
        {
            SetBadge("Cancelado", "#94A3B8", "#1E293B", "#243248");
            UpdateProgressBar.IsIndeterminate = false;
            ProgressStatusText.Text = "Comprobación cancelada.";
            ProgressStatsText.Text = string.Empty;
        }
        catch (LauncherNetworkException ex)
        {
            LauncherLogger.Error("Error de red al comprobar actualizaciones", ex);
            _pendingPlan = null;
            var offlinePlayable = _config.AllowOfflinePlay && GameExecutableExists();
            SetBadge(offlinePlayable ? "Sin conexión" : "Error de red", "#F87171", "#2A1219", "#7F1D1D");
            ShowError(ex.UserMessage, ex.Suggestion);
            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = 0;
            ProgressPercentText.Text = "—";
            ProgressPercentText.Foreground = BrushFromHex("#93A8C6");
            ProgressStatusText.Text = offlinePlayable
                ? "No se pudo comprobar actualizaciones. Puedes jugar sin conexión."
                : "No se pudo comprobar actualizaciones.";
            ProgressStatsText.Text = string.Empty;
        }
        catch (Exception ex)
        {
            LauncherLogger.Error("Error al verificar archivos", ex);
            _pendingPlan = null;
            SetBadge("Error", "#F87171", "#2A1219", "#7F1D1D");
            ShowError($"Error al verificar archivos: {ex.Message}", "Revisa el manifiesto y los permisos de la carpeta del juego.");
            UpdateProgressBar.IsIndeterminate = false;
            ProgressStatusText.Text = "La verificación falló.";
            ProgressStatsText.Text = string.Empty;
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task ApplyPendingUpdateAsync(UpdatePlan plan)
    {
        HideError();
        BeginOperation("Preparando descarga...", isIndeterminate: false);
        SetBadge("Actualizando...", "#38BDF8", "#0F2436", "#1D4D73");

        _activeCts = new CancellationTokenSource();
        var progress = new Progress<UpdateProgress>(OnProgressReported);

        try
        {
            await _updateService.ApplyUpdateAsync(plan, progress, _activeCts.Token);

            _pendingPlan = null;
            InstalledVersionText.Text = plan.Manifest.Version;
            LatestVersionText.Text = plan.Manifest.Version;
            PendingSizeText.Text = "0 MB";

            SetBadge("Actualizado", "#10B981", "#0C2920", "#14533E");
            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = 100;
            ProgressPercentText.Text = "100%";
            ProgressPercentText.Foreground = BrushFromHex("#22C55E");
            ProgressStatusText.Text = $"Actualización completada a la versión {plan.Manifest.Version}.";
            ProgressDetailText.Text = "Partidas guardadas (.rxdata) y configuraciones locales intactas.";
            ProgressStatsText.Text = string.Empty;
        }
        catch (OperationCanceledException)
        {
            SetBadge("Cancelado", "#F59E0B", "#2B2110", "#78350F");
            ProgressStatusText.Text = "Descarga cancelada. Los archivos actuales del juego no fueron modificados.";
            ProgressStatsText.Text = string.Empty;
        }
        catch (LauncherNetworkException ex)
        {
            SetBadge("Error de descarga", "#F87171", "#2A1219", "#7F1D1D");
            ShowError(
                ex.UserMessage,
                $"Tus archivos actuales no se sobrescribieron. {ex.Suggestion ?? string.Empty} (Detalle en {_config.LogFileName})");
            ProgressStatusText.Text = "Error de red durante la descarga.";
            ProgressStatsText.Text = string.Empty;
        }
        catch (Exception ex)
        {
            SetBadge("Error", "#F87171", "#2A1219", "#7F1D1D");
            ShowError(
                $"No se pudo completar la actualización: {ex.Message}",
                $"Se conservaron/restauraron los archivos anteriores. Revisa '{_config.LogFileName}' para más detalle.");
            ProgressStatusText.Text = "Error al aplicar la actualización.";
            ProgressStatsText.Text = string.Empty;
        }
        finally
        {
            EndOperation();
        }
    }

    private void LaunchInstalledGame()
    {
        var exePath = _config.ResolveGameExecutablePath(_baseDir);
        try
        {
            if (GameLaunchService.IsGameRunning(exePath))
            {
                ShowError(
                    $"'{_config.GameExecutable}' ya se está ejecutando.",
                    "Cierra la ventana actual antes de abrir otra instancia.");
                return;
            }

            var process = GameLaunchService.LaunchGame(exePath);
            HideError();
            ProgressStatusText.Text = $"Ejecutando {_config.GameExecutable}...";

            if (_config.MinimizeOnGameLaunch)
            {
                WindowState = WindowState.Minimized;
            }

            process.EnableRaisingEvents = true;
            process.Exited += (_, _) =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_config.MinimizeOnGameLaunch && WindowState == WindowState.Minimized)
                    {
                        WindowState = WindowState.Normal;
                        Activate();
                    }

                    ProgressStatusText.Text = "Listo.";
                    RefreshPrimaryButton();
                });
            };
        }
        catch (Exception ex)
        {
            ShowError(
                $"No se pudo iniciar '{_config.GameExecutable}': {ex.Message}",
                $"Verifica que el archivo exista dentro de '{_config.ResolveGameDirectory(_baseDir)}'.");
        }
    }

    private void OnProgressReported(UpdateProgress report)
    {
        UpdateProgressBar.IsIndeterminate = report.Phase == UpdatePhase.CheckingRelease;
        ProgressStatusText.Text = report.StatusText;

        if (!UpdateProgressBar.IsIndeterminate)
        {
            var pct = report.Percentage;
            UpdateProgressBar.Value = pct;
            ProgressPercentText.Text = $"{pct:0.#}%";
            ProgressPercentText.Foreground = BrushFromHex(pct >= 100.0 ? "#22C55E" : "#38BDF8");
        }
        else
        {
            ProgressPercentText.Text = "—";
            ProgressPercentText.Foreground = BrushFromHex("#93A8C6");
        }

        if (!string.IsNullOrWhiteSpace(report.CurrentFile))
        {
            ProgressDetailText.Text = report.CurrentFile;
        }

        ProgressStatsText.Text = report.Phase switch
        {
            UpdatePhase.Downloading when report.TotalBytes > 0 && report.TotalFiles <= 1 =>
                $"{FormatHelper.FormatBytes(report.BytesDownloaded)} / {FormatHelper.FormatBytes(report.TotalBytes)} · {FormatHelper.FormatSpeed(report.SpeedBytesPerSecond)}",
            UpdatePhase.Downloading or UpdatePhase.Verifying when report.TotalBytes > 0 =>
                $"{report.FilesCompleted}/{report.TotalFiles} · {FormatHelper.FormatBytes(report.BytesDownloaded)} / {FormatHelper.FormatBytes(report.TotalBytes)} · {FormatHelper.FormatSpeed(report.SpeedBytesPerSecond)}",
            UpdatePhase.ComparingFiles or UpdatePhase.Verifying or UpdatePhase.Extracting or UpdatePhase.Applying when report.TotalFiles > 0 =>
                $"{report.FilesCompleted} / {report.TotalFiles} archivos",
            _ => string.Empty
        };
    }

    private async void UpdateLauncherButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _pendingLauncherUpdate is null)
        {
            return;
        }

        var update = _pendingLauncherUpdate;
        HideError();
        BeginOperation($"Descargando launcher v{update.Package.Version}...", isIndeterminate: false);
        UpdateLauncherButton.IsEnabled = false;
        SetBadge("Actualizando launcher...", "#38BDF8", "#0F2436", "#1D4D73");

        _activeCts = new CancellationTokenSource();
        var progress = new Progress<UpdateProgress>(OnProgressReported);

        try
        {
            await _launcherUpdateService.DownloadAndLaunchUpdaterAsync(update, progress, _activeCts.Token);
            ProgressStatusText.Text = "Reiniciando para aplicar la actualización del launcher...";
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            SetBadge("Cancelado", "#F59E0B", "#2B2110", "#78350F");
            ProgressStatusText.Text = "Actualización del launcher cancelada.";
            EndOperation();
            UpdateLauncherButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            LauncherLogger.Error("Error al actualizar el launcher", ex);
            SetBadge("Error", "#F87171", "#2A1219", "#7F1D1D");
            ShowError(
                $"No se pudo actualizar el launcher: {ex.Message}",
                $"Revisa '{_config.LogFileName}' para más detalle.");
            EndOperation();
            UpdateLauncherButton.IsEnabled = true;
        }
    }

    private void RefreshLauncherUpdateBanner()
    {
        if (_pendingLauncherUpdate is null)
        {
            LauncherUpdateBanner.Visibility = Visibility.Collapsed;
            return;
        }

        var pkg = _pendingLauncherUpdate.Package;
        var sizeLabel = pkg.Size > 0 ? $" · {FormatHelper.FormatBytes(pkg.Size)}" : string.Empty;
        LauncherUpdateTitleText.Text =
            $"Nueva versión del launcher disponible: v{pkg.Version}{sizeLabel} (actual: v{_pendingLauncherUpdate.CurrentVersion})";
        LauncherUpdateDetailText.Text = string.IsNullOrWhiteSpace(pkg.Notes)
            ? "Se actualizará únicamente el launcher sin volver a descargar el juego."
            : pkg.Notes;
        UpdateLauncherButton.IsEnabled = !_isBusy;
        LauncherUpdateBanner.Visibility = Visibility.Visible;
    }

    private void BeginOperation(string statusText, bool isIndeterminate)
    {
        _isBusy = true;
        ProgressStatusText.Text = statusText;
        UpdateProgressBar.IsIndeterminate = isIndeterminate;
        CheckButton.Content = "Cancelar";
        CheckButton.IsEnabled = true;
        PrimaryActionButton.IsEnabled = false;
        RetryButton.IsEnabled = false;
        UpdateLauncherButton.IsEnabled = false;
    }

    private void EndOperation()
    {
        _isBusy = false;
        _activeCts?.Dispose();
        _activeCts = null;
        CheckButton.Content = "Buscar actualizaciones";
        CheckButton.IsEnabled = true;
        RetryButton.IsEnabled = true;
        UpdateLauncherButton.IsEnabled = _pendingLauncherUpdate is not null;
        RefreshPrimaryButton();
    }

    private void RefreshPrimaryButton()
    {
        if (_pendingPlan is { HasUpdates: true })
        {
            PrimaryActionButton.Content = "Actualizar";
            PrimaryActionButton.IsEnabled = !_isBusy;
            return;
        }

        PrimaryActionButton.Content = "Jugar";
        PrimaryActionButton.IsEnabled = !_isBusy && GameExecutableExists();
    }

    private bool GameExecutableExists() =>
        File.Exists(_config.ResolveGameExecutablePath(_baseDir));

    private void SetBadge(string text, string foregroundHex, string backgroundHex, string borderHex)
    {
        StatusBadgeText.Text = text;
        StatusBadgeText.Foreground = BrushFromHex(foregroundHex);
        StatusBadge.Background = BrushFromHex(backgroundHex);
        StatusBadge.BorderBrush = BrushFromHex(borderHex);
    }

    private void SetServerBadge(string text, string foregroundHex, string backgroundHex, string borderHex)
    {
        ServerBadgeText.Text = text;
        ServerBadgeText.Foreground = BrushFromHex(foregroundHex);
        ServerBadge.Background = BrushFromHex(backgroundHex);
        ServerBadge.BorderBrush = BrushFromHex(borderHex);
    }

    private void ShowError(string message, string? suggestion)
    {
        ErrorTitleText.Text = message;
        ErrorSuggestionText.Text = suggestion ?? string.Empty;
        ErrorSuggestionText.Visibility = string.IsNullOrWhiteSpace(suggestion)
            ? Visibility.Collapsed
            : Visibility.Visible;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        ErrorBanner.Visibility = Visibility.Collapsed;
    }

    private static string FormatReleaseDateForDisplay(string? rawDate)
    {
        if (string.IsNullOrWhiteSpace(rawDate))
        {
            return string.Empty;
        }

        if (DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            return dto.ToLocalTime().ToString("dd MMM yyyy · HH:mm", CultureInfo.GetCultureInfo("es-ES"));
        }

        return rawDate;
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        new((Color)ColorConverter.ConvertFromString(hex));
}
