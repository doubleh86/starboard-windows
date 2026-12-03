using Starboard.Modules.Preferences.Contracts;
using Starboard.SharedKernel.Diagnostics;

namespace Starboard.Windows.Composition;

internal sealed record WindowModeApplication(Func<WindowedPlacement?> CapturePlacement,
                                             Action<WindowDisplayMode, WindowedPlacement?> Apply,
                                             Action<WindowDisplayMode> UpdateTray,
                                             Action<WindowDisplayMode, WindowedPlacement?>? Restore = null);

internal sealed partial class SettingsApplicationService
{
    private readonly WindowModeApplication? windowMode;
    private bool windowModeRecoveryRequired;
    private bool isStopping;

    internal ISettingsEditorSaveHandler CreateEditorSaveHandler(WindowDisplayMode initialMode)
    {
        return new EditorSaveHandler(this, initialMode);
    }

    internal async Task<PreferenceApplyResult?> ApplyWindowModeAsync(WindowDisplayMode mode,
                                                                     CancellationToken cancellationToken,
                                                                     Func<bool>? canApply = null)
    {
        EnsureAcceptingChanges();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                                                                                 disposalCancellation.Token);
        await applyLock.WaitAsync(cancellation.Token);
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if (canApply?.Invoke() == false ||
                (mode == effectiveSettings.WindowDisplayMode && mode == persistedSettings.WindowDisplayMode &&
                 windowModeRecoveryRequired == false))
            {
                return null;
            }

            if (Enum.IsDefined(mode) == false)
            {
                throw new ArgumentOutOfRangeException(nameof(mode));
            }

            var requested = persistedSettings with { WindowDisplayMode = mode };
            var request = new PreferenceApplyRequest(persistedSettings, requested);
            var failures = new List<PreferenceApplyFailure>();
            var previous = effectiveSettings;
            if (await TryCommitWindowSettingsAsync(requested, failures, cancellation.Token) == false)
            {
                return CompleteFailure(request, failures);
            }

            effectiveSettings = previous with
            {
                WindowDisplayMode = persistedSettings.WindowDisplayMode,
                WindowedPlacement = persistedSettings.WindowedPlacement,
            };
            return Complete(request, PreferenceApplyStatus.Applied, effectiveSettings, failures);
        }
        finally
        {
            applyLock.Release();
        }
    }

    internal async Task SaveWindowedPlacementAsync(CancellationToken cancellationToken)
    {
        EnsureAcceptingChanges();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                                                                                 disposalCancellation.Token);
        await applyLock.WaitAsync(cancellation.Token);
        try
        {
            await SaveWindowedPlacementCoreAsync(cancellation.Token);
        }
        finally
        {
            applyLock.Release();
        }
    }

    internal async Task StopWindowChangesAsync()
    {
        isStopping = true;
        disposalCancellation.Cancel();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await DrainWindowChangesAsync(deadline.Token).WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested == true)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Host", "StopWindowChanges",
                                "The window settings shutdown deadline elapsed.");
        }
    }

    private async Task DrainWindowChangesAsync(CancellationToken cancellationToken)
    {
        await applyLock.WaitAsync(cancellationToken);
        try
        {
            await SaveWindowedPlacementCoreAsync(cancellationToken);
        }
        finally
        {
            applyLock.Release();
        }
    }

    private void EnsureAcceptingChanges()
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        if (isStopping == true)
        {
            throw new OperationCanceledException("Window settings are no longer accepting changes.");
        }
    }

    private async Task SaveWindowedPlacementCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (effectiveSettings.WindowDisplayMode != WindowDisplayMode.Windowed ||
            persistedSettings.WindowDisplayMode != WindowDisplayMode.Windowed || windowModeRecoveryRequired == true)
        {
            return;
        }

        try
        {
            var placement = windowMode?.CapturePlacement();
            if (placement is not null && placement != persistedSettings.WindowedPlacement)
            {
                var requested = persistedSettings with { WindowedPlacement = placement };
                await persistSettingsAsync(requested, cancellationToken);
                persistedSettings = requested;
                effectiveSettings = effectiveSettings with { WindowedPlacement = placement };
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Host", "SaveWindowedPlacement",
                                "The latest normal window placement could not be saved.", exception);
        }
    }

    private async Task<bool> TryCommitWindowSettingsAsync(AppSettings requested, List<PreferenceApplyFailure> failures,
                                                          CancellationToken cancellationToken)
    {
        var previousMode = effectiveSettings.WindowDisplayMode;
        var previousPlacement = persistedSettings.WindowedPlacement;
        var needsFrame = windowMode is not null &&
            (requested.WindowDisplayMode != previousMode || windowModeRecoveryRequired == true);
        var attemptedFrame = false;
        var step = PreferenceApplyStep.DesktopSettings;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (previousMode == WindowDisplayMode.Windowed && windowModeRecoveryRequired == false)
            {
                previousPlacement = windowMode?.CapturePlacement() ?? previousPlacement;
            }

            var placement = previousPlacement;
            if (needsFrame == true)
            {
                attemptedFrame = true;
                windowMode!.Apply(requested.WindowDisplayMode, placement);
                if (requested.WindowDisplayMode == WindowDisplayMode.Windowed)
                {
                    placement = windowMode.CapturePlacement() ?? placement;
                }
            }

            step = PreferenceApplyStep.Persistence;
            requested = requested with { WindowedPlacement = placement };
            await persistSettingsAsync(requested, cancellationToken);
        }
        catch (Exception exception)
        {
            failures.Add(CreateFailure(step, PreferenceApplyFailureStage.Apply, exception.Message));
            if (attemptedFrame == true)
            {
                windowModeRecoveryRequired = true;
                if (isStopping == false && isDisposed == false)
                {
                    try
                    {
                        var restore = windowMode!.Restore ?? windowMode.Apply;
                        restore(previousMode, previousPlacement);
                        windowModeRecoveryRequired = false;
                    }
                    catch (Exception rollbackException)
                    {
                        failures.Add(CreateFailure(PreferenceApplyStep.DesktopSettings,
                                                   PreferenceApplyFailureStage.Rollback, rollbackException.Message));
                    }
                }
            }

            return false;
        }

        persistedSettings = requested;
        effectiveSettings = requested;
        windowModeRecoveryRequired = false;
        if (needsFrame == true && isStopping == false && isDisposed == false)
        {
            windowMode!.UpdateTray(requested.WindowDisplayMode);
        }

        return true;
    }

    private sealed class EditorSaveHandler(SettingsApplicationService service, WindowDisplayMode initialMode)
        : ISettingsEditorSaveHandler
    {
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            return service.SaveEditorAsync(settings, initialMode, cancellationToken);
        }
    }
}
