using System.Windows;
using System.Windows.Threading;
using Starboard.Modules.DesktopIntegration.Contracts;
using Starboard.Modules.Preferences.Contracts;
using Starboard.Modules.Terminal.Contracts;
using Starboard.SharedKernel.Diagnostics;
using DesktopMode = Starboard.Modules.DesktopIntegration.Contracts.WindowDisplayMode;
using DesktopPlacement = Starboard.Modules.DesktopIntegration.Contracts.WindowedPlacement;
using MessageBox = System.Windows.MessageBox;
using PreferenceMode = Starboard.Modules.Preferences.Contracts.WindowDisplayMode;
using PreferencePlacement = Starboard.Modules.Preferences.Contracts.WindowedPlacement;

namespace Starboard.Windows.Composition;

internal sealed partial class AppCoordinator
{
    private DispatcherTimer? placementSaveTimer;
    private bool isApplyingWindowFrame;
    private bool hasShownHideToTrayNotice;
    private bool isConfirmingExit;
    private long visibilityRequestRevision;
    private long? minimizedTransitionRevision;

    private PreferenceMode RestoreStartupWindowMode(AppSettings settings)
    {
        if (settings.WindowDisplayMode == PreferenceMode.Docked)
        {
            SynchronizeTerminalPanelDisplayMode();
            return PreferenceMode.Docked;
        }

        try
        {
            ApplyWindowDisplayMode(settings.WindowDisplayMode, settings.WindowedPlacement);
            UpdateTrayWindowMode(settings.WindowDisplayMode);
            return settings.WindowDisplayMode;
        }
        catch (Exception exception) when (IsRecoverableWindowModeFailure(exception) == true)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Host", "RestoreWindowDisplayMode",
                                "The saved frame could not be restored. Returning to Docked.", exception);
            ApplyWindowDisplayMode(PreferenceMode.Docked, null);
            UpdateTrayWindowMode(PreferenceMode.Docked);
            return PreferenceMode.Docked;
        }
    }

    private void ApplyWindowDisplayMode(PreferenceMode mode, PreferencePlacement? placement)
    {
        var window = mainWindow ?? throw new InvalidOperationException("The main window is unavailable.");
        isApplyingWindowFrame = true;
        placementSaveTimer?.Stop();
        try
        {
            if (window.IsWindowed == true && window.WindowState == WindowState.Minimized)
            {
                desktopIntegrationModule.SetPanelVisible(false);
            }

            desktopIntegrationModule.ApplyWindowDisplayMode(ToDesktopMode(mode), ToDesktopPlacement(placement),
                                                            window.ApplyWindowFrame,
                                                            window.RestoreWindowedState);
        }
        finally
        {
            isApplyingWindowFrame = false;
            SynchronizeTerminalPanelDisplayMode();

            terminalModule.NotifyPanelVisibilityChanged(window.IsPresented);
            window.QueueWindowedClientSynchronization();
        }
    }

    private void SynchronizeTerminalPanelDisplayMode()
    {
        if (mainWindow is { } window && terminalModule.Surface is ITerminalPanelPresentation presentation)
        {
            presentation.SetDisplayMode(window.IsWindowed == true ? TerminalPanelDisplayMode.Windowed
                                                                  : TerminalPanelDisplayMode.Docked);
        }
    }

    private void ApplyRequestedWindowDisplayMode(PreferenceMode mode, PreferencePlacement? placement)
    {
        minimizedTransitionRevision = mainWindow is { IsWindowed: true, IsVisible: true, WindowState: WindowState.Minimized }
            ? visibilityRequestRevision
            : null;
        ApplyWindowDisplayMode(mode, placement);
    }

    private void RestorePreviousWindowDisplayMode(PreferenceMode mode, PreferencePlacement? placement)
    {
        ApplyWindowDisplayMode(mode, placement);
        if (mode == PreferenceMode.Windowed && minimizedTransitionRevision == visibilityRequestRevision &&
            mainWindow is { IsVisible: false } window)
        {
            window.WindowState = WindowState.Minimized;
            desktopIntegrationModule.SetPanelVisible(true);
        }
    }

    private PreferencePlacement? CaptureWindowedPlacement()
    {
        var placement = desktopIntegrationModule.CaptureWindowedPlacement();
        return placement is null ? null : new PreferencePlacement(
            placement.LeftOffsetDip, placement.TopOffsetDip, placement.WidthDip, placement.HeightDip,
            placement.MonitorDeviceName, placement.CapturedDpi.X, placement.CapturedDpi.Y,
            mainWindow?.ShouldSaveWindowedMaximized ?? placement.IsMaximized);
    }

    private void UpdateTrayWindowMode(PreferenceMode mode)
    {
        try
        {
            desktopIntegrationModule.SetTrayWindowDisplayMode(ToDesktopMode(mode));
        }
        catch (Exception exception) when (IsRecoverableWindowModeFailure(exception) == true)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Host", "UpdateTrayWindowMode",
                                "The committed mode could not be reflected in the tray.", exception);
        }
    }

    private void HandleWindowDisplayModeRequested(object? sender, DesktopMode mode)
    {
        _ = sender;
        DispatchWindowRequest(() => ChangeWindowDisplayMode(mode switch
        {
            DesktopMode.Docked => PreferenceMode.Docked,
            DesktopMode.Windowed => PreferenceMode.Windowed,
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        }));
    }

    private void HandleTerminalDockRequested(object? sender, EventArgs eventArguments)
    {
        DispatchWindowRequest(() =>
        {
            if (CanDockFromTerminal() == true)
            {
                ChangeWindowDisplayMode(PreferenceMode.Docked, CanDockFromTerminal);
            }
        });
    }

    private bool CanDockFromTerminal()
    {
        return isDisposed == false && isApplyingWindowFrame == false && mainWindow is { IsWindowed: true };
    }

    private async void ChangeWindowDisplayMode(PreferenceMode mode, Func<bool>? canApply = null)
    {
        if (settingsApplicationService is not { } service || isDisposed == true)
        {
            return;
        }

        try
        {
            var result = await service.ApplyWindowModeAsync(mode, lifetimeCancellation.Token, canApply);
            if (result?.Succeeded == false && isDisposed == false)
            {
                _ = MessageBox.Show(service.StatusMessage ?? "화면 모드를 변경하지 못했습니다.", "Starboard",
                                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException) when (isDisposed == true)
        {
            return;
        }
    }

    private void HandleHideToTrayRequested(object? sender, EventArgs eventArguments)
    {
        if (isDisposed == true || mainWindow?.IsVisible != true)
        {
            return;
        }

        HidePanel();
        if (hasShownHideToTrayNotice == false)
        {
            hasShownHideToTrayNotice = true;
            _ = MessageBox.Show("Starboard를 트레이로 숨겼습니다. 터미널과 실행 중인 작업은 계속됩니다. " +
                                "다시 열거나 종료하려면 트레이 메뉴를 사용하세요.", "Starboard");
        }
    }

    private void HandleTrayExitRequested(object? sender, EventArgs eventArguments)
    {
        DispatchWindowRequest(ConfirmTrayExit);
    }

    private void ConfirmTrayExit()
    {
        if (isDisposed == true || isConfirmingExit == true)
        {
            return;
        }

        isConfirmingExit = true;
        try
        {
            if (MessageBox.Show("Starboard를 종료하면 열려 있는 터미널 작업도 종료됩니다. 종료할까요?", "Starboard",
                                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            {
                BeginApplicationShutdown();
            }
        }
        finally
        {
            isConfirmingExit = false;
        }
    }

    private void HandleWindowedMaximizeToggleRequested(object? sender, EventArgs eventArguments)
    {
        DispatchWindowRequest(() =>
        {
            if (isDisposed == true || mainWindow is not { IsWindowed: true } window)
            {
                return;
            }

            window.ToggleWindowedMaximization();
            QueueWindowedPlacementSave();
        });
    }

    private void HandleWindowStateChanged(object? sender, EventArgs eventArguments)
    {
        if (isDisposed == true || isApplyingWindowFrame == true || mainWindow is not { IsWindowed: true } window)
        {
            return;
        }

        RecoverOffscreenWindowedBounds();
        terminalModule.NotifyPanelVisibilityChanged(window.IsPresented);
        window.QueueWindowedClientSynchronization();
        QueueWindowedPlacementSave();
    }

    private void RecoverOffscreenWindowedBounds()
    {
        if (mainWindow is not { IsWindowed: true, IsPresented: true, WindowState: WindowState.Normal })
        {
            return;
        }

        try
        {
            desktopIntegrationModule.RestoreWindowedBoundsIfOffscreen();
        }
        catch (Exception exception) when (isApplyingWindowFrame == false && IsRecoverableWindowModeFailure(exception) == true)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Host", "RecoverOffscreenWindowedBounds",
                                "The normal window could not be moved back onto a connected display.", exception);
        }
    }

    private void HandleWindowLocationChanged(object? sender, EventArgs eventArguments)
    {
        QueueWindowedPlacementSave();
    }

    private void HandleWindowSizeChanged(object sender, SizeChangedEventArgs eventArguments)
    {
        if (isApplyingWindowFrame == false && mainWindow is { IsWindowed: true } window)
        {
            window.QueueWindowedClientSynchronization();
        }

        QueueWindowedPlacementSave();
    }

    private void HandleWindowedClientSynchronized()
    {
        if (isDisposed == false && terminalModule.Surface is ITerminalPanelPresentation presentation)
        {
            presentation.SynchronizeClientLayout();
        }
    }

    private void HandleWindowedClientSynchronizationRequested()
    {
        if (isDisposed == false && terminalModule.Surface is ITerminalPanelPresentation presentation)
        {
            presentation.InvalidateClientLayout();
        }
    }

    private void QueueWindowedPlacementSave()
    {
        if (isDisposed == true || isApplyingWindowFrame == true || settingsApplicationService is null ||
            mainWindow is not { IsWindowed: true } window)
        {
            return;
        }

        placementSaveTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background,
                                                   SaveSettledPlacement, window.Dispatcher);
        placementSaveTimer.Stop();
        placementSaveTimer.Start();
    }

    private async void SaveSettledPlacement(object? sender, EventArgs eventArguments)
    {
        placementSaveTimer?.Stop();
        if (isDisposed == true || settingsApplicationService is not { } service)
        {
            return;
        }

        try
        {
            await service.SaveWindowedPlacementAsync(lifetimeCancellation.Token);
        }
        catch (OperationCanceledException) when (isDisposed == true)
        {
            return;
        }
    }

    private void DispatchWindowRequest(Action request)
    {
        if (mainWindow?.Dispatcher is not { } dispatcher || dispatcher.HasShutdownStarted == true)
        {
            return;
        }

        if (dispatcher.CheckAccess() == false)
        {
            _ = dispatcher.BeginInvoke(request);
            return;
        }

        request();
    }

    private static DesktopMode ToDesktopMode(PreferenceMode mode)
    {
        return mode switch
        {
            PreferenceMode.Docked => DesktopMode.Docked,
            PreferenceMode.Windowed => DesktopMode.Windowed,
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
    }

    private static DesktopPlacement? ToDesktopPlacement(PreferencePlacement? placement)
    {
        return placement is null ? null : new DesktopPlacement(
            placement.LeftOffsetDip, placement.TopOffsetDip, placement.WidthDip, placement.HeightDip,
            placement.MonitorDeviceName, new DisplayDpi(placement.DpiX, placement.DpiY), placement.IsMaximized);
    }

    private static bool IsRecoverableWindowModeFailure(Exception exception)
    {
        return exception is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or
            System.Runtime.InteropServices.COMException;
    }
}
