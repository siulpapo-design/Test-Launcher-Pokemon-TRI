using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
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

    private UpdatePlan? _pendingPlan;
    private CancellationTokenSource? _activeCts;
    private bool _isBusy;

    public MainWindow()
    {
        InitializeComponent();

        _baseDir = AppContext.BaseDirectory;
        var (config, configWarning) = LauncherConfig.Load(_baseDir);
        _config = config;
        _gitHubService = new GitHubReleaseService(_config);
        _updateService = new UpdateService(_config, _gitHubService, _baseDir);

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

        if (!string.IsNullOrWhiteSpace(configWarning))
        {
            ShowError(configWarning, $"Revisa '{LauncherConfig.DefaultFileName}' junto al ejecutable.");
        }

        RefreshPrimaryButton();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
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
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        _gitHubService.Dispose();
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

            LatestVersionText.Text = plan.Manifest.Version;
            ReleaseDateText.Text = plan.Manifest.ReleaseDate ?? string.Empty;
            ReleaseNotesBox.Text = string.IsNullOrWhiteSpace(plan.Manifest.Notes)
                ? "Este Release no incluye notas adicionales."
                : plan.Manifest.Notes;

            if (plan.HasUpdates)
            {
                _pendingPlan = plan;
                PendingSizeText.Text = FormatHelper.FormatBytes(plan.TotalDownloadBytes);
                SetBadge("Actualización disponible", "#F59E0B", "#2B2110", "#78350F");
                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = 0;
                ProgressPercentText.Text = "0%";
                ProgressStatusText.Text =
                    $"Se encontraron {plan.FilesToUpdate.Count} archivo(s) nuevos o modificados ({FormatHelper.FormatBytes(plan.TotalDownloadBytes)}).";
                ProgressDetailText.Text = plan.SkippedExcludedCount > 0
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
            _pendingPlan = null;
            var offlinePlayable = _config.AllowOfflinePlay && GameExecutableExists();
            SetBadge(offlinePlayable ? "Sin conexión" : "Error de red", "#F87171", "#2A1219", "#7F1D1D");
            ShowError(ex.UserMessage, ex.Suggestion);
            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = 0;
            ProgressPercentText.Text = "—";
            ProgressStatusText.Text = offlinePlayable
                ? "No se pudo comprobar actualizaciones. Puedes jugar sin conexión."
                : "No se pudo comprobar actualizaciones.";
            ProgressStatsText.Text = string.Empty;
        }
        catch (Exception ex)
        {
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
            ShowError(ex.UserMessage, "Tus archivos actuales no se sobrescribieron. " + (ex.Suggestion ?? string.Empty));
            ProgressStatusText.Text = "Error de red durante la descarga.";
            ProgressStatsText.Text = string.Empty;
        }
        catch (Exception ex)
        {
            SetBadge("Error", "#F87171", "#2A1219", "#7F1D1D");
            ShowError(
                $"No se pudo completar la actualización: {ex.Message}",
                "Se conservaron/restauraron los archivos anteriores y tus partidas están a salvo.");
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
        }
        else
        {
            ProgressPercentText.Text = "—";
        }

        if (!string.IsNullOrWhiteSpace(report.CurrentFile))
        {
            ProgressDetailText.Text = report.CurrentFile;
        }

        ProgressStatsText.Text = report.Phase switch
        {
            UpdatePhase.Downloading or UpdatePhase.Verifying when report.TotalBytes > 0 =>
                $"{report.FilesCompleted}/{report.TotalFiles} · {FormatHelper.FormatBytes(report.BytesDownloaded)} / {FormatHelper.FormatBytes(report.TotalBytes)} · {FormatHelper.FormatSpeed(report.SpeedBytesPerSecond)}",
            UpdatePhase.ComparingFiles or UpdatePhase.Verifying or UpdatePhase.Applying when report.TotalFiles > 0 =>
                $"{report.FilesCompleted} / {report.TotalFiles} archivos",
            _ => string.Empty
        };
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
    }

    private void EndOperation()
    {
        _isBusy = false;
        _activeCts?.Dispose();
        _activeCts = null;
        CheckButton.Content = "Buscar actualizaciones";
        CheckButton.IsEnabled = true;
        RetryButton.IsEnabled = true;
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

    private static SolidColorBrush BrushFromHex(string hex) =>
        new((Color)ColorConverter.ConvertFromString(hex));
}
