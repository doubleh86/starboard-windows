namespace Starboard.Modules.Preferences.Contracts;

public sealed record ThemeDefinition(string Name, string Canvas, string Foreground, string Muted, string Accent,
                                     string Cursor, string Selection, IReadOnlyList<string> AnsiPalette)
{
    /// <summary>
    /// Requests subtle static scanlines and text glow within the terminal viewport.
    /// Defaults to flat presentation. Unsupported renderers retain the palette without either effect.
    /// </summary>
    public bool UseCrtEffects { get; init; }
}
