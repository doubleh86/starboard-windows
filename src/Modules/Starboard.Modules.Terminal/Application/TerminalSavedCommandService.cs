using Starboard.Modules.Terminal.Contracts;

namespace Starboard.Modules.Terminal.Application;

internal sealed class TerminalSavedCommandService(ITerminalSavedCommandStore store)
{
    internal async Task<TerminalSavedCommandResult> ListAsync(Guid requestId, CancellationToken cancellationToken)
    {
        var result = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
        return new TerminalSavedCommandResult(requestId, result.Status, result.Snapshot);
    }

    internal Task<TerminalSavedCommandResult> CreateAsync(TerminalSavedCommandCreateRequest request,
                                                          CancellationToken cancellationToken)
    {
        return MutateAsync(request.RequestId, request.ExpectedRevision,
                           items => Create(items, request), cancellationToken);
    }

    internal Task<TerminalSavedCommandResult> UpdateAsync(TerminalSavedCommandUpdateRequest request,
                                                          CancellationToken cancellationToken)
    {
        return MutateAsync(request.RequestId, request.ExpectedRevision,
                           items => Update(items, request), cancellationToken);
    }

    internal Task<TerminalSavedCommandResult> DeleteAsync(TerminalSavedCommandDeleteRequest request,
                                                          CancellationToken cancellationToken)
    {
        return MutateAsync(request.RequestId, request.ExpectedRevision,
                           items => items.RemoveAll(item => item.Id == request.Id) == 0
                               ? TerminalSavedCommandStatus.NotFound
                               : TerminalSavedCommandStatus.Succeeded,
                           cancellationToken);
    }

    internal async Task<TerminalSavedCommandLookupResult> ResolveAsync(TerminalSavedCommandLookupRequest request,
                                                                       CancellationToken cancellationToken)
    {
        var result = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (result.Status != TerminalSavedCommandStatus.Succeeded || result.Snapshot is not { } snapshot)
        {
            return new TerminalSavedCommandLookupResult(request.RequestId, result.Status, null);
        }

        if (snapshot.Revision != request.ExpectedRevision)
        {
            return new TerminalSavedCommandLookupResult(request.RequestId, TerminalSavedCommandStatus.RevisionConflict,
                                                        null);
        }

        var item = snapshot.Items.FirstOrDefault(item => item.Id == request.Id);
        if (item is null)
        {
            return new TerminalSavedCommandLookupResult(request.RequestId, TerminalSavedCommandStatus.NotFound, null);
        }

        if (TerminalSavedCommandValidator.IsValidText(item.Text) == false)
        {
            return new TerminalSavedCommandLookupResult(request.RequestId, TerminalSavedCommandStatus.InvalidText, null);
        }

        return new TerminalSavedCommandLookupResult(request.RequestId, TerminalSavedCommandStatus.Succeeded, item.Text);
    }

    private async Task<TerminalSavedCommandResult> MutateAsync(
        Guid requestId, long? expectedRevision, Func<List<TerminalSavedCommand>, TerminalSavedCommandStatus> mutate,
        CancellationToken cancellationToken)
    {
        var result = await store.MutateAsync(expectedRevision, mutate, cancellationToken).ConfigureAwait(false);
        return new TerminalSavedCommandResult(requestId, result.Status, result.Snapshot);
    }

    private static TerminalSavedCommandStatus Create(List<TerminalSavedCommand> items,
                                                     TerminalSavedCommandCreateRequest request)
    {
        if (items.Count >= TerminalSavedCommandsContract.MaximumItems)
        {
            return TerminalSavedCommandStatus.LimitReached;
        }

        var status = TerminalSavedCommandValidator.Validate(request.Name, request.Text, out var name);
        if (status == TerminalSavedCommandStatus.Succeeded)
        {
            items.Add(new TerminalSavedCommand(Guid.NewGuid(), name, request.Text!));
        }

        return status;
    }

    private static TerminalSavedCommandStatus Update(List<TerminalSavedCommand> items,
                                                     TerminalSavedCommandUpdateRequest request)
    {
        var index = items.FindIndex(item => item.Id == request.Id);
        if (index < 0)
        {
            return TerminalSavedCommandStatus.NotFound;
        }

        var status = TerminalSavedCommandValidator.Validate(request.Name, request.Text, out var name);
        if (status == TerminalSavedCommandStatus.Succeeded)
        {
            items[index] = new TerminalSavedCommand(request.Id, name, request.Text!);
        }

        return status;
    }
}
