namespace Starboard.Modules.Terminal.Contracts;

/// <summary>Optional presentation controls on the existing terminal surface, independent of its session lifetime.</summary>
public interface ITerminalPanelPresentation
{
    event EventHandler? DockRequested;

    void SetDisplayMode(TerminalPanelDisplayMode mode);

    void InvalidateClientLayout();

    void SynchronizeClientLayout();
}
