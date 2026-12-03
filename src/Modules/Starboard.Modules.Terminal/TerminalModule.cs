using System.Windows;
using Starboard.Modules.Terminal.Application;
using Starboard.Modules.Terminal.Contracts;
using Starboard.Modules.Terminal.Infrastructure;
using Starboard.Modules.Terminal.Presentation;
using Starboard.SharedKernel.Diagnostics;

namespace Starboard.Modules.Terminal;

public sealed class TerminalModule : IDisposable
{
    private readonly TerminalSessionCoordinator sessionCoordinator;
    private readonly TerminalSavedTabService savedTabService;
    private readonly FileTerminalSavedCommandStore savedCommandStore;
    private readonly TerminalWorkspacePersistence workspacePersistence;
    private readonly TerminalView terminalView;
    private readonly Lock shutdownLock = new();
    private Task<TerminalWorkspacePersistenceResult>? shutdownTask;
    private volatile TerminalWorkspaceSaveStatus? shutdownWorkspaceSaveStatus;
    private volatile bool isCapturingShutdownStatus;
    private bool isDisposed;

    public TerminalModule(IDiagnosticLog diagnosticLog,
                          TerminalCollapsedHeightChangeCallback? collapsedHeightChangeCallback = null)
    {
        sessionCoordinator = new TerminalSessionCoordinator(new ConPtySessionFactory(diagnosticLog), diagnosticLog);
        var workspaceStore = new FileTerminalWorkspaceStore(FileTerminalWorkspaceStore.GetDefaultPath());
        workspacePersistence = new TerminalWorkspacePersistence(workspaceStore, sessionCoordinator, diagnosticLog);
        var savedTabStore = new FileTerminalSavedTabStore(FileTerminalSavedTabStore.GetDefaultPath());
        savedTabService = new TerminalSavedTabService(savedTabStore, sessionCoordinator, diagnosticLog);
        savedCommandStore = new FileTerminalSavedCommandStore(FileTerminalSavedCommandStore.GetDefaultPath());
        var savedCommandService = new TerminalSavedCommandService(savedCommandStore);
        workspacePersistence.StatusChanged += HandleWorkspacePersistenceStatusChanged;
        sessionCoordinator.CommandCompleted += HandleCommandCompleted;
        terminalView = new TerminalView(diagnosticLog, sessionCoordinator, workspacePersistence, savedTabService,
                                        savedCommandService,
                                        collapsedHeightChangeCallback ?? RejectCollapsedHeightChange,
                                        RequestPanelResize, RequestExit);
    }

    public event EventHandler<TerminalCommandCompletedEventArgs>? CommandCompleted;

    public event EventHandler? PanelResizeRequested;

    public event EventHandler? ExitRequested;

    public FrameworkElement Surface => terminalView;

    /// <summary>Queues a best-effort UI layout observation without activating or recreating the surface.</summary>
    /// <remarks>Duplicate, older, nonpositive and post-shutdown revisions are ignored.</remarks>
    public void RequestLayoutCheck(TerminalLayoutCheckRequest request)
    {
        terminalView.RequestLayoutCheck(request);
    }

    public Task StartAsync(TerminalOptions options, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        return terminalView.StartAsync(options, cancellationToken);
    }

    public TerminalSettingsApplyResult ApplySettings(TerminalSettings settings)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        ArgumentNullException.ThrowIfNull(settings);
        if (terminalView.Dispatcher.CheckAccess() == true)
        {
            return terminalView.ApplySettings(settings);
        }

