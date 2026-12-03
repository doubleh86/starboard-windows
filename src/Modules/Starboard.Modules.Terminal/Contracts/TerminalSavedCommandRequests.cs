namespace Starboard.Modules.Terminal.Contracts;

internal sealed record TerminalSavedCommandCreateRequest(Guid RequestId, string? Name, string? Text,
                                                         long? ExpectedRevision = null)
{
    public override string ToString()
    {
        return nameof(TerminalSavedCommandCreateRequest);
    }
}

internal sealed record TerminalSavedCommandUpdateRequest(Guid RequestId, Guid Id, long ExpectedRevision,
                                                         string? Name, string? Text)
{
    public override string ToString()
    {
        return nameof(TerminalSavedCommandUpdateRequest);
    }
}

internal sealed record TerminalSavedCommandDeleteRequest(Guid RequestId, Guid Id, long ExpectedRevision);

internal sealed record TerminalSavedCommandLookupRequest(Guid RequestId, Guid Id, long ExpectedRevision);

internal enum TerminalSavedCommandOperation
{
    List,
    Create,
    Update,
    Delete,
    Copy,
    Paste,
    Input,
}

internal sealed record TerminalSavedCommandRendererRequest(TerminalSavedCommandOperation Operation, Guid RequestId,
                                                            Guid RendererInstanceId, Guid Id = default,
                                                            long ExpectedRevision = 0, string? Name = null,
                                                            string? Text = null, TerminalSessionReference? Session = null)
{
    public override string ToString()
    {
        return $"{nameof(TerminalSavedCommandRendererRequest)}: {Operation}";
    }
}

internal enum TerminalSavedCommandStatus
{
    Succeeded,
    RevisionConflict,
    NotFound,
    LimitReached,
    InvalidName,
    InvalidText,
    InvalidFile,
    FutureSchema,
    StorageUnavailable,
    RevisionLimitReached,
    ClipboardFailed,
    TargetChanged,
}

internal sealed record TerminalSavedCommandResult(Guid RequestId, TerminalSavedCommandStatus Status,
                                                  TerminalSavedCommandsSnapshot? Snapshot);

internal sealed record TerminalSavedCommandLookupResult(Guid RequestId, TerminalSavedCommandStatus Status,
                                                        string? Text)
{
    public override string ToString()
    {
        return $"{nameof(TerminalSavedCommandLookupResult)}: {Status}";
    }
}
