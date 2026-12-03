using System.Text.Json;
using Starboard.Modules.Terminal.Application;
using Starboard.Modules.Terminal.Contracts;
using Starboard.Modules.Terminal.Presentation;

namespace Starboard.Modules.Terminal.Tests;

[TestClass]
public sealed class TerminalCrtAppearanceTests
{
    [TestMethod]
    [DataRow("initialize", true)]
    [DataRow("initialize", false)]
    [DataRow("apply-appearance", true)]
    [DataRow("apply-appearance", false)]
    public void AppearanceSnapshotAndPayloadPreservesEffectsAndPalette(string type, bool useCrtEffects)
    {
        var palette = Enumerable.Repeat("#808080", 16).ToArray();
        var theme = new TerminalTheme("#070D09", "#A8DFB4", "#63846C", "#30F66C", "#30F66C", "#1D4C2D", palette)
        {
            UseCrtEffects = useCrtEffects,
        };
        var appearance = new TerminalAppearanceSettings("Cascadia Mono", 14, theme);

        var snapshot = TerminalView.CreateAppearanceSnapshot(appearance);
        palette[0] = "#ffffff";
        var json = RendererProtocol.SerializeAppearanceMessage(type, snapshot);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var payload = root.GetProperty("payload");
        var serializedTheme = payload.GetProperty("theme");

        Assert.AreEqual(type, root.GetProperty("type").GetString());
        Assert.IsFalse(root.TryGetProperty("sessionId", out _));
        Assert.AreEqual("Cascadia Mono", payload.GetProperty("fontFamily").GetString());
        Assert.AreEqual(14, payload.GetProperty("fontSize").GetDouble());
        Assert.AreEqual(useCrtEffects, serializedTheme.GetProperty("useCrtEffects").GetBoolean());
        Assert.AreEqual("#070D09", serializedTheme.GetProperty("canvas").GetString());
        Assert.AreEqual("#A8DFB4", serializedTheme.GetProperty("foreground").GetString());
        Assert.AreEqual(16, serializedTheme.GetProperty("ansiPalette").GetArrayLength());
        Assert.AreEqual("#808080", serializedTheme.GetProperty("ansiPalette")[0].GetString());
    }

    [TestMethod]
    public void AppearanceStateLiveRollbackAndReconnectPreservesEffectsRequest()
    {
        var palette = Enumerable.Repeat("#808080", 16).ToArray();
        var flatTheme = new TerminalTheme("#111111", "#eeeeee", "#999999", "#00aaff", "#eeeeee", "#444444", palette);
        var flat = new TerminalAppearanceSettings("Cascadia Mono", 14, flatTheme);
        var crt = flat with { Theme = flatTheme with { UseCrtEffects = true } };
        var state = new TerminalAppearanceState(flat);

        Assert.IsFalse(state.MarkRendererReady().Theme.UseCrtEffects);
        Assert.IsTrue(state.Update(crt)!.Theme.UseCrtEffects);
        Assert.IsFalse(state.Update(flat)!.Theme.UseCrtEffects);
        state.MarkRendererUnavailable();
        Assert.IsNull(state.Update(crt));
        Assert.IsTrue(state.MarkRendererReady().Theme.UseCrtEffects);
    }
}
