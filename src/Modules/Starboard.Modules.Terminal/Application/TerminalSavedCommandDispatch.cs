using Starboard.Modules.Terminal.Contracts;

namespace Starboard.Modules.Terminal.Application;

internal sealed class TerminalSavedCommandDispatch(TerminalSavedCommandService service)
{
    private readonly HashSet<Guid> requestIds = [];
    private PasteAuthorization? pasteAuthorization;
    private long pasteSequence;

    internal void ResetRenderer()
    {
        requestIds.Clear();
        pasteAuthorization = null;
        pasteSequence++;
    }

    internal async Task ExecuteAsync(TerminalSavedCommandRendererRequest request, Func<bool> canRespond,
                                     Func<bool> canPaste, Func<string, bool> tryCopy,
                                     Action<TerminalSavedCommandResult> respond, Action<string> sendPaste,
                                     CancellationToken cancellationToken)
    {
        if (IsCurrent() == false || requestIds.Add(request.RequestId) == false)
        {
            return;
        }

        if (request.Operation is TerminalSavedCommandOperation.Create or TerminalSavedCommandOperation.Update or
            TerminalSavedCommandOperation.Delete or TerminalSavedCommandOperation.Paste)
        {
            pasteAuthorization = null;
            pasteSequence++;
        }

        var sequence = pasteSequence;
        try
        {
            if (request.Operation is TerminalSavedCommandOperation.Copy or TerminalSavedCommandOperation.Paste)
            {
                await DeliverAsync();
                return;
            }

            var result = await ChangeListAsync(request, cancellationToken);
            if (IsCurrent() == true)
            {
                respond(result);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested == true)
        {
            ResetCancelledPaste();
        }

        bool IsCurrent()
        {
            return cancellationToken.IsCancellationRequested == false && canRespond() == true;
        }

        bool IsPasteCurrent()
        {
            return IsCurrent() == true && sequence == pasteSequence && canPaste() == true;
        }

        void ResetCancelledPaste()
        {
            if (pasteAuthorization?.RequestId == request.RequestId && sequence == pasteSequence)
            {
                pasteAuthorization = null;
            }
        }

        async Task DeliverAsync()
        {
            var isPaste = request.Operation == TerminalSavedCommandOperation.Paste;
            if (isPaste == true && IsPasteCurrent() == false)
            {
                RespondWithStatus(TerminalSavedCommandStatus.TargetChanged);
                return;
            }

            var lookup = new TerminalSavedCommandLookupRequest(request.RequestId, request.Id, request.ExpectedRevision);
            var result = await service.ResolveAsync(lookup, cancellationToken);
            if (IsCurrent() == false)
            {
                return;
            }

            if (isPaste == true && IsPasteCurrent() == false)
            {
                RespondWithStatus(TerminalSavedCommandStatus.TargetChanged);
            }
            else if (result.Status != TerminalSavedCommandStatus.Succeeded || result.Text is not { } text)
            {
                RespondWithStatus(result.Status);
            }
            else if (isPaste == false)
            {
                RespondWithStatus(tryCopy(text) == true ? TerminalSavedCommandStatus.Succeeded :
                                                         TerminalSavedCommandStatus.ClipboardFailed);
            }
            else if (request.Session is { } session)
            {
                pasteAuthorization = new PasteAuthorization(request.RequestId, request.RendererInstanceId, session, IsPasteCurrent);
                sendPaste(text);
            }
        }

        void RespondWithStatus(TerminalSavedCommandStatus status)
        {
            if (IsCurrent() == true)
            {
                respond(new TerminalSavedCommandResult(request.RequestId, status, null));
            }
        }
    }

    internal bool TryConsumePaste(TerminalSavedCommandRendererRequest request)
    {
        if (pasteAuthorization is not { } authorization || authorization.RequestId != request.RequestId ||
            authorization.RendererInstanceId != request.RendererInstanceId || authorization.Session != request.Session)
        {
            return false;
        }

        pasteAuthorization = null;
        return authorization.IsCurrent();
    }

    private Task<TerminalSavedCommandResult> ChangeListAsync(TerminalSavedCommandRendererRequest request,
                                                           CancellationToken cancellationToken)
    {
        return request.Operation switch
        {
            TerminalSavedCommandOperation.List => service.ListAsync(request.RequestId, cancellationToken),
            TerminalSavedCommandOperation.Create => service.CreateAsync(
                new TerminalSavedCommandCreateRequest(request.RequestId, request.Name, request.Text, request.ExpectedRevision),
                cancellationToken),
            TerminalSavedCommandOperation.Update => service.UpdateAsync(
                new TerminalSavedCommandUpdateRequest(request.RequestId, request.Id, request.ExpectedRevision, request.Name, request.Text),
                cancellationToken),
            TerminalSavedCommandOperation.Delete => service.DeleteAsync(
                new TerminalSavedCommandDeleteRequest(request.RequestId, request.Id, request.ExpectedRevision), cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(request)),
        };
    }

    private sealed record PasteAuthorization(Guid RequestId, Guid RendererInstanceId, TerminalSessionReference Session,
                                             Func<bool> IsCurrent);
}