        return terminalView.Dispatcher.Invoke(() => terminalView.ApplySettings(settings));
    }

    public Task<TerminalWorkspacePersistenceResult> SetWorkspacePersistenceEnabledAsync(
        bool enabled, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        return terminalView.SetWorkspacePersistenceEnabledAsync(enabled, cancellationToken);
    }

    public void NotifyPanelVisibilityChanged(bool isVisible)
    {
        if (isDisposed == true)
        {
            return;
        }

        if (terminalView.Dispatcher.CheckAccess() == true)
        {
            terminalView.NotifyPanelVisibilityChanged(isVisible);
            return;
        }

        terminalView.Dispatcher.Invoke(() => terminalView.NotifyPanelVisibilityChanged(isVisible));
    }

    public ValueTask<TerminalCollapsedHeightChangeResult> RequestCollapsedHeightChangeAsync(
        TerminalCollapsedHeightChangeRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        ArgumentNullException.ThrowIfNull(request);
        if (terminalView.Dispatcher.CheckAccess() == true)
        {
            return terminalView.RequestCollapsedHeightChangeAsync(request, cancellationToken);
        }

        return terminalView.Dispatcher.Invoke(
            () => terminalView.RequestCollapsedHeightChangeAsync(request, cancellationToken));
    }

    public bool IsCurrentSession(TerminalSessionReference session)
    {
        if (isDisposed == true)
        {
            return false;
        }

        return sessionCoordinator.IsCurrentSession(session);
    }

    public Task<TerminalWorkspacePersistenceResult> ShutdownAsync()
    {
        lock (shutdownLock)
        {
            shutdownTask ??= ShutdownCoreAsync();

            return shutdownTask;
        }
    }

    public void Dispose()
    {
        _ = ShutdownAsync().GetAwaiter().GetResult();
    }

    private async Task<TerminalWorkspacePersistenceResult> ShutdownCoreAsync()
    {
        if (isDisposed == true)
        {
            return CreateShutdownResult(shutdownWorkspaceSaveStatus);
        }

        isDisposed = true;
        sessionCoordinator.CommandCompleted -= HandleCommandCompleted;
        await terminalView.DisposeAsync().ConfigureAwait(false);
        savedCommandStore.Dispose();
        await savedTabService.DisposeAsync().ConfigureAwait(false);
        isCapturingShutdownStatus = true;
        try
        {
            await workspacePersistence.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            isCapturingShutdownStatus = false;
            workspacePersistence.StatusChanged -= HandleWorkspacePersistenceStatusChanged;
        }

        await sessionCoordinator.DisposeAsync().ConfigureAwait(false);

        return CreateShutdownResult(shutdownWorkspaceSaveStatus);
    }

    private void HandleWorkspacePersistenceStatusChanged(TerminalWorkspaceSaveStatus status)
    {
        if (isCapturingShutdownStatus == true)
        {
            shutdownWorkspaceSaveStatus = status;
        }
    }

    private void HandleCommandCompleted(TerminalCommandCompletion completion)
    {
        if (isDisposed == true)
        {
            return;
        }

        CommandCompleted?.Invoke(this, new TerminalCommandCompletedEventArgs(completion));
    }

    private void RequestExit()
    {
        if (isDisposed == false)
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RequestPanelResize()
    {
        if (isDisposed == false)
        {
            PanelResizeRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private static ValueTask<TerminalCollapsedHeightChangeResult> RejectCollapsedHeightChange(
        TerminalCollapsedHeightChangeRequest request, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        return ValueTask.FromResult(new TerminalCollapsedHeightChangeResult(
            request.RequestId, TerminalCollapsedHeightChangeStatus.Failed, request.LastSavedHeightDip,
            "패널 높이 저장 기능을 사용할 수 없습니다."));
    }

    internal static TerminalWorkspacePersistenceResult CreateShutdownResult(TerminalWorkspaceSaveStatus? status)
    {
        if (status?.State == TerminalWorkspaceSaveState.Saved)
        {
            return new TerminalWorkspacePersistenceResult(TerminalWorkspacePersistenceOperation.ShutdownFlush,
                                                          TerminalWorkspacePersistenceStatus.Succeeded, null);
        }

        if (status?.State == TerminalWorkspaceSaveState.Failed)
        {
            return new TerminalWorkspacePersistenceResult(TerminalWorkspacePersistenceOperation.ShutdownFlush,
                                                          TerminalWorkspacePersistenceStatus.Failed, status.Message);
        }

        return new TerminalWorkspacePersistenceResult(TerminalWorkspacePersistenceOperation.ShutdownFlush,
                                                      TerminalWorkspacePersistenceStatus.Skipped, status?.Message);
    }
}
