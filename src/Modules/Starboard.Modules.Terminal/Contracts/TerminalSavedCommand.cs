namespace Starboard.Modules.Terminal.Contracts;

internal static class TerminalSavedCommandsContract
{
    internal const int CurrentSchemaVersion = 1;
    internal const int MaximumItems = 50;
    internal const int MaximumNameCharacters = 80;
    internal const int MaximumTextCharacters = 2_048;
    internal const long MaximumRevision = 9_007_199_254_740_991;
}

internal sealed class TerminalSavedCommandsSnapshot
{
    internal TerminalSavedCommandsSnapshot(long revision, IReadOnlyList<TerminalSavedCommand> items)
    {
        Revision = revision;
        Items = Array.AsReadOnly(items.ToArray());
    }

    internal long Revision { get; }

    internal IReadOnlyList<TerminalSavedCommand> Items { get; }
}

internal sealed record TerminalSavedCommand(Guid Id, string Name, string Text)
{
    public override string ToString()
    {
        return nameof(TerminalSavedCommand);
    }
}
