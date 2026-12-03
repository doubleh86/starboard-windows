using Starboard.Modules.Terminal.Contracts;

namespace Starboard.Modules.Terminal.Tests;

[TestClass]
public sealed class TerminalThemeContractTests
{
    [TestMethod]
    public void ConstructorAndDeconstructionWithOriginalArgumentsKeepFlatPresentation()
    {
        var palette = Enumerable.Repeat("#808080", 16).ToArray();
        var theme = new TerminalTheme("#101216", "#E6E8EC", "#979DA8", "#62D6E8", "#E6E8EC", "#294B5A", palette);

        var (canvas, foreground, muted, accent, cursor, selection, ansiPalette) = theme;

        Assert.IsFalse(theme.UseCrtEffects);
        Assert.AreEqual("#101216", canvas);
        Assert.AreEqual("#E6E8EC", foreground);
        Assert.AreEqual("#979DA8", muted);
        Assert.AreEqual("#62D6E8", accent);
        Assert.AreEqual("#E6E8EC", cursor);
        Assert.AreEqual("#294B5A", selection);
        Assert.AreSame(palette, ansiPalette);
    }

    [TestMethod]
    public void WithCrtEffectsPreservesOptInAndCanRestoreFlatSnapshot()
    {
        var palette = Enumerable.Repeat("#808080", 16).ToArray();
        var flat = new TerminalTheme("#101216", "#E6E8EC", "#979DA8", "#62D6E8", "#E6E8EC", "#294B5A", palette);
        var crt = flat with { UseCrtEffects = true };
        var copy = crt with { };
        var restored = copy with { UseCrtEffects = false };

        Assert.IsFalse(flat.UseCrtEffects);
        Assert.IsTrue(copy.UseCrtEffects);
        Assert.AreNotEqual(flat, crt);
        Assert.AreEqual(crt, copy);
        Assert.AreEqual(flat, restored);
    }
}
