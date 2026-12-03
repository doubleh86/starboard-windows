using Starboard.Modules.Terminal.Contracts;

namespace Starboard.Modules.Terminal.Application;

internal sealed record TerminalSavedCommandStoreResult(TerminalSavedCommandStatus Status,
                                                       TerminalSavedCommandsSnapshot? Snapshot);

internal interface ITerminalSavedCommandStore
{
    Task<TerminalSavedCommandStoreResult> LoadAsync(CancellationToken cancellationToken);

    Task<TerminalSavedCommandStoreResult> MutateAsync(
        long? expectedRevision, Func<List<TerminalSavedCommand>, TerminalSavedCommandStatus> mutate,
        CancellationToken cancellationToken);
}
