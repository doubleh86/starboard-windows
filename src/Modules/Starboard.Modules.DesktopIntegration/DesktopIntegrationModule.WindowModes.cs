using Starboard.Modules.DesktopIntegration.Contracts;
using Starboard.Modules.DesktopIntegration.Domain;
using Starboard.Modules.DesktopIntegration.Infrastructure;
using Starboard.SharedKernel.Diagnostics;

namespace Starboard.Modules.DesktopIntegration;

public sealed partial class DesktopIntegrationModule
{
    private WindowDisplayMode _windowDisplayMode;
    private WindowedPlacement? _windowedPlacement;
    private bool _isApplyingWindowMode;
    private bool _windowModeNeedsRecovery;

    public WindowDisplayMode CurrentWindowDisplayMode
    {
        get
        {
            lock (stateLock)
            {
                return _windowDisplayMode;
            }
        }
    }

    public event EventHandler<WindowDisplayMode>? WindowDisplayModeRequested;

    public event EventHandler? WindowedMaximizeToggleRequested;

    /// <summary>Normalizes the visible HWND after a hidden Windowed state or an explicit restore.</summary>
    public void RestoreNormalStateWithoutActivation()
    {
        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);
            EnsurePanelIsAttached();
            if (WindowPlacementService.RestoreNormalStateWithoutActivation(windowHandle) == false ||
                _windowDisplayMode == WindowDisplayMode.Windowed || IsWindowPolicySuspended() == true)
            {
                return;
            }

