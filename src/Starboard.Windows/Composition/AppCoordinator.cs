using System.Windows;
using Starboard.Modules.DesktopIntegration;
using Starboard.Modules.DesktopIntegration.Contracts;
using Starboard.Modules.Preferences;
using Starboard.Modules.Preferences.Contracts;
using Starboard.Modules.Terminal;
using Starboard.Modules.Terminal.Contracts;
using Starboard.SharedKernel.Diagnostics;
using Starboard.Windows.Infrastructure;
using Starboard.Windows.Shell;
using Application = System.Windows.Application;

namespace Starboard.Windows.Composition;

internal sealed partial class AppCoordinator : IDisposable
{
    private readonly FileDiagnosticLog diagnosticLog;
    private readonly PreferencesModule preferencesModule;
    private readonly DesktopIntegrationModule desktopIntegrationModule;
    private readonly TerminalModule terminalModule;
    private readonly CommandCompletionNotificationCoordinator commandCompletionNotificationCoordinator;
    private readonly ApplicationShutdownSequence applicationShutdownSequence;
    private readonly CancellationTokenSource lifetimeCancellation = new();

    private MainWindow? mainWindow;
    private SettingsApplicationService? settingsApplicationService;
    private SettingsWindowController? settingsWindowController;
    private Task? shutdownTask;
    private bool isDisposed;

    internal AppCoordinator()
    {
        diagnosticLog = new FileDiagnosticLog();
        preferencesModule = new PreferencesModule(diagnosticLog);
        desktopIntegrationModule = new DesktopIntegrationModule(diagnosticLog, ApplyPanelOpacity);
        terminalModule = new TerminalModule(diagnosticLog, ApplyCollapsedHeightChangeAsync);
        commandCompletionNotificationCoordinator = new CommandCompletionNotificationCoordinator(
            terminalModule.IsCurrentSession,
            desktopIntegrationModule.SetCommandCompletionNotificationSettings,
            desktopIntegrationModule.NotifyCommandCompletion);
        terminalModule.CommandCompleted += HandleCommandCompleted;
        terminalModule.PanelResizeRequested += HandlePanelResizeRequested;
        if (terminalModule.Surface is ITerminalPanelPresentation presentation)
        {
            presentation.DockRequested += HandleTerminalDockRequested;
        }

        terminalModule.ExitRequested += HandleExitRequested;
        desktopIntegrationModule.PanelVisibilityToggleRequested += HandlePanelVisibilityToggleRequested;
        desktopIntegrationModule.PanelActivationToggleRequested += HandlePanelActivationToggleRequested;
        desktopIntegrationModule.PanelSummonRequested += HandlePanelSummonRequested;
        desktopIntegrationModule.PanelPresentationRequested += HandlePanelPresentationRequested;
        desktopIntegrationModule.PanelCollapsedHeightChangeRequested += HandlePanelCollapsedHeightChangeRequested;
        desktopIntegrationModule.SettingsRequested += HandleSettingsRequested;
        desktopIntegrationModule.ExitRequested += HandleTrayExitRequested;
        desktopIntegrationModule.WindowDisplayModeRequested += HandleWindowDisplayModeRequested;
        desktopIntegrationModule.WindowedMaximizeToggleRequested += HandleWindowedMaximizeToggleRequested;
        applicationShutdownSequence = new ApplicationShutdownSequence(ShutdownAsync, ShutdownApplication,
                                                                      ObserveShutdownFailure);
    }

    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        var smokeResult = PortableReleaseSmokeCheck.TryRun(Environment.GetCommandLineArgs(), ProductBuildInfo.Current,
                                                           AppContext.BaseDirectory);
        if (smokeResult is not null)
        {
            await RequestApplicationShutdownAsync(smokeResult.ExitCode);

            return;
        }

        var loadResult = await preferencesModule.LoadAsync(cancellationToken);
        var settings = loadResult.Settings;

