using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using Starboard.Modules.Terminal.Contracts;
using Starboard.Modules.Terminal.Domain;
using Starboard.Modules.Terminal.Infrastructure;
using Starboard.SharedKernel.Diagnostics;

namespace Starboard.Modules.Terminal.Application;

internal sealed record TerminalRendererWorkspaceSnapshot(TerminalWorkspaceSnapshot Workspace,
                                                         IReadOnlyList<TerminalSessionReference> Order);

internal sealed class TerminalSessionCoordinator : IAsyncDisposable
{
    private static readonly TimeSpan DefaultSessionCloseTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CurrentDirectoryMaximumAge = TimeSpan.FromSeconds(60);

    private readonly ITerminalSessionFactory sessionFactory;
    private readonly IDiagnosticLog diagnosticLog;
    private readonly TerminalTabRegistry tabRegistry;
    private readonly TimeSpan sessionCloseTimeout;
    private readonly TimeSpan shutdownTimeout;
    private readonly Lock stateLock = new();
    private readonly SemaphoreSlim operationLock = new(1, 1);
    private readonly Dictionary<TerminalSessionId, SessionEntry> sessions = [];
    private readonly Dictionary<TerminalSessionId, ShellLaunchSpec> tabShells = [];
    private readonly Dictionary<TerminalSessionId, long> sessionGenerations = [];
    private readonly Dictionary<TerminalSessionId, bool> newOutputStates = [];
    private readonly HashSet<TerminalTabRequestId> handledTabRequests = [];
    private readonly Func<TerminalConfirmationRequestId> confirmationRequestIdFactory;
    private readonly Func<DateTimeOffset> currentTime;
    private readonly TerminalLaunchProfileCatalog launchProfileCatalog;

    private ShellLaunchSpec? defaultShell;
    private TerminalShellKind? defaultShellKind = TerminalShellKind.Automatic;
    private PendingConfirmation? pendingConfirmation;
    private bool isStarted;
    private bool isDisposed;
    private int columns = 80;
    private int rows = 24;

    internal TerminalSessionCoordinator(ITerminalSessionFactory sessionFactory, IDiagnosticLog diagnosticLog,
                                        Func<TerminalSessionId>? sessionIdFactory = null,
                                        int maximumTabs = TerminalTabRegistry.DefaultMaximumTabs,
                                        TimeSpan? sessionCloseTimeout = null, TimeSpan? shutdownTimeout = null,
                                        Func<TerminalConfirmationRequestId>? confirmationRequestIdFactory = null,
                                        Func<DateTimeOffset>? currentTime = null,
                                        TerminalLaunchProfileCatalog? launchProfileCatalog = null)
    {
        this.sessionFactory = sessionFactory;
        this.diagnosticLog = diagnosticLog;
        tabRegistry = new TerminalTabRegistry(sessionIdFactory, maximumTabs);
        this.sessionCloseTimeout = ValidateTimeout(sessionCloseTimeout ?? DefaultSessionCloseTimeout,
                                                   nameof(sessionCloseTimeout));
        this.shutdownTimeout = ValidateTimeout(shutdownTimeout ?? DefaultShutdownTimeout, nameof(shutdownTimeout));
        this.confirmationRequestIdFactory = confirmationRequestIdFactory
            ?? TerminalConfirmationRequestId.CreateNew;
        this.currentTime = currentTime ?? (() => DateTimeOffset.UtcNow);
        this.launchProfileCatalog = launchProfileCatalog ??
            new TerminalLaunchProfileCatalog(new WslProcessRunner(), diagnosticLog);
    }

    internal event Action<TerminalWorkspaceSnapshot>? WorkspaceChanged;

    internal event Action<TerminalSessionOutput>? OutputReceived;

    internal event Action<TerminalSessionExit>? SessionExited;

    internal event Action<TerminalNewOutputStateSnapshot>? NewOutputStateChanged;

    internal event Action<TerminalSessionCommandStarted>? CommandStarted;

    internal event Action<TerminalSessionCommandFinished>? CommandFinished;

    internal event Action<TerminalCommandCompletion>? CommandCompleted;

    internal TerminalWorkspaceSnapshot Snapshot
    {
        get
        {
            lock (stateLock)
            {
                return tabRegistry.CreateSnapshot();
            }
        }
    }

    internal TerminalNewOutputStateSnapshot NewOutputState
    {
        get
        {
            lock (stateLock)
            {
                return CreateNewOutputSnapshotLocked();
            }
        }
    }

    internal TerminalRendererWorkspaceSnapshot RendererWorkspace
    {
        get
        {
            lock (stateLock)
            {
                return CreateRendererWorkspaceLocked();
            }
        }
    }

    internal string? GetCurrentDirectory(TerminalSessionReference session)
    {
        string? candidate;
        DateTimeOffset observedAt;
        SessionEntry expectedEntry;
        lock (stateLock)
        {
            var sessionId = new TerminalSessionId(session.SessionId);
            if (isDisposed == true || sessions.TryGetValue(sessionId, out var entry) == false ||
                entry.SessionReference != session || entry.ActiveExecutionId is not null ||
                entry.CurrentDirectoryObservedAt is null ||
                currentTime() - entry.CurrentDirectoryObservedAt > CurrentDirectoryMaximumAge)
            {
                return null;
            }

            var executable = Path.GetFileName(tabShells[sessionId].ExecutablePath);
            if (executable.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase) == false &&
                executable.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) == false)
            {
                return null;
            }