            lastDecision = null;
        }

        Reconcile();
    }

    /// <summary>Maximizes the visible normal frame without requesting foreground activation.</summary>
    public void MaximizeWindowedWithoutActivation()
    {
        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);
            EnsurePanelIsAttached();
            if (_windowDisplayMode != WindowDisplayMode.Windowed && _isApplyingWindowMode == false)
            {
                throw new InvalidOperationException("The normal window frame is not active.");
            }

            WindowPlacementService.MaximizeWithoutActivation(windowHandle);
        }
    }

    /// <summary>
    /// Applies a display mode on the attached window's UI thread, without changing the tray's committed selection.
    /// The host prepares its chrome and normal state in <paramref name="applyFrame" /> using the resolved
    /// minimum size (null for Docked), then owns the requested
    /// Windowed maximize state and any hidden or minimized state mapping. Neither callback may activate the window.
    /// If a step throws, the host must reapply the previous mode and frame; background Docked policy stays suspended
    /// until an apply succeeds. Reapplying the current mode is supported for recovery.
    /// </summary>
    public void ApplyWindowDisplayMode(WindowDisplayMode mode, WindowedPlacement? placement,
                                       Action<WindowedMinimumSize?> applyFrame,
                                       Action<bool> applyWindowedRestoreState)
    {
        if (Enum.IsDefined(mode) == false)
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        ArgumentNullException.ThrowIfNull(applyFrame);
        ArgumentNullException.ThrowIfNull(applyWindowedRestoreState);

        bool? requestedVisibility;
        bool checkLayout;
        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);
            EnsurePanelIsAttached();
            if (_isApplyingWindowMode == true)
            {
                throw new InvalidOperationException("A window display mode is already being applied.");
            }

            var previousMode = _windowDisplayMode;
            var previousPlacement = _windowedPlacement;
            _isApplyingWindowMode = true;
            _windowModeNeedsRecovery = true;
            layoutRecoveryRevision++;
            CancelDockedResizePreview();

            try
            {
                if (previousMode == WindowDisplayMode.Windowed && mode == WindowDisplayMode.Docked)
                {
                    ObserveWindowedPlacement();
                }

                var normalPlacement = mode == WindowDisplayMode.Windowed
                    ? ResolveWindowedPlacement(placement ?? _windowedPlacement, runtime.CaptureWindowedMonitors(windowHandle))
                    : null;

                applyFrame(normalPlacement?.MinimumSize);
                runtime.ConfigureWindowDisplayMode(windowHandle, mode);
                if (normalPlacement is not null)
                {
                    runtime.PlaceWindowedWithoutActivation(windowHandle, normalPlacement.Bounds);
                    _windowedPlacement = WindowedPlacementCalculator.Capture(normalPlacement.Bounds, normalPlacement.Monitor,
                                                                             normalPlacement.IsMaximized);
                    applyWindowedRestoreState(normalPlacement.IsMaximized);
                }

                _windowDisplayMode = mode;
                ApplyWindowCaptionTheme();
                _windowModeNeedsRecovery = false;
                lastRequestedVisibility = null;
            }
            catch
            {
                _windowedPlacement = previousPlacement;
                throw;
            }
            finally
            {
                _isApplyingWindowMode = false;
            }

            try
            {
                ReconcileLocked(true, out requestedVisibility, out checkLayout);
            }
            catch
            {
                _windowDisplayMode = previousMode;
                _windowedPlacement = previousPlacement;
                _windowModeNeedsRecovery = true;
                throw;
            }
        }

        PublishPanelReconciliation(requestedVisibility, checkLayout);
    }

    /// <summary>Samples settled normal bounds, retaining them while hidden, minimized, or maximized.</summary>
    public WindowedPlacement? CaptureWindowedPlacement()
    {
        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);
            if (_windowDisplayMode != WindowDisplayMode.Windowed || IsWindowPolicySuspended() == true)
            {
                return null;
            }

            ObserveWindowedPlacement();
            return _windowedPlacement;
        }
    }

    /// <summary>
    /// Recovers a normal Windowed frame only when it is wholly off-screen. Call on the UI thread after Windows
    /// has settled a display change or restored the window. Hidden, minimized, and maximized windows are not moved.
    /// </summary>
    public bool RestoreWindowedBoundsIfOffscreen()
    {
        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);
            if (_windowDisplayMode != WindowDisplayMode.Windowed || IsWindowPolicySuspended() == true ||
                state.UserVisibility != PanelUserVisibility.Visible ||
                runtime.CaptureWindowedWindow(windowHandle).NormalBounds is not PixelRect bounds || bounds.IsEmpty == true)
            {
                return false;
            }

            var monitors = runtime.CaptureWindowedMonitors(windowHandle);
            if (WindowedPlacementCalculator.IsOnScreen(bounds, monitors) == true)
            {
                return false;
            }

            var restored = ResolveWindowedPlacement(_windowedPlacement, monitors);
            runtime.PlaceWindowedWithoutActivation(windowHandle, restored.Bounds);
            _windowedPlacement = WindowedPlacementCalculator.Capture(restored.Bounds, restored.Monitor, false);
            return true;
        }
    }

    /// <summary>Updates the tray check only after the host commits the applied mode.</summary>
    public void SetTrayWindowDisplayMode(WindowDisplayMode mode)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        if (Enum.IsDefined(mode) == false)
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        runtime.SetTrayWindowDisplayMode(mode);
    }

    private bool IsWindowPolicySuspended()
    {
        return _isApplyingWindowMode == true || _windowModeNeedsRecovery == true;
    }

    private bool RequestWindowedDisplayRecovery()
    {
        long revision;
        lock (stateLock)
        {
            if (_windowDisplayMode != WindowDisplayMode.Windowed || IsWindowPolicySuspended() == true)
            {
                return false;
            }

            revision = layoutRecoveryRevision;
        }

        if (_reconciliationContext is not null)
        {
            _reconciliationContext.Post(_ => ReconcileWindowedDisplay(revision), null);
        }
        else
        {
            ReconcileWindowedDisplay(revision);
        }

        return true;
    }

    private void ReconcileWindowedDisplay(long revision)
    {
        lock (stateLock)
        {
            if (isDisposed == true || layoutRecoveryRevision != revision ||
                _windowDisplayMode != WindowDisplayMode.Windowed || IsWindowPolicySuspended() == true)
            {
                return;
            }

            try
            {
                RestoreWindowedBoundsIfOffscreen();
            }
            catch (Exception exception) when (IsRecoverablePlatformFailure(exception) == true)
            {
                diagnosticLog.Write(DiagnosticLevel.Warning, "DesktopIntegration", "RecoverWindowedDisplay",
                                    "The normal window could not be recovered after displays changed.", exception);
            }
        }

        Reconcile();
    }

    private ResolvedWindowedPlacement ResolveWindowedPlacement(WindowedPlacement? placement,
                                                               IReadOnlyList<WindowedMonitor> monitors)
    {
        return WindowedPlacementCalculator.Resolve(placement, monitors, lastGeometry?.Monitor.Handle ?? 0,
                                                   lastGeometry?.MonitorDeviceName);
    }

    private void ObserveWindowedPlacement()
    {
        var window = runtime.CaptureWindowedWindow(windowHandle);
        if (window.IsMaximized == true && _windowedPlacement is not null)
        {
            _windowedPlacement = _windowedPlacement with { IsMaximized = true };
        }

        if (window.NormalBounds is not PixelRect bounds || window.Dpi.X == 0 || window.Dpi.Y == 0)
        {
            return;
        }

        var monitors = runtime.CaptureWindowedMonitors(windowHandle);
        var monitor = monitors.FirstOrDefault(candidate => candidate.Handle == window.MonitorHandle);
        if (monitor is not null && string.IsNullOrWhiteSpace(monitor.DeviceName) == false &&
            WindowedPlacementCalculator.IsOnScreen(bounds, [monitor]) == true)
        {
            _windowedPlacement = WindowedPlacementCalculator.Capture(bounds, monitor with { Dpi = window.Dpi }, false);
        }
    }

    private void CancelDockedResizePreview()
    {
        if (hasResizePreview == true)
        {
            options = options with { CollapsedHeightDip = resizeLastSavedHeightDip };
            state = state with { LastSafeCollapsedBounds = null };
        }

        ClearResizeSession();
    }

    private void HandleTrayWindowDisplayModeRequested(object? sender, WindowDisplayMode mode)
    {
        _ = sender;
        WindowDisplayModeRequested?.Invoke(this, mode);
    }
}