        mainWindow = new MainWindow
        {
            Height = settings.CollapsedHeightDip,
            Opacity = settings.Opacity,
        };
        mainWindow.PanelLayoutCheckReady += HandlePanelLayoutCheckReady;
        mainWindow.WindowedClientSynchronized += HandleWindowedClientSynchronized;
        mainWindow.WindowedClientSynchronizationRequested += HandleWindowedClientSynchronizationRequested;
        mainWindow.HideToTrayRequested += HandleHideToTrayRequested;
        mainWindow.StateChanged += HandleWindowStateChanged;
        mainWindow.LocationChanged += HandleWindowLocationChanged;
        mainWindow.SizeChanged += HandleWindowSizeChanged;
        ApplyHostAppearance(settings);
        mainWindow.Show();

        var windowHandle = mainWindow.AttachDesktopIntegration(desktopIntegrationModule);
        desktopIntegrationModule.Attach(windowHandle, new PanelOptions(settings.CollapsedHeightDip));
        var startupMode = RestoreStartupWindowMode(settings);

        var terminalOptions = SettingsApplicationService.ToTerminalOptions(settings);
        diagnosticLog.Write(DiagnosticLevel.Information, "Host",
                            terminalOptions.RestoreWorkspaceOnLaunch ? "Startup.RestoreEnabled" : "Startup.RestoreDisabled", "");
        mainWindow.SetTerminalContent(terminalModule.Surface);
        await terminalModule.StartAsync(terminalOptions, cancellationToken);
        if (isDisposed == true)
        {
            return;
        }

        var desktopResult = desktopIntegrationModule.ApplySettings(SettingsApplicationService.ToDesktopSettings(settings));
        var effectiveSettings = SettingsApplicationService.WithDesktopSettings(
            settings with { WindowDisplayMode = startupMode }, desktopResult.EffectiveSettings);
        ApplyHostSettings(effectiveSettings);

        settingsApplicationService = new SettingsApplicationService(preferencesModule, terminalModule,
                                                                    desktopIntegrationModule, settings,
                                                                    effectiveSettings, ApplyHostSettings,
                                                                    diagnosticLog, new WindowModeApplication(
                                                                        CaptureWindowedPlacement,
                                                                        ApplyRequestedWindowDisplayMode, UpdateTrayWindowMode,
                                                                        RestorePreviousWindowDisplayMode));
        settingsWindowController = new SettingsWindowController(CreateSettingsWindow);

