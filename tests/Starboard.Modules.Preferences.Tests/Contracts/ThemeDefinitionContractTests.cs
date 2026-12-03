using System.Text.Json;
using Starboard.Modules.Preferences.Application;
using Starboard.Modules.Preferences.Contracts;

namespace Starboard.Modules.Preferences.Tests.Contracts;

[TestClass]
public sealed class ThemeDefinitionContractTests
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public void ConstructorAndDeconstructionWithOriginalArgumentsKeepFlatPresentation()
    {
        var palette = Enumerable.Repeat("#808080", 16).ToArray();
        var theme = new ThemeDefinition("Custom", "#101216", "#E6E8EC", "#979DA8", "#62D6E8",
                                        "#E6E8EC", "#294B5A", palette);

        var (name, canvas, foreground, muted, accent, cursor, selection, ansiPalette) = theme;

        Assert.IsFalse(theme.UseCrtEffects);
        Assert.AreEqual("Custom", name);
        Assert.AreEqual("#101216", canvas);
        Assert.AreEqual("#E6E8EC", foreground);
        Assert.AreEqual("#979DA8", muted);
        Assert.AreEqual("#62D6E8", accent);
        Assert.AreEqual("#E6E8EC", cursor);
        Assert.AreEqual("#294B5A", selection);
        Assert.AreSame(palette, ansiPalette);
    }

    [TestMethod]
    [DataRow("Dark")]
    [DataRow("Light")]
    [DataRow("One Dark")]
    [DataRow("Tokyo Night")]
    public void GetThemeWithExistingNameKeepsEffectsOff(string name)
    {
        var theme = PreferencesModule.GetTheme(name);

        Assert.AreEqual(name, theme.Name);
        Assert.IsFalse(theme.UseCrtEffects);
    }

    [TestMethod]
    [DataRow("{}", "Tokyo Night")]
    [DataRow("{\"schemaVersion\":1,\"theme\":\"Dark\"}", "Dark")]
    [DataRow("{\"theme\":\"Unknown\"}", "Tokyo Night")]
    public void NormalizeDefaultAndLegacySettingsResolvesFlatTheme(string json, string expectedTheme)
    {
        var candidate = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
        var settings = SettingsValidator.Normalize(candidate);
        var theme = PreferencesModule.GetTheme(settings.Theme);

        Assert.AreEqual(expectedTheme, settings.Theme);
        Assert.AreEqual(expectedTheme, theme.Name);
        Assert.IsFalse(theme.UseCrtEffects);
    }

    [TestMethod]
    public void GetThemeWithUnknownNameFallsBackToFlatTokyoNight()
    {
        var theme = PreferencesModule.GetTheme("Unknown");

        Assert.AreEqual("Tokyo Night", theme.Name);
        Assert.IsFalse(theme.UseCrtEffects);
    }

    [TestMethod]
    public void WithCrtEffectsPreservesOptInAndCanRestoreFlatSnapshot()
    {
        var flat = PreferencesModule.GetTheme("Dark");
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
