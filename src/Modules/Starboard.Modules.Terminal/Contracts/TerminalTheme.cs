namespace Starboard.Modules.Terminal.Contracts;

public sealed record TerminalTheme(string Canvas, string Foreground, string Muted, string Accent, string Cursor,
                                   string Selection, IReadOnlyList<string> AnsiPalette)
{
    /// <summary>
    /// Requests subtle static scanlines and text glow within the terminal viewport.
    /// Defaults to flat presentation. Unsupported renderers retain the palette without either effect.
    /// </summary>
    public bool UseCrtEffects { get; init; }
}