        if (desktopResult.Status != DesktopSettingsApplyStatus.Applied)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Host", "ApplyStartupSettings",
                                "Saved desktop settings could not be fully applied during startup.");
        }

        if (loadResult.RecoveryMessage is not null)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Host", "SettingsRecovery", loadResult.RecoveryMessage);
        }
    }

    internal Task ShutdownAsync()
    {
        shutdownTask ??= ShutdownCoreAsync();

        return shutdownTask;
    }

    internal Task RequestApplicationShutdownAsync(int exitCode = 0)
    {
        return applicationShutdownSequence.RequestAsync(exitCode);
    }

    public void Dispose()
    {
        var completedShutdown = shutdownTask;
        if (completedShutdown is null || completedShutdown.IsCompleted == false)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Host", "Dispose",
                                "Synchronous disposal skipped an incomplete application shutdown.");
            return;
        }

        GC.SuppressFinalize(this);
    }

    private async Task ShutdownCoreAsync()
    {
        if (isDisposed == true)
        {
            return;
        }

        isDisposed = true;
        if (mainWindow is not null)
        {
            mainWindow.PanelLayoutCheckReady -= HandlePanelLayoutCheckReady;
            mainWindow.WindowedClientSynchronized -= HandleWindowedClientSynchronized;
            mainWindow.WindowedClientSynchronizationRequested -= HandleWindowedClientSynchronizationRequested;
            mainWindow.HideToTrayRequested -= HandleHideToTrayRequested;
            mainWindow.StateChanged -= HandleWindowStateChanged;
            mainWindow.LocationChanged -= HandleWindowLocationChanged;
            mainWindow.SizeChanged -= HandleWindowSizeChanged;
            mainWindow.StopPanelLayoutRecovery();
        }

        placementSaveTimer?.Stop();
        var windowChanges = settingsApplicationService?.StopWindowChangesAsync() ?? Task.CompletedTask;
        lifetimeCancellation.Cancel();
        terminalModule.CommandCompleted -= HandleCommandCompleted;
        terminalModule.PanelResizeRequested -= HandlePanelResizeRequested;
        if (terminalModule.Surface is ITerminalPanelPresentation presentation)
        {
            presentation.DockRequested -= HandleTerminalDockRequested;
        }

        terminalModule.ExitRequested -= HandleExitRequested;
        commandCompletionNotificationCoordinator.Stop();
        desktopIntegrationModule.PanelVisibilityToggleRequested -= HandlePanelVisibilityToggleRequested;
        desktopIntegrationModule.PanelActivationToggleRequested -= HandlePanelActivationToggleRequested;
        desktopIntegrationModule.PanelSummonRequested -= HandlePanelSummonRequested;
        desktopIntegrationModule.PanelPresentationRequested -= HandlePanelPresentationRequested;
        desktopIntegrationModule.PanelCollapsedHeightChangeRequested -= HandlePanelCollapsedHeightChangeRequested;
        desktopIntegrationModule.SettingsRequested -= HandleSettingsRequested;
        desktopIntegrationModule.ExitRequested -= HandleTrayExitRequested;
        desktopIntegrationModule.WindowDisplayModeRequested -= HandleWindowDisplayModeRequested;
        desktopIntegrationModule.WindowedMaximizeToggleRequested -= HandleWindowedMaximizeToggleRequested;
        settingsWindowController?.Dispose();
        var workspaceResult = await terminalModule.ShutdownAsync();
        await windowChanges;
        LogWorkspaceShutdownResult(workspaceResult);
        settingsApplicationService?.Dispose();
        mainWindow?.CloseForShutdown();
        desktopIntegrationModule.Dispose();
        lifetimeCancellation.Dispose();
    }

    private void LogWorkspaceShutdownResult(TerminalWorkspacePersistenceResult result)
    {
        var level = result.Status == TerminalWorkspacePersistenceStatus.Failed
            ? DiagnosticLevel.Warning
            : DiagnosticLevel.Information;
        var message = result.Status switch
        {
            TerminalWorkspacePersistenceStatus.Succeeded => "The latest terminal workspace was flushed during shutdown.",
            TerminalWorkspacePersistenceStatus.Failed =>
                result.FailureDetail ?? "The latest terminal workspace could not be flushed during shutdown.",
            TerminalWorkspacePersistenceStatus.Skipped =>
                result.FailureDetail ?? "Terminal workspace flush was not required during shutdown.",
            _ => throw new ArgumentOutOfRangeException(nameof(result)),
        };
        diagnosticLog.Write(level, "Host", result.Operation.ToString(), message);
    }

    private void HandlePanelVisibilityToggleRequested(object? sender, EventArgs eventArguments)
    {
        _ = sender;
        _ = eventArguments;

        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        if (application.Dispatcher.CheckAccess() == false)
        {
            application.Dispatcher.Invoke(TogglePanelVisibilityFromTray);
            return;
        }

        TogglePanelVisibilityFromTray();
    }

    private void HandleCommandCompleted(object? sender, TerminalCommandCompletedEventArgs eventArguments)
    {
        _ = sender;
        commandCompletionNotificationCoordinator.HandleCompletion(eventArguments.Completion);
    }

    private void HandlePanelActivationToggleRequested(object? sender, EventArgs eventArguments)
    {
        _ = sender;
        _ = eventArguments;

        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        if (application.Dispatcher.CheckAccess() == false)
        {
            application.Dispatcher.Invoke(TogglePanelActivation);
            return;
        }

        TogglePanelActivation();
    }

    private void HandlePanelSummonRequested(object? sender, EventArgs eventArguments)
    {
        _ = sender;
        _ = eventArguments;

        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        if (application.Dispatcher.CheckAccess() == false)
        {
            application.Dispatcher.Invoke(ShowAndActivatePanel);
            return;
        }

        ShowAndActivatePanel();
    }

    private void HandlePanelPresentationRequested(bool isVisible)
    {
        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        if (application.Dispatcher.CheckAccess() == false)
        {
            application.Dispatcher.Invoke(() => ApplyPanelPresentation(isVisible));
            return;
        }

        ApplyPanelPresentation(isVisible);
    }

    private void HandlePanelCollapsedHeightChangeRequested(
        object? sender, PanelCollapsedHeightChangeEventArgs eventArguments)
    {
        _ = sender;
        var phase = eventArguments.Phase switch
        {
            PanelCollapsedHeightChangePhase.Preview => TerminalCollapsedHeightChangePhase.Preview,
            PanelCollapsedHeightChangePhase.Commit => TerminalCollapsedHeightChangePhase.Commit,
            _ => throw new ArgumentOutOfRangeException(nameof(eventArguments)),
        };
        var request = new TerminalCollapsedHeightChangeRequest(
            new TerminalCollapsedHeightChangeRequestId(eventArguments.RequestId), phase,
            eventArguments.RequestedHeightDip, eventArguments.LastSavedHeightDip);
        _ = ProcessPanelCollapsedHeightChangeAsync(request);
    }

    private async Task ProcessPanelCollapsedHeightChangeAsync(TerminalCollapsedHeightChangeRequest request)
    {
        try
        {
            _ = await terminalModule.RequestCollapsedHeightChangeAsync(request, lifetimeCancellation.Token);
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested == true)
        {
            return;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            if (isDisposed == false)
            {
                diagnosticLog.Write(DiagnosticLevel.Warning, "Host", "ChangeCollapsedHeight",
                                    "The panel height request could not be completed.", exception);
            }
        }
    }

    private ValueTask<TerminalCollapsedHeightChangeResult> ApplyCollapsedHeightChangeAsync(
        TerminalCollapsedHeightChangeRequest request, CancellationToken cancellationToken)
    {
        var applicationService = settingsApplicationService;
        if (applicationService is null || isDisposed == true)
        {
            return ValueTask.FromResult(new TerminalCollapsedHeightChangeResult(
                request.RequestId, TerminalCollapsedHeightChangeStatus.Failed, request.LastSavedHeightDip,
                "패널 높이 저장 기능을 사용할 수 없습니다."));
        }

        return applicationService.ApplyCollapsedHeightChangeAsync(request, cancellationToken);
    }

    private void HandlePanelResizeRequested(object? sender, EventArgs eventArguments)
    {
        _ = sender;
        _ = eventArguments;
        _ = desktopIntegrationModule.BeginCollapsedPanelResize();
    }

    private void HandlePanelLayoutCheckReady(long revision)
    {
        if (isDisposed == false)
        {
            terminalModule.RequestLayoutCheck(new TerminalLayoutCheckRequest(revision));
        }
    }

    private void HandleExitRequested(object? sender, EventArgs eventArguments)
    {
        _ = sender;
        _ = eventArguments;

        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        if (application.Dispatcher.CheckAccess() == false)
        {
            _ = application.Dispatcher.BeginInvoke(BeginApplicationShutdown);
            return;
        }

        BeginApplicationShutdown();
    }

    private async void BeginApplicationShutdown()
    {
        try
        {
            await RequestApplicationShutdownAsync();
        }
        catch (Exception exception)
        {
            ObserveShutdownFailure(exception);
            ShutdownApplication(1);
        }
    }

    private void ShutdownApplication(int exitCode)
    {
        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        if (application.Dispatcher.HasShutdownStarted == true || application.Dispatcher.HasShutdownFinished == true)
        {
            return;
        }

        if (application.Dispatcher.CheckAccess() == false)
        {
            application.Dispatcher.Invoke(() => application.Shutdown(exitCode));
            return;
        }

        application.Shutdown(exitCode);
    }

    private void ObserveShutdownFailure(Exception exception)
    {
        diagnosticLog.Write(DiagnosticLevel.Error, "Host", "Shutdown",
                            "Application cleanup failed before WPF shutdown.", exception);
    }

    private void HandleSettingsRequested(object? sender, EventArgs eventArguments)
    {
        _ = sender;
        _ = eventArguments;

        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        if (application.Dispatcher.CheckAccess() == false)
        {
            application.Dispatcher.Invoke(OpenSettingsOnExplicitRequest);
            return;
        }

        OpenSettingsOnExplicitRequest();
    }

    private void TogglePanelActivation()
    {
        if (mainWindow is null || isDisposed == true)
        {
            return;
        }

        if (mainWindow.IsPresented == true && (mainWindow.IsWindowed == true || mainWindow.IsActive == true))
        {
            HidePanel();
            return;
        }

        ShowAndActivatePanel();
    }

    private void TogglePanelVisibilityFromTray()
    {
        if (mainWindow is null || isDisposed == true)
        {
            return;
        }

        if (mainWindow.IsWindowed == true)
        {
            TogglePanelActivation();
            return;
        }

        var isVisible = desktopIntegrationModule.TogglePanelVisibility();
        visibilityRequestRevision++;
        if (isVisible == true)
        {
            desktopIntegrationModule.ActivatePanel();
        }
    }

    private void HidePanel()
    {
        if (mainWindow is null || isDisposed == true)
        {
            return;
        }

        visibilityRequestRevision++;
        desktopIntegrationModule.SetPanelVisible(false);
    }

    private void ShowAndActivatePanel()
    {
        if (mainWindow is null || isDisposed == true)
        {
            return;
        }

        visibilityRequestRevision++;
        desktopIntegrationModule.SetPanelVisible(true);
        if (mainWindow.IsWindowed == true)
        {
            mainWindow.RestoreWindowedOnExplicitRequest();
        }
        else
        {
            desktopIntegrationModule.ActivatePanel();
        }
    }

    private void ApplyPanelPresentation(bool shouldShow)
    {
        if (mainWindow is null || isDisposed == true)
        {
            return;
        }

        if (shouldShow == true)
        {
            if (mainWindow.IsVisible == false)
            {
                mainWindow.ShowPanelWithoutActivation();
                RecoverOffscreenWindowedBounds();
            }

        }
        else if (mainWindow.IsVisible == true)
        {
            mainWindow.HideWithoutLosingWindowedRestoreState();
        }

        var isVisible = mainWindow.IsPresented;
        terminalModule.NotifyPanelVisibilityChanged(isVisible);
        mainWindow.QueueWindowedClientSynchronization();
    }

    private SettingsWindow CreateSettingsWindow()
    {
        var applicationService = settingsApplicationService
            ?? throw new InvalidOperationException("Settings application is unavailable before startup completes.");
        var initialSettings = applicationService.PersistedSettings with
        {
            WindowDisplayMode = applicationService.EffectiveSettings.WindowDisplayMode,
        };
        var session = PreferencesModule.CreateSettingsEditor(
            initialSettings, applicationService.CreateEditorSaveHandler(initialSettings.WindowDisplayMode));

        return new SettingsWindow(session, applicationService, ProductBuildInfo.Current);
    }

    private void OpenSettingsOnExplicitRequest()
    {
        settingsWindowController?.OpenOnExplicitUserRequest();
    }

    private void ApplyHostAppearance(AppSettings settings)
    {
        var window = mainWindow
            ?? throw new InvalidOperationException("The main window is unavailable.");
        window.ApplyAppearance(settings, PreferencesModule.GetTheme(settings.Theme));
    }

    private void ApplyHostSettings(AppSettings settings)
    {
        ApplyHostAppearance(settings);
        commandCompletionNotificationCoordinator.ApplySettings(settings.CommandCompletionNotificationsEnabled);
    }

    private void ApplyPanelOpacity(double opacity)
    {
        var window = mainWindow
            ?? throw new InvalidOperationException("The main window is unavailable.");
        window.Dispatcher.VerifyAccess();
        window.Opacity = opacity;
    }
}