            candidate = entry.CurrentDirectory;
            observedAt = entry.CurrentDirectoryObservedAt.Value;
            expectedEntry = entry;
        }

        var validation = TerminalStartingDirectory.ValidateExisting(candidate);
        if (validation.Succeeded == false)
        {
            return null;
        }

        lock (stateLock)
        {
            var sessionId = new TerminalSessionId(session.SessionId);
            if (sessions.TryGetValue(sessionId, out var entry) == false ||
                ReferenceEquals(entry, expectedEntry) == false || entry.ActiveExecutionId is not null ||
                entry.CurrentDirectoryObservedAt != observedAt ||
                string.Equals(entry.CurrentDirectory, candidate, StringComparison.Ordinal) == false ||
                currentTime() - observedAt > CurrentDirectoryMaximumAge)
            {
                return null;
            }
        }

        return validation.NormalizedPath;
    }

    internal async Task<TerminalTab> StartAsync(ShellLaunchSpec shell, int columns, int rows,
                                                CancellationToken cancellationToken)
    {
        return await StartAsync(shell, TerminalShellKind.Automatic, null, ShellResolver.Resolve,
                                columns, rows, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<TerminalTab> StartAsync(ShellLaunchSpec shell, TerminalShellKind? shellKind,
                                                TerminalWorkspaceConfiguration? workspaceConfiguration,
                                                Func<TerminalShellKind, ShellLaunchSpec> shellResolver,
                                                int columns, int rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(shellResolver);
        if (workspaceConfiguration is not null)
        {
            TerminalWorkspaceConfigurationValidator.Validate(workspaceConfiguration);
        }

        await operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (isStarted == true)
            {
                throw new InvalidOperationException("The terminal workspace has already started.");
            }

            ValidateSize(columns, rows);
            defaultShell = shell;
            defaultShellKind = shellKind;
            this.columns = columns;
            this.rows = rows;
            isStarted = true;

            if (workspaceConfiguration is null)
            {
                TerminalTab defaultTab;
                TerminalWorkspaceSnapshot defaultSnapshot;
                lock (stateLock)
                {
                    defaultTab = tabRegistry.Add(shell.WorkingDirectory, shellKind, null,
                                                 CreateBuiltInProfile(shellKind));
                    tabShells.Add(defaultTab.SessionId, shell);
                    InitializeSessionLifetimeLocked(defaultTab.SessionId);
                    defaultSnapshot = tabRegistry.CreateSnapshot();
                }

                WorkspaceChanged?.Invoke(defaultSnapshot);
                await StartSessionAsync(defaultTab.SessionId).ConfigureAwait(false);

                lock (stateLock)
                {
                    return tabRegistry.GetRequired(defaultTab.SessionId);
                }
            }

            TerminalLaunchProfileQueryResult? restoredProfiles = null;
            foreach (var configuration in workspaceConfiguration.Tabs.OrderBy(tab => tab.Order))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                if (configuration.LaunchProfileId.IsBuiltInShell == false && restoredProfiles is null)
                {
                    restoredProfiles = await launchProfileCatalog.QueryAsync(cancellationToken).ConfigureAwait(false);
                }

                var tab = AddRestoredTab(configuration, shell, shellResolver, restoredProfiles,
                                         out var resolutionFailure);
                if (resolutionFailure is not null)
                {
                    MarkRestoredTabFailed(tab.SessionId, resolutionFailure);
                    continue;
                }

                try
                {
                    await StartSessionAsync(tab.SessionId).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested == true)
                {
                    throw;
                }
                catch (Exception exception) when (IsRecoverableRestoreException(exception) == true)
                {
                    // StartSessionAsync already isolates the failure to this tab and records a safe diagnostic.
                }
            }

            TerminalWorkspaceSnapshot restoredSnapshot;
            lock (stateLock)
            {
                if (workspaceConfiguration.ActiveTabConfigurationId is { } activeConfigurationId)
                {
                    _ = tabRegistry.SelectConfiguration(activeConfigurationId);
                }

                if (tabRegistry.ActiveSessionId is { } restoredActiveSessionId)
                {
                    newOutputStates[restoredActiveSessionId] = false;
                }

                restoredSnapshot = tabRegistry.CreateSnapshot();
            }

            WorkspaceChanged?.Invoke(restoredSnapshot);
            var restoredSessionId = restoredSnapshot.ActiveSessionId
                ?? throw new InvalidOperationException("The restored terminal workspace has no active tab.");
            return restoredSnapshot.Tabs.Single(tab => tab.SessionId == restoredSessionId);
        }
        finally
        {
            operationLock.Release();
        }
    }

    internal async Task<TerminalTab> AddAsync(CancellationToken cancellationToken)
    {
        await operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();

            TerminalTab tab;
            TerminalWorkspaceSnapshot snapshot;
            lock (stateLock)
            {
                var shell = defaultShell
                    ?? throw new InvalidOperationException("The terminal shell has not been configured.");
                tab = tabRegistry.Add(shell.WorkingDirectory, defaultShellKind, null,
                                      CreateBuiltInProfile(defaultShellKind));
                tabShells.Add(tab.SessionId, shell);
                InitializeSessionLifetimeLocked(tab.SessionId);
                CancelPendingInputConfirmationLocked();
                snapshot = tabRegistry.CreateSnapshot();
            }

            WorkspaceChanged?.Invoke(snapshot);
            await StartSessionAsync(tab.SessionId).ConfigureAwait(false);

            lock (stateLock)
            {
                return tabRegistry.GetRequired(tab.SessionId);
            }
        }
        finally
        {
            operationLock.Release();
        }
    }

    internal async Task<TerminalSessionReference?> AddSavedTabAsync(TerminalSavedTab savedTab,
                                                                    ShellLaunchSpec shell,
                                                                    CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(savedTab);
        ArgumentNullException.ThrowIfNull(shell);
        await operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            cancellationToken.ThrowIfCancellationRequested();

            TerminalTab tab;
            TerminalWorkspaceSnapshot snapshot;
            lock (stateLock)
            {
                if (tabRegistry.IsAtCapacity == true)
                {
                    return null;
                }

                tab = tabRegistry.Add(savedTab.StartingDirectory, savedTab.ShellKind, savedTab.Name);
                tabShells.Add(tab.SessionId, shell with { WorkingDirectory = savedTab.StartingDirectory });
                InitializeSessionLifetimeLocked(tab.SessionId);
                CancelPendingInputConfirmationLocked();
                snapshot = tabRegistry.CreateSnapshot();
            }

            WorkspaceChanged?.Invoke(snapshot);
            await StartSessionAsync(tab.SessionId).ConfigureAwait(false);

            lock (stateLock)
            {
                var generation = sessionGenerations[tab.SessionId];
                return new TerminalSessionReference(tab.SessionId.Value, generation);
            }
        }
        finally
        {
            operationLock.Release();
        }
    }

    internal async Task<TerminalTabLaunchResult> LaunchProfileAsync(
        TerminalNewTabRequest request, TerminalLaunchProfile profile,
        Func<TerminalLaunchProfile, ShellLaunchSpec> profileResolver, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(profileResolver);
        if (request.ProfileId != profile.ProfileId)
        {
            throw new ArgumentException("The launch request and profile identifiers do not match.", nameof(profile));
        }

        await operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var rejection = TryBeginTabRequest(request.Token);
            if (rejection is not null)
            {
                return rejection;
            }

            ShellLaunchSpec? shell = null;
            Exception? resolutionFailure = null;
            try
            {
                shell = profileResolver(profile);
            }
            catch (Exception exception) when (IsRecoverableLaunchException(exception) == true)
            {
                resolutionFailure = exception;
            }

            TerminalTab tab;
            TerminalWorkspaceSnapshot snapshot;
            lock (stateLock)
            {
                var startingDirectory = shell?.WorkingDirectory ?? defaultShell?.WorkingDirectory ??
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                tab = tabRegistry.Add(startingDirectory, profile.ShellKind, profile.DisplayName, profile);
                InitializeSessionLifetimeLocked(tab.SessionId);
                CancelPendingInputConfirmationLocked();
                if (shell is not null)
                {
                    tabShells.Add(tab.SessionId, shell);
                }
                else
                {
                    tabRegistry.SetState(tab.SessionId, TerminalSessionState.Failed);
                }

                snapshot = tabRegistry.CreateSnapshot();
            }

            WorkspaceChanged?.Invoke(snapshot);
            if (resolutionFailure is not null)
            {
                LogLaunchFailure("ResolveLaunchProfile", resolutionFailure);
                return new TerminalTabLaunchResult(TerminalTabLaunchStatus.Failed, tab,
                                                   "선택한 터미널 프로필을 실행할 수 없습니다.");
            }

            return await StartRequestedTabAsync(tab).ConfigureAwait(false);
        }
        finally
        {
            operationLock.Release();
        }
    }

    internal async Task<TerminalTabLaunchResult> DuplicateAsync(
        TerminalTabDuplicateRequest request, Func<TerminalLaunchProfile, ShellLaunchSpec> profileResolver,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(profileResolver);
        await operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var rejection = TryBeginTabRequest(request.Token);
            if (rejection is not null)
            {
                return rejection;
            }

            TerminalTab source;
            ShellLaunchSpec? shell;
            lock (stateLock)
            {
                source = tabRegistry.GetRequired(new TerminalSessionId(request.SourceSession.SessionId));
                tabShells.TryGetValue(source.SessionId, out shell);
            }

            Exception? resolutionFailure = null;
            if (shell is null && source.LaunchProfile is not null)
            {
                try
                {
                    shell = profileResolver(source.LaunchProfile);
                }
                catch (Exception exception) when (IsRecoverableLaunchException(exception) == true)
                {
                    resolutionFailure = exception;
                }
            }

            TerminalTab duplicate;
            TerminalWorkspaceSnapshot snapshot;
            lock (stateLock)
            {
                duplicate = tabRegistry.Duplicate(source);
                InitializeSessionLifetimeLocked(duplicate.SessionId);
                CancelPendingInputConfirmationLocked();
                if (shell is not null)
                {
                    tabShells.Add(duplicate.SessionId, shell with { WorkingDirectory = source.StartingDirectory });
                }
                else
                {
                    tabRegistry.SetState(duplicate.SessionId, TerminalSessionState.Failed);
                }

                snapshot = tabRegistry.CreateSnapshot();
            }

            WorkspaceChanged?.Invoke(snapshot);
            if (shell is null)
            {
                LogLaunchFailure("ResolveDuplicateProfile", resolutionFailure ??
                    new InvalidOperationException("The source tab has no reusable launch profile."));
                return new TerminalTabLaunchResult(TerminalTabLaunchStatus.Failed, duplicate,
                                                   "탭 구성을 복제했지만 새 세션을 실행할 수 없습니다.");
            }

            return await StartRequestedTabAsync(duplicate).ConfigureAwait(false);
        }
        finally
        {
            operationLock.Release();
        }
    }

    private async Task<bool> CloseCoreAsync(TerminalSessionId sessionId)
    {
        SessionEntry? closedSession;
        TerminalTabCloseResult? closeResult;
        TerminalWorkspaceSnapshot snapshot;
        TerminalNewOutputStateSnapshot outputSnapshot;
        lock (stateLock)
        {
            closeResult = tabRegistry.Close(sessionId);
            if (closeResult is null)
            {
                return false;
            }

            sessions.Remove(sessionId, out closedSession);
            tabShells.Remove(sessionId);
            sessionGenerations.Remove(sessionId);
            newOutputStates.Remove(sessionId);
            CancelPendingConfirmationForSessionLocked(sessionId);
            if (closeResult.ReplacementTab is not null)
            {
                var replacementShell = defaultShell
                    ?? throw new InvalidOperationException("The terminal shell has not been configured.");
                tabShells.Add(closeResult.ReplacementTab.SessionId, replacementShell);
                tabRegistry.SetStartingDirectory(closeResult.ReplacementTab.SessionId,
                                                 replacementShell.WorkingDirectory);
                tabRegistry.SetShellKind(closeResult.ReplacementTab.SessionId, defaultShellKind);
                InitializeSessionLifetimeLocked(closeResult.ReplacementTab.SessionId);
            }

            if (tabRegistry.ActiveSessionId is { } activeSessionId)
            {
                newOutputStates[activeSessionId] = false;
            }

            snapshot = tabRegistry.CreateSnapshot();
            outputSnapshot = CreateNewOutputSnapshotLocked();
        }

        Detach(closedSession);
        WorkspaceChanged?.Invoke(snapshot);
        NewOutputStateChanged?.Invoke(outputSnapshot);

        ExceptionDispatchInfo? replacementFailure = null;
        if (closeResult.ReplacementTab is not null)
        {
            try
            {
                await StartSessionAsync(closeResult.ReplacementTab.SessionId).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                replacementFailure = ExceptionDispatchInfo.Capture(exception);
            }
        }

        await DisposeSessionAsync(closedSession, sessionCloseTimeout, "CloseSession").ConfigureAwait(false);

        replacementFailure?.Throw();

        return true;
    }

    internal bool Select(TerminalSessionId sessionId)
    {
        return SelectCore(() => tabRegistry.Select(sessionId));
    }

    internal bool SelectNext()
    {
        return SelectCore(tabRegistry.SelectNext);
    }

    internal bool SelectPrevious()
    {
        return SelectCore(tabRegistry.SelectPrevious);
    }

    internal bool Rename(TerminalSessionId sessionId, string? name)
    {
        return UpdateWorkspace(() => tabRegistry.Rename(sessionId, name));
    }

    internal bool MoveLeft(TerminalSessionId sessionId)
    {
        return UpdateWorkspace(() => tabRegistry.MoveLeft(sessionId));
    }

    internal bool MoveRight(TerminalSessionId sessionId)
    {
        return UpdateWorkspace(() => tabRegistry.MoveRight(sessionId));
    }

    internal TerminalTabReorderResult Reorder(TerminalTabReorderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = TerminalTabReorderResult.SamePosition;
        UpdateWorkspace(() =>
        {
            result = ReorderLocked(request);
            return result == TerminalTabReorderResult.Moved;
        });

        return result;
    }

    private TerminalTabReorderResult ReorderLocked(TerminalTabReorderRequest request)
    {
        var sessionId = new TerminalSessionId(request.Session.SessionId);
        if (tabRegistry.Contains(sessionId) == false)
        {
            return TerminalTabReorderResult.MissingSession;
        }

        if (sessionGenerations[sessionId] != request.Session.Generation)
        {
            return TerminalTabReorderResult.StaleGeneration;
        }

        if (tabRegistry.Contains(request.TargetSessionId) == false)
        {
            return TerminalTabReorderResult.MissingTarget;
        }

        if (sessionId == request.TargetSessionId)
        {
            return TerminalTabReorderResult.SelfTarget;
        }

        var current = CreateRendererWorkspaceLocked();
        if (current.Order.SequenceEqual(request.StartOrder) == false)
        {
            return TerminalTabReorderResult.StaleOrder;
        }

        return tabRegistry.Reorder(sessionId, request.TargetSessionId, request.Position);
    }

    private TerminalRendererWorkspaceSnapshot CreateRendererWorkspaceLocked()
    {
        var workspace = tabRegistry.CreateSnapshot();
        var order = workspace.Tabs.Select(tab => new TerminalSessionReference(tab.SessionId.Value,
                                                                              sessionGenerations[tab.SessionId])).ToArray();

        return new TerminalRendererWorkspaceSnapshot(workspace, Array.AsReadOnly(order));
    }

    internal TerminalStartingDirectoryUpdateResult UpdateStartingDirectory(TerminalSessionId sessionId,
                                                                           string? startingDirectory)
    {
        var validation = TerminalStartingDirectory.ValidateExisting(startingDirectory);
        if (validation.Succeeded == false || validation.NormalizedPath is null)
        {
            return validation;
        }

        TerminalWorkspaceSnapshot snapshot;
        lock (stateLock)
        {
            ThrowIfUnavailable();
            if (tabRegistry.Contains(sessionId) == false || tabShells.TryGetValue(sessionId, out var shell) == false)
            {
                return new TerminalStartingDirectoryUpdateResult(false, null, "터미널 탭을 찾을 수 없습니다.");
            }

            tabShells[sessionId] = shell with { WorkingDirectory = validation.NormalizedPath };
            tabRegistry.SetStartingDirectory(sessionId, validation.NormalizedPath);
            snapshot = tabRegistry.CreateSnapshot();
        }

        WorkspaceChanged?.Invoke(snapshot);
        return validation;
    }

    internal void UpdateDefaultShell(ShellLaunchSpec shell)
    {
        UpdateDefaultShell(shell, TerminalShellKind.Automatic);
    }

    internal void UpdateDefaultShell(ShellLaunchSpec shell, TerminalShellKind? shellKind)
    {
        ArgumentNullException.ThrowIfNull(shell);
        lock (stateLock)
        {
            ThrowIfUnavailable();
            defaultShell = shell;
            defaultShellKind = shellKind;
        }
    }

    internal TerminalCloseConfirmationRequest? RequestCloseConfirmation(TerminalSessionId sessionId)
    {
        lock (stateLock)
        {
            ThrowIfUnavailable();
            if (tabRegistry.Contains(sessionId) == false)
            {
                return null;
            }

            var tab = tabRegistry.GetRequired(sessionId);
            if (tab.State == TerminalSessionState.Exited)
            {
                return null;
            }

            if (pendingConfirmation is not null)
            {
                return null;
            }

            var token = CreateConfirmationTokenLocked(sessionId);
            pendingConfirmation = new PendingConfirmation(token, ConfirmationKind.Close, null);

            return new TerminalCloseConfirmationRequest(token, tab.Name);
        }
    }

    internal TerminalPasteConfirmationRequest? RequestPasteConfirmation(TerminalSessionId sessionId,
                                                                        string clipboardText)
    {
        ArgumentNullException.ThrowIfNull(clipboardText);
        if (clipboardText.Contains('\r') == false && clipboardText.Contains('\n') == false)
        {
            return null;
        }

        lock (stateLock)
        {
            ThrowIfUnavailable();
            if (tabRegistry.ActiveSessionId != sessionId || sessions.ContainsKey(sessionId) == false)
            {
                return null;
            }

            if (pendingConfirmation is not null)
            {
                return null;
            }

            var tab = tabRegistry.GetRequired(sessionId);
            var token = CreateConfirmationTokenLocked(sessionId);
            pendingConfirmation = new PendingConfirmation(token, ConfirmationKind.Paste, clipboardText);

            return new TerminalPasteConfirmationRequest(token, tab.Name, clipboardText);
        }
    }

    internal TerminalPathDropPreparationResult RequestPathDropConfirmation(TerminalSessionReference requestedSession,
                                                                           IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        lock (stateLock)
        {
            ThrowIfUnavailable();
            var sessionId = new TerminalSessionId(requestedSession.SessionId);
            if (sessionGenerations.TryGetValue(sessionId, out var generation) == false ||
                generation != requestedSession.Generation || tabRegistry.ActiveSessionId != sessionId ||
                sessions.ContainsKey(sessionId) == false)
            {
                return PathDropFailed("드롭한 탭이 바뀌었거나 이미 종료되어 경로를 넣지 않았습니다.");
            }

            var tab = tabRegistry.GetRequired(sessionId);
            if (tab.State != TerminalSessionState.Running)
            {
                return PathDropFailed("현재 탭의 shell이 실행 중일 때만 경로를 넣을 수 있습니다.");
            }

            if (pendingConfirmation is not null)
            {
                return PathDropFailed("먼저 열려 있는 확인 요청을 완료해 주세요.");
            }

            if (tabShells.TryGetValue(sessionId, out var shell) == false)
            {
                return PathDropFailed("현재 탭의 shell 정보를 확인할 수 없습니다.");
            }

            var shellKind = ShellResolver.GetConfiguredKind(shell.ExecutablePath);
            if (shellKind is null || shellKind == TerminalShellKind.Automatic)
            {
                return PathDropFailed("현재 탭의 shell에서 안전한 경로 인용 방식을 확정할 수 없습니다.");
            }

            var formatted = TerminalPathDropFormatter.Format(paths, shellKind.Value);
            if (formatted.Succeeded == false || formatted.QuotedInput is null)
            {
                return PathDropFailed(formatted.ErrorMessage ?? "경로를 안전하게 인용할 수 없습니다.");
            }

            var token = CreateConfirmationTokenLocked(sessionId);
            pendingConfirmation = new PendingConfirmation(token, ConfirmationKind.PathDrop, formatted.QuotedInput);
            var confirmation = new TerminalPathDropConfirmationRequest(token, tab.Name, formatted.QuotedInput);

            return new TerminalPathDropPreparationResult(confirmation, null);
        }
    }

    internal async Task<bool> ApplyCloseConfirmationAsync(TerminalConfirmationResponse response,
                                                          CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        await operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (stateLock)
            {
                ThrowIfUnavailable();
                if (TryConsumeConfirmationLocked(response, ConfirmationKind.Close, out _) == false)
                {
                    return false;
                }
            }

            if (response.Result == TerminalConfirmationResult.Cancelled)
            {
                return false;
            }

            var sessionId = new TerminalSessionId(response.Token.Session.SessionId);
            return await CloseCoreAsync(sessionId).ConfigureAwait(false);
        }
        finally
        {
            operationLock.Release();
        }
    }

    internal async Task<string?> TakeConfirmedPasteAsync(TerminalConfirmationResponse response,
                                                         CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        await operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? clipboardText;
            lock (stateLock)
            {
                ThrowIfUnavailable();
                if (TryConsumeConfirmationLocked(response, ConfirmationKind.Paste, out clipboardText) == false)
                {
                    return null;
                }
            }

            if (response.Result == TerminalConfirmationResult.Cancelled)
            {
                return null;
            }

            // xterm owns line-ending normalization and the shell's bracketed-paste mode.
            // Return the approved snapshot for that path; never write raw multiline text here.
            return clipboardText;
        }
        finally
        {
            operationLock.Release();
        }
    }

    internal async Task<bool> ApplyPathDropConfirmationAsync(TerminalConfirmationResponse response,
                                                             CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        await operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? quotedInput;
            lock (stateLock)
            {
                ThrowIfUnavailable();
                if (TryConsumeConfirmationLocked(response, ConfirmationKind.PathDrop, out quotedInput) == false)
                {
                    return false;
                }
            }

            if (response.Result == TerminalConfirmationResult.Cancelled)
            {
                return false;
            }

            var sessionId = new TerminalSessionId(response.Token.Session.SessionId);
            await WriteAsync(sessionId, quotedInput!, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            operationLock.Release();
        }
    }

    internal void CancelPendingConfirmation()
    {
        lock (stateLock)
        {
            pendingConfirmation = null;
        }
    }

    internal async Task<bool> CloseAsync(TerminalSessionId sessionId, CancellationToken cancellationToken)
    {
        await operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();
            lock (stateLock)
            {
                if (tabRegistry.Contains(sessionId) == false)
                {
                    return false;
                }

                if (tabRegistry.GetRequired(sessionId).State != TerminalSessionState.Exited)
                {
                    return false;
                }
            }

            return await CloseCoreAsync(sessionId).ConfigureAwait(false);
        }
        finally
        {
            operationLock.Release();
        }
    }

    internal async Task RestartAsync(TerminalSessionId sessionId, CancellationToken cancellationToken)
    {
        await operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfUnavailable();

            SessionEntry? previousSession;
            TerminalWorkspaceSnapshot restartingSnapshot;
            lock (stateLock)
            {
                if (tabRegistry.Contains(sessionId) == false)
                {
                    throw new InvalidOperationException("The terminal tab does not exist.");
                }

                tabRegistry.SetState(sessionId, TerminalSessionState.Restarting);
                sessions.Remove(sessionId, out previousSession);
                AdvanceSessionLifetimeLocked(sessionId);
                restartingSnapshot = tabRegistry.CreateSnapshot();
            }

            Detach(previousSession);
            WorkspaceChanged?.Invoke(restartingSnapshot);
            NewOutputStateChanged?.Invoke(NewOutputState);

            await DisposeSessionAsync(previousSession, sessionCloseTimeout, "RestartSession").ConfigureAwait(false);

            TerminalWorkspaceSnapshot startingSnapshot;
            lock (stateLock)
            {
                tabRegistry.SetState(sessionId, TerminalSessionState.Starting);
                startingSnapshot = tabRegistry.CreateSnapshot();
            }

            WorkspaceChanged?.Invoke(startingSnapshot);
            await StartSessionAsync(sessionId).ConfigureAwait(false);
        }
        finally
        {
            operationLock.Release();
        }
    }

    internal async ValueTask WriteActiveAsync(string data, CancellationToken cancellationToken)
    {
        TerminalSessionId activeSessionId;
        lock (stateLock)
        {
            ThrowIfUnavailable();
            activeSessionId = tabRegistry.ActiveSessionId
                ?? throw new InvalidOperationException("No terminal tab is active.");
        }

        await WriteAsync(activeSessionId, data, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask WriteAsync(TerminalSessionId sessionId, string data, CancellationToken cancellationToken)
    {
        SessionEntry entry;
        lock (stateLock)
        {
            ThrowIfUnavailable();
            if (tabRegistry.Contains(sessionId) == false || sessions.TryGetValue(sessionId, out entry!) == false)
            {
                throw new InvalidOperationException("The terminal session is unavailable.");
            }
        }

        await WriteToSessionAsync(entry, data, cancellationToken).ConfigureAwait(false);
    }

    internal bool CanPasteSavedCommand(TerminalSessionReference session)
    {
        lock (stateLock)
        {
            return TryGetSavedCommandTargetLocked(session, out _);
        }
    }

    internal async ValueTask WriteSavedCommandAsync(TerminalSessionReference session, string data,
                                                    CancellationToken cancellationToken)
    {
        SessionEntry? entry;
        lock (stateLock)
        {
            if (cancellationToken.IsCancellationRequested == true ||
                TryGetSavedCommandTargetLocked(session, out entry) == false)
            {
                return;
            }
        }

        await WriteToSessionAsync(entry!, data, cancellationToken).ConfigureAwait(false);
    }

    private bool TryGetSavedCommandTargetLocked(TerminalSessionReference session, out SessionEntry? entry)
    {
        entry = null;
        var sessionId = new TerminalSessionId(session.SessionId);
        return isDisposed == false && pendingConfirmation is null && tabRegistry.ActiveSessionId == sessionId &&
               sessions.TryGetValue(sessionId, out entry) == true && entry.SessionReference == session &&
               tabRegistry.GetRequired(sessionId).State == TerminalSessionState.Running;
    }

    private async ValueTask WriteToSessionAsync(SessionEntry entry, string data, CancellationToken cancellationToken)
    {
        try
        {
            await entry.Session.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            MarkFailed(entry.SessionId, entry);

            throw;
        }
    }

    internal bool Resize(TerminalSessionId sessionId, int columns, int rows)
    {
        ValidateSize(columns, rows);

        SessionEntry? entry;
        lock (stateLock)
        {
            ThrowIfUnavailable();
            if (tabRegistry.Contains(sessionId) == false)
            {
                return false;
            }

            this.columns = columns;
            this.rows = rows;
            sessions.TryGetValue(sessionId, out entry);
        }

        ResizeEntry(entry, columns, rows);

        return true;
    }

    internal void ResizeAll(int columns, int rows)
    {
        ValidateSize(columns, rows);

        SessionEntry[] currentSessions;
        lock (stateLock)
        {
            ThrowIfUnavailable();
            this.columns = columns;
            this.rows = rows;
            currentSessions = sessions.Values.ToArray();
        }

        foreach (var entry in currentSessions)
        {
            ResizeEntry(entry, columns, rows);
        }
    }

    public async ValueTask DisposeAsync()
    {
        var shutdownStopwatch = Stopwatch.StartNew();
        var operationLockAcquired = await operationLock
            .WaitAsync(shutdownTimeout)
            .ConfigureAwait(false);
        SessionEntry[] ownedSessions;
        try
        {
            lock (stateLock)
            {
                if (isDisposed == true)
                {
                    return;
                }

                isDisposed = true;
                pendingConfirmation = null;
                ownedSessions = sessions.Values.ToArray();
                sessions.Clear();
                tabShells.Clear();
                sessionGenerations.Clear();
                newOutputStates.Clear();
                handledTabRequests.Clear();
            }

            foreach (var entry in ownedSessions)
            {
                Detach(entry);
            }
        }
        finally
        {
            if (operationLockAcquired == true)
            {
                operationLock.Release();
            }
        }

        if (operationLockAcquired == false)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Terminal", "Shutdown",
                                "Terminal workspace operations exceeded the shutdown deadline; cleanup was started without waiting for the operation gate.");
        }

        var cleanupTasks = ownedSessions
            .Select(entry => DisposeSessionAsync(entry, sessionCloseTimeout, "ShutdownSession"))
            .ToArray();
        var cleanup = Task.WhenAll(cleanupTasks);
        var remainingTimeout = shutdownTimeout - shutdownStopwatch.Elapsed;

        if (remainingTimeout <= TimeSpan.Zero)
        {
            ObserveLateCleanup(cleanup, "Shutdown");
            return;
        }

        try
        {
            await cleanup.WaitAsync(remainingTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Terminal", "Shutdown",
                                "Terminal session cleanup exceeded the workspace shutdown deadline.", exception);
            ObserveLateCleanup(cleanup, "Shutdown");
        }
    }

    private async Task StartSessionAsync(TerminalSessionId sessionId)
    {
        ShellLaunchSpec launchSpec;
        TerminalSessionReference sessionReference;
        lock (stateLock)
        {
            if (tabShells.TryGetValue(sessionId, out launchSpec!) == false)
            {
                throw new InvalidOperationException("The terminal tab has no captured shell configuration.");
            }

            sessionReference = new TerminalSessionReference(sessionId.Value, sessionGenerations[sessionId]);
        }

        ITerminalSession? session = null;
        SessionEntry? entry = null;
        var wasRegistered = false;

        try
        {
            var workingDirectory = TerminalStartingDirectory.GetRequiredExisting(launchSpec.WorkingDirectory);
            launchSpec = launchSpec with { WorkingDirectory = workingDirectory };
            session = sessionFactory.Start(launchSpec, columns, rows);
            entry = new SessionEntry(sessionId, session, sessionReference);
            entry.OutputHandler = data => OnOutputReceived(entry, data);
            entry.ExitHandler = exitCode => OnExited(entry, exitCode);
            entry.CommandLifecycleHandler = signal => OnCommandLifecycleChanged(entry, signal);
            session.OutputReceived += entry.OutputHandler;
            session.Exited += entry.ExitHandler;
            session.CommandLifecycleChanged += entry.CommandLifecycleHandler;

            lock (stateLock)
            {
                ThrowIfDisposed();
                if (tabRegistry.Contains(sessionId) == false)
                {
                    throw new InvalidOperationException("The terminal tab was closed while starting.");
                }

                sessions.Add(sessionId, entry);
                wasRegistered = true;
            }

            session.BeginReading();

            TerminalWorkspaceSnapshot snapshot;
            lock (stateLock)
            {
                ThrowIfDisposed();
                if (sessions.TryGetValue(sessionId, out var currentEntry) == false ||
                    ReferenceEquals(currentEntry, entry) == false)
                {
                    throw new InvalidOperationException("The terminal session changed while it was starting.");
                }

                var tab = tabRegistry.GetRequired(sessionId);
                if (tab.State == TerminalSessionState.Starting)
                {
                    tabRegistry.SetState(sessionId, TerminalSessionState.Running);
                }

                snapshot = tabRegistry.CreateSnapshot();
            }

            WorkspaceChanged?.Invoke(snapshot);
        }
        catch (Exception exception)
        {
            if (entry is not null)
            {
                var disposeEntry = wasRegistered == false;
                lock (stateLock)
                {
                    if (sessions.TryGetValue(sessionId, out var currentEntry) == true &&
                        ReferenceEquals(currentEntry, entry) == true)
                    {
                        sessions.Remove(sessionId);
                        disposeEntry = true;
                    }
                }

                Detach(entry);
                if (disposeEntry == true)
                {
                    await DisposeSessionAsync(entry, sessionCloseTimeout, "FailedSessionStart").ConfigureAwait(false);
                }
            }
            else if (session is not null)
            {
                await DisposeUnregisteredSessionAsync(session).ConfigureAwait(false);
            }

            TerminalWorkspaceSnapshot? failedSnapshot = null;
            lock (stateLock)
            {
                if (tabRegistry.Contains(sessionId) == true)
                {
                    tabRegistry.SetState(sessionId, TerminalSessionState.Failed);
                    failedSnapshot = tabRegistry.CreateSnapshot();
                }
            }

            if (failedSnapshot is not null)
            {
                WorkspaceChanged?.Invoke(failedSnapshot);
            }

            diagnosticLog.Write(DiagnosticLevel.Error, "Terminal", "StartSession",
                                "A terminal session could not be started.", exception);

            throw;
        }
    }

    private async Task<TerminalTabLaunchResult> StartRequestedTabAsync(TerminalTab tab)
    {
        try
        {
            await StartSessionAsync(tab.SessionId).ConfigureAwait(false);
            lock (stateLock)
            {
                return new TerminalTabLaunchResult(TerminalTabLaunchStatus.Started,
                                                   tabRegistry.GetRequired(tab.SessionId));
            }
        }
        catch (Exception exception) when (IsRecoverableLaunchException(exception) == true)
        {
            return new TerminalTabLaunchResult(TerminalTabLaunchStatus.Failed,
                                               GetTabIfPresent(tab.SessionId),
                                               "새 터미널 세션을 실행할 수 없습니다.");
        }
    }

    private TerminalTabLaunchResult? TryBeginTabRequest(TerminalTabRequestToken token)
    {
        lock (stateLock)
        {
            if (isDisposed == true || isStarted == false)
            {
                return new TerminalTabLaunchResult(TerminalTabLaunchStatus.Unavailable, null);
            }

            var sourceSessionId = new TerminalSessionId(token.Session.SessionId);
            if (sessionGenerations.TryGetValue(sourceSessionId, out var generation) == false ||
                generation != token.Session.Generation || tabRegistry.Contains(sourceSessionId) == false)
            {
                return new TerminalTabLaunchResult(TerminalTabLaunchStatus.StaleSource, null);
            }

            if (handledTabRequests.Add(token.RequestId) == false)
            {
                return new TerminalTabLaunchResult(TerminalTabLaunchStatus.DuplicateRequest, null);
            }

            if (tabRegistry.IsAtCapacity == true)
            {
                return new TerminalTabLaunchResult(TerminalTabLaunchStatus.TabLimitReached, null,
                                                   "터미널 탭은 최대 8개까지 실행할 수 있습니다.");
            }

            return null;
        }
    }

    private TerminalTab? GetTabIfPresent(TerminalSessionId sessionId)
    {
        lock (stateLock)
        {
            return tabRegistry.Contains(sessionId) == true ? tabRegistry.GetRequired(sessionId) : null;
        }
    }

    private void LogLaunchFailure(string operation, Exception exception)
    {
        diagnosticLog.Write(DiagnosticLevel.Error, "Terminal", operation,
                            "A requested terminal session could not be started.", exception);
    }

    private bool SelectCore(Func<bool> select)
    {
        SessionEntry? selectedSession = null;
        TerminalWorkspaceSnapshot snapshot;
        TerminalNewOutputStateSnapshot? outputSnapshot = null;
        int currentColumns;
        int currentRows;

        lock (stateLock)
        {
            ThrowIfUnavailable();
            var previousActiveSessionId = tabRegistry.ActiveSessionId;
            if (select() == false)
            {
                return false;
            }

            if (tabRegistry.ActiveSessionId is { } activeSessionId)
            {
                sessions.TryGetValue(activeSessionId, out selectedSession);
                if (newOutputStates.TryGetValue(activeSessionId, out var hasNewOutput) == true &&
                    hasNewOutput == true)
                {
                    newOutputStates[activeSessionId] = false;
                    outputSnapshot = CreateNewOutputSnapshotLocked();
                }
            }

            if (previousActiveSessionId != tabRegistry.ActiveSessionId)
            {
                CancelPendingInputConfirmationLocked();
            }

            currentColumns = columns;
            currentRows = rows;
            snapshot = tabRegistry.CreateSnapshot();
        }

        WorkspaceChanged?.Invoke(snapshot);
        if (outputSnapshot is not null)
        {
            NewOutputStateChanged?.Invoke(outputSnapshot);
        }

        ResizeEntry(selectedSession, currentColumns, currentRows);

        return true;
    }

    private TerminalTab AddRestoredTab(TerminalWorkspaceTabConfiguration configuration, ShellLaunchSpec automaticShell,
                                       Func<TerminalShellKind, ShellLaunchSpec> shellResolver,
                                       TerminalLaunchProfileQueryResult? restoredProfiles,
                                       out Exception? resolutionFailure)
    {
        ShellLaunchSpec? restoredShell = null;
        resolutionFailure = null;
        try
        {
            if (configuration.LaunchProfileId.IsBuiltInShell == true)
            {
                var shellKind = configuration.LaunchProfileId.ToShellKind();
                var resolved = shellKind == TerminalShellKind.Automatic
                    ? automaticShell
                    : shellResolver(shellKind);
                restoredShell = resolved with { WorkingDirectory = configuration.StartingDirectory };
            }
            else
            {
                if (restoredProfiles?.Status != TerminalLaunchProfileQueryStatus.Succeeded)
                {
                    throw new InvalidOperationException("WSL 배포판 목록을 확인하지 못해 이 탭을 복원하지 못했습니다.");
                }

                var profile = restoredProfiles.Profiles.SingleOrDefault(profile =>
                    profile.ProfileId == configuration.LaunchProfileId);
                if (profile is null)
                {
                    throw new InvalidOperationException("저장된 WSL 배포판이 없어 이 탭을 복원하지 못했습니다.");
                }

                // Keep the existing --cd ~ policy and host working directory, ignoring Windows metadata.
                restoredShell = launchProfileCatalog.Resolve(profile);
            }
        }
        catch (Exception exception) when (IsRecoverableRestoreException(exception) == true)
        {
            resolutionFailure = exception;
        }

        TerminalTab tab;
        TerminalWorkspaceSnapshot snapshot;
        lock (stateLock)
        {
            ThrowIfDisposed();
            tab = tabRegistry.AddRestored(configuration);
            InitializeSessionLifetimeLocked(tab.SessionId);
            CancelPendingInputConfirmationLocked();
            if (restoredShell is not null)
            {
                tabShells.Add(tab.SessionId, restoredShell);
            }

            snapshot = tabRegistry.CreateSnapshot();
        }

        WorkspaceChanged?.Invoke(snapshot);
        return tab;
    }

    private void MarkRestoredTabFailed(TerminalSessionId sessionId, Exception exception)
    {
        TerminalWorkspaceSnapshot snapshot;
        lock (stateLock)
        {
            tabRegistry.SetState(sessionId, TerminalSessionState.Failed);
            snapshot = tabRegistry.CreateSnapshot();
        }

        WorkspaceChanged?.Invoke(snapshot);
        diagnosticLog.Write(DiagnosticLevel.Error, "Terminal", "RestoreSession",
                            "A restored terminal launch profile could not be resolved.", exception);
    }

    private bool UpdateWorkspace(Func<bool> update)
    {
        TerminalWorkspaceSnapshot snapshot;
        lock (stateLock)
        {
            ThrowIfUnavailable();
            if (update() == false)
            {
                return false;
            }

            snapshot = tabRegistry.CreateSnapshot();
        }

        WorkspaceChanged?.Invoke(snapshot);
        return true;
    }

    private void ResizeEntry(SessionEntry? entry, int columns, int rows)
    {
        if (entry is null)
        {
            return;
        }

        try
        {
            entry.Session.Resize(columns, rows);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or ObjectDisposedException)
        {
            MarkFailed(entry.SessionId, entry);
            diagnosticLog.Write(DiagnosticLevel.Warning, "Terminal", "ResizeSession",
                                "A terminal session rejected its resize request.", exception);
        }
    }

    private void MarkFailed(TerminalSessionId sessionId, SessionEntry expectedEntry)
    {
        TerminalWorkspaceSnapshot? snapshot = null;
        lock (stateLock)
        {
            if (sessions.TryGetValue(sessionId, out var currentEntry) == true &&
                ReferenceEquals(currentEntry, expectedEntry) == true && tabRegistry.Contains(sessionId) == true)
            {
                tabRegistry.SetState(sessionId, TerminalSessionState.Failed);
                snapshot = tabRegistry.CreateSnapshot();
            }
        }

        if (snapshot is not null)
        {
            WorkspaceChanged?.Invoke(snapshot);
        }
    }

    internal void SetOutputPaused(TerminalSessionReference session, bool paused)
    {
        lock (stateLock)
        {
            var sessionId = new TerminalSessionId(session.SessionId);
            if (isDisposed == false && sessions.TryGetValue(sessionId, out var entry) == true &&
                entry.SessionReference == session)
            {
                // This only toggles an async read gate; it never waits for process or renderer I/O.
                entry.Session.SetOutputPaused(paused);
            }
        }
    }

    private void OnOutputReceived(SessionEntry expectedEntry, string data)
    {
        TerminalNewOutputStateSnapshot? outputSnapshot = null;
        lock (stateLock)
        {
            if (sessions.TryGetValue(expectedEntry.SessionId, out var currentEntry) == false ||
                ReferenceEquals(currentEntry, expectedEntry) == false)
            {
                return;
            }

            if (data.Length > 0 && tabRegistry.ActiveSessionId != expectedEntry.SessionId &&
                newOutputStates[expectedEntry.SessionId] == false)
            {
                newOutputStates[expectedEntry.SessionId] = true;
                outputSnapshot = CreateNewOutputSnapshotLocked();
            }
        }

        OutputReceived?.Invoke(new TerminalSessionOutput(expectedEntry.SessionReference, data));
        if (outputSnapshot is not null)
        {
            NewOutputStateChanged?.Invoke(outputSnapshot);
        }
    }

    private void OnExited(SessionEntry expectedEntry, uint exitCode)
    {
        TerminalWorkspaceSnapshot snapshot;
        lock (stateLock)
        {
            if (sessions.TryGetValue(expectedEntry.SessionId, out var currentEntry) == false ||
                ReferenceEquals(currentEntry, expectedEntry) == false ||
                tabRegistry.Contains(expectedEntry.SessionId) == false)
            {
                return;
            }

            _ = expectedEntry.CommandLifecycleTracker.TryApply(
                TerminalShellIntegrationSignal.IntegrationLost(expectedEntry.SessionReference), out _);
            expectedEntry.ActiveExecutionId = null;
            expectedEntry.CurrentDirectory = null;
            expectedEntry.CurrentDirectoryObservedAt = null;
            tabRegistry.SetState(expectedEntry.SessionId, TerminalSessionState.Exited, exitCode);
            snapshot = tabRegistry.CreateSnapshot();
        }

        WorkspaceChanged?.Invoke(snapshot);
        SessionExited?.Invoke(new TerminalSessionExit(expectedEntry.SessionReference, exitCode));
    }

    private void OnCommandLifecycleChanged(SessionEntry expectedEntry, TerminalSessionCommandSignal signal)
    {
        TerminalSessionCommandStarted? started = null;
        TerminalSessionCommandFinished? finished = null;
        TerminalCommandCompletion? completion = null;

        lock (stateLock)
        {
            if (sessions.TryGetValue(expectedEntry.SessionId, out var currentEntry) == false ||
                ReferenceEquals(currentEntry, expectedEntry) == false)
            {
                return;
            }

            if (signal.Kind == TerminalSessionCommandSignalKind.IntegrationLost)
            {
                _ = expectedEntry.CommandLifecycleTracker.TryApply(
                    TerminalShellIntegrationSignal.IntegrationLost(expectedEntry.SessionReference), out _);
                expectedEntry.ActiveExecutionId = null;
                expectedEntry.CurrentDirectory = null;
                expectedEntry.CurrentDirectoryObservedAt = null;
                return;
            }

            if (signal.Kind == TerminalSessionCommandSignalKind.Started)
            {
                var accepted = expectedEntry.CommandLifecycleTracker.TryApply(
                    TerminalShellIntegrationSignal.CommandStarted(expectedEntry.SessionReference,
                                                                  signal.ExecutionId), out _);
                if (accepted == false)
                {
                    return;
                }

                expectedEntry.ActiveExecutionId = signal.ExecutionId;
                expectedEntry.CurrentDirectory = null;
                expectedEntry.CurrentDirectoryObservedAt = null;
                started = new TerminalSessionCommandStarted(expectedEntry.SessionReference, signal.ExecutionId);
            }
            else if (signal.Kind == TerminalSessionCommandSignalKind.Finished &&
                     expectedEntry.ActiveExecutionId == signal.ExecutionId)
            {
                if (signal.ExitCode.HasValue == true)
                {
                    var accepted = expectedEntry.CommandLifecycleTracker.TryApply(
                        TerminalShellIntegrationSignal.CommandFinished(expectedEntry.SessionReference,
                                                                       signal.ExecutionId,
                                                                       signal.ExitCode.Value), out completion);
                    if (accepted == false)
                    {
                        return;
                    }
                }
                else
                {
                    // cmd.exe can prove return to its prompt but exposes no dynamic ERRORLEVEL in PROMPT.
                    // Reset the strict completion tracker without inventing a success or failure result.
                    expectedEntry.CommandLifecycleTracker =
                        new TerminalCommandLifecycleTracker(expectedEntry.SessionReference);
                }

                expectedEntry.ActiveExecutionId = null;
                finished = new TerminalSessionCommandFinished(expectedEntry.SessionReference, signal.ExecutionId,
                                                              signal.ExitCode);
            }

            if (signal.Kind == TerminalSessionCommandSignalKind.Ready || finished.HasValue == true)
            {
                expectedEntry.CurrentDirectory = signal.CurrentDirectory;
                expectedEntry.CurrentDirectoryObservedAt = signal.CurrentDirectory is null
                    ? null : currentTime();
            }
        }

        if (started.HasValue == true)
        {
            CommandStarted?.Invoke(started.Value);
        }

        if (finished.HasValue == true)
        {
            CommandFinished?.Invoke(finished.Value);
        }

        if (completion is not null)
        {
            CommandCompleted?.Invoke(completion);
        }
    }

    internal bool IsCurrentSession(TerminalSessionReference session)
    {
        lock (stateLock)
        {
            if (isDisposed == true)
            {
                return false;
            }

            var sessionId = new TerminalSessionId(session.SessionId);
            if (sessions.TryGetValue(sessionId, out var entry) == false)
            {
                return false;
            }

            return entry.SessionReference == session;
        }
    }

    private TerminalConfirmationToken CreateConfirmationTokenLocked(TerminalSessionId sessionId)
    {
        if (sessionGenerations.TryGetValue(sessionId, out var generation) == false)
        {
            throw new InvalidOperationException("The terminal session lifetime is unavailable.");
        }

        var requestId = confirmationRequestIdFactory();
        var session = new TerminalSessionReference(sessionId.Value, generation);
        return new TerminalConfirmationToken(requestId, session);
    }

    private bool TryConsumeConfirmationLocked(TerminalConfirmationResponse response, ConfirmationKind expectedKind,
                                              out string? clipboardText)
    {
        clipboardText = null;
        if (pendingConfirmation is null || pendingConfirmation.Kind != expectedKind)
        {
            return false;
        }

        var sessionId = new TerminalSessionId(response.Token.Session.SessionId);
        if (sessionGenerations.TryGetValue(sessionId, out var generation) == false)
        {
            return false;
        }

        var currentSession = new TerminalSessionReference(sessionId.Value, generation);
        if (response.CanApplyTo(pendingConfirmation.Token, currentSession) == false)
        {
            return false;
        }

        if ((expectedKind == ConfirmationKind.Paste || expectedKind == ConfirmationKind.PathDrop) &&
            tabRegistry.ActiveSessionId != sessionId)
        {
            pendingConfirmation = null;
            return false;
        }

        clipboardText = pendingConfirmation.InputText;
        pendingConfirmation = null;
        return true;
    }

    private void InitializeSessionLifetimeLocked(TerminalSessionId sessionId)
    {
        sessionGenerations.Add(sessionId, 1);
        newOutputStates.Add(sessionId, false);
    }

    private void AdvanceSessionLifetimeLocked(TerminalSessionId sessionId)
    {
        if (sessionGenerations.TryGetValue(sessionId, out var generation) == false)
        {
            throw new InvalidOperationException("The terminal session lifetime is unavailable.");
        }

        sessionGenerations[sessionId] = checked(generation + 1);
        newOutputStates[sessionId] = false;
        CancelPendingConfirmationForSessionLocked(sessionId);
    }

    private void CancelPendingConfirmationForSessionLocked(TerminalSessionId sessionId)
    {
        if (pendingConfirmation?.Token.Session.SessionId == sessionId.Value)
        {
            pendingConfirmation = null;
        }
    }

    private void CancelPendingInputConfirmationLocked()
    {
        if (pendingConfirmation?.Kind is ConfirmationKind.Paste or ConfirmationKind.PathDrop)
        {
            pendingConfirmation = null;
        }
    }

    private static TerminalPathDropPreparationResult PathDropFailed(string message)
    {
        return new TerminalPathDropPreparationResult(null, message);
    }

    private TerminalNewOutputStateSnapshot CreateNewOutputSnapshotLocked()
    {
        var states = sessionGenerations.Select(pair =>
            new TerminalSessionNewOutputState(new TerminalSessionReference(pair.Key.Value, pair.Value),
                                              newOutputStates[pair.Key]));
        return new TerminalNewOutputStateSnapshot(states);
    }

    private async Task DisposeSessionAsync(SessionEntry? entry, TimeSpan timeout, string operation)
    {
        if (entry is null)
        {
            return;
        }

        await DisposeSessionAsync(entry.Session, entry.SessionId, timeout, operation)
            .ConfigureAwait(false);
    }

    private async Task DisposeUnregisteredSessionAsync(ITerminalSession session)
    {
        await DisposeSessionAsync(session, null, sessionCloseTimeout, "FailedSessionStart").ConfigureAwait(false);
    }

    private async Task DisposeSessionAsync(ITerminalSession session, TerminalSessionId? sessionId, TimeSpan timeout,
                                           string operation)
    {
        var disposeTask = session.DisposeAsync().AsTask();
        try
        {
            await disposeTask.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Terminal", operation,
                                $"Terminal session {sessionId?.ToString() ?? "unregistered"} exceeded its cleanup deadline.",
                                exception);
            ObserveLateCleanup(disposeTask, operation);
        }
        catch (Exception exception) when (
            exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Terminal", operation,
                                $"Terminal session {sessionId?.ToString() ?? "unregistered"} cleanup failed.",
                                exception);
        }
    }

    private void ObserveLateCleanup(Task cleanup, string operation)
    {
        _ = cleanup.ContinueWith(completedTask => diagnosticLog.Write(DiagnosticLevel.Warning, "Terminal", operation,
                                                                      "A terminal session cleanup task failed after its deadline.",
                                                                      completedTask.Exception),
                                 CancellationToken.None,
                                 TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                                 TaskScheduler.Default);
    }

    private static void Detach(SessionEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        entry.Session.OutputReceived -= entry.OutputHandler;
        entry.Session.Exited -= entry.ExitHandler;
        entry.Session.CommandLifecycleChanged -= entry.CommandLifecycleHandler;
    }

    private void ThrowIfUnavailable()
    {
        ThrowIfDisposed();
        if (isStarted == false)
        {
            throw new InvalidOperationException("The terminal workspace has not started.");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
    }

    private static void ValidateSize(int columns, int rows)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
    }

    private static TimeSpan ValidateTimeout(TimeSpan timeout, string parameterName)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }

        return timeout;
    }

    private static bool IsRecoverableRestoreException(Exception exception)
    {
        return exception is ArgumentException or
               IOException or
               InvalidOperationException or
               NotSupportedException or
               UnauthorizedAccessException or
               System.ComponentModel.Win32Exception;
    }

    private static bool IsRecoverableLaunchException(Exception exception)
    {
        return IsRecoverableRestoreException(exception) || exception is ObjectDisposedException;
    }

    private static TerminalLaunchProfile? CreateBuiltInProfile(TerminalShellKind? shellKind)
    {
        if (shellKind is null)
        {
            return null;
        }

        var displayName = shellKind.Value switch
        {
            TerminalShellKind.Automatic => "Default shell",
            TerminalShellKind.Pwsh => "PowerShell 7",
            TerminalShellKind.PowerShell => "Windows PowerShell",
            TerminalShellKind.Cmd => "Command Prompt",
            _ => throw new ArgumentOutOfRangeException(nameof(shellKind), shellKind,
                                                       "The terminal shell kind is not supported."),
        };
        return TerminalLaunchProfile.CreateBuiltIn(shellKind.Value, displayName);
    }

    private sealed class SessionEntry
    {
        internal SessionEntry(TerminalSessionId sessionId, ITerminalSession session,
                              TerminalSessionReference sessionReference)
        {
            SessionId = sessionId;
            Session = session;
            SessionReference = sessionReference;
            CommandLifecycleTracker = new TerminalCommandLifecycleTracker(sessionReference);
        }

        internal TerminalSessionId SessionId { get; }

        internal ITerminalSession Session { get; }

        internal TerminalSessionReference SessionReference { get; }

        internal TerminalCommandLifecycleTracker CommandLifecycleTracker { get; set; }

        internal TerminalCommandExecutionId? ActiveExecutionId { get; set; }

        internal string? CurrentDirectory { get; set; }

        internal DateTimeOffset? CurrentDirectoryObservedAt { get; set; }

        internal Action<string>? OutputHandler { get; set; }

        internal Action<uint>? ExitHandler { get; set; }

        internal Action<TerminalSessionCommandSignal>? CommandLifecycleHandler { get; set; }
    }

    private enum ConfirmationKind
    {
        Close,
        Paste,
        PathDrop,
    }

    private sealed record PendingConfirmation(TerminalConfirmationToken Token, ConfirmationKind Kind,
                                              string? InputText);
}
