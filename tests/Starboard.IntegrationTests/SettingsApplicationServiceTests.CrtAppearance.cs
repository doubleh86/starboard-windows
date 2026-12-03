using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Starboard.Modules.DesktopIntegration.Infrastructure;
using Starboard.Modules.Preferences;
using Starboard.Modules.Preferences.Contracts;
using Starboard.Modules.Terminal.Contracts;
using Starboard.Modules.Terminal.Application;
using Starboard.Modules.Terminal.Presentation;
using Starboard.Windows.Composition;
using Starboard.Windows.Shell;

namespace Starboard.IntegrationTests;

public sealed partial class SettingsApplicationServiceTests
{
    [TestMethod]
    [DataRow("Dark")]
    [DataRow("Light")]
    [DataRow("One Dark")]
    [DataRow("Tokyo Night")]
    public async Task ApplyValidatedAsyncCatalogRoundTripRestoresSavedRendererAppearance(string flatName)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"starboard-crt-integration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "settings.json");
            var preferences = new PreferencesModule(new NullDiagnosticLog(), path);
            var previous = new AppSettings { Theme = flatName };
            await preferences.SaveAsync(previous, CancellationToken.None);
            var terminal = new SessionPreservingTerminalRuntime(previous);
            var sessions = terminal.Sessions.ToArray();
            var state = new TerminalAppearanceState(SettingsApplicationService.ToTerminalSettings(previous).Appearance);
            _ = state.MarkRendererReady();
            using var service = CreateService(previous,
                                              settings =>
                                              {
                                                  var delivery = state.Update(settings.Appearance);
                                                  Assert.IsNotNull(delivery);
                                                  AssertCatalogPayload(settings.Appearance.Theme, delivery, "apply-appearance");
                                                  return terminal.ApplySettings(settings);
                                              },
                                              settings => DesktopApplied(settings, previous),
                                              preferences.SaveAsync);

            foreach (var name in new[] { "CRT Green", flatName, "CRT Green" })
            {
                var requested = previous with { Theme = name };
                var result = await service.ApplyValidatedAsync(requested, CancellationToken.None);
                var reloaded = await new PreferencesModule(new NullDiagnosticLog(), path).LoadAsync(CancellationToken.None);
                var startup = SettingsApplicationService.ToTerminalOptions(reloaded.Settings);
                var catalog = PreferencesModule.GetTheme(name);

                Assert.AreEqual(PreferenceApplyStatus.Applied, result.Status);
                Assert.AreEqual(requested, reloaded.Settings);
                Assert.IsFalse(reloaded.UsedDefaults);
                Assert.IsNull(reloaded.RecoveryMessage);
                AssertThemeMatches(catalog, startup.Theme);
                AssertThemeMatches(catalog, state.Current.Theme);
                Assert.AreEqual(name == "CRT Green", startup.Theme.UseCrtEffects);
                var startupAppearance = new TerminalAppearanceSettings(startup.FontFamily, startup.FontSize, startup.Theme);
                AssertCatalogPayload(startup.Theme, startupAppearance, "initialize");
                state.MarkRendererUnavailable();
                var reconnected = state.MarkRendererReady();
                AssertCatalogPayload(startup.Theme, reconnected, "initialize");
                CollectionAssert.AreEqual(sessions, terminal.Sessions.ToArray());
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ToTerminalOptionsPreservesExplicitThemeIndependentOfName(bool useCrtEffects)
    {
        var settings = new AppSettings { Theme = "Dark", RestoreWorkspaceOnLaunch = true };
        var theme = CreateCrtTheme() with { Name = "Fixture", UseCrtEffects = useCrtEffects };

        var options = SettingsApplicationService.ToTerminalOptions(settings, theme);
        var live = SettingsApplicationService.ToTerminalSettings(settings, theme);

        AssertThemeMatches(theme, options.Theme);
        Assert.AreEqual(live.Appearance.Theme, options.Theme);
        Assert.AreEqual(settings.FontFamily, options.FontFamily);
        Assert.AreEqual(settings.FontSize, options.FontSize);
        Assert.AreEqual(settings.ShellExecutable, options.ShellExecutable);
        Assert.IsTrue(options.RestoreWorkspaceOnLaunch);
    }

    [TestMethod]
    [DataRow("Dark")]
    [DataRow("Light")]
    [DataRow("One Dark")]
    [DataRow("Tokyo Night")]
    [DataRow("Unknown")]
    public void ToTerminalOptionsPreservesExistingThemesAndFlatFallback(string name)
    {
        var options = SettingsApplicationService.ToTerminalOptions(new AppSettings { Theme = name });
        var expectedName = name == "Unknown" ? "Tokyo Night" : name;

        AssertThemeMatches(PreferencesModule.GetTheme(expectedName), options.Theme);
        Assert.IsFalse(options.Theme.UseCrtEffects);
    }

    [TestMethod]
    [DataRow("Dark")]
    [DataRow("Light")]
    [DataRow("One Dark")]
    [DataRow("Tokyo Night")]
    public async Task ApplyValidatedAsyncCrtRoundTripPreservesSessionState(string flatName)
    {
        var previous = new AppSettings { Theme = flatName };
        var requested = previous with { Theme = "CRT Green" };
        var terminal = new SessionPreservingTerminalRuntime(previous, PreferencesModule.GetTheme(previous.Theme));
        var sessions = terminal.Sessions.ToArray();
        var appearances = new List<TerminalTheme>();
        var hostThemes = new List<ThemeDefinition>();
        using var service = CreateService(previous,
                                          settings =>
                                          {
                                              appearances.Add(settings.Appearance.Theme);
                                              return terminal.ApplySettings(settings);
                                          },
                                          settings => DesktopApplied(settings, previous),
                                          applyHost: settings => hostThemes.Add(PreferencesModule.GetTheme(settings.Theme)),
                                          resolveTheme: PreferencesModule.GetTheme);

        var applied = await service.ApplyValidatedAsync(requested, CancellationToken.None);
        var restored = await service.ApplyValidatedAsync(previous, CancellationToken.None);

        Assert.AreEqual(PreferenceApplyStatus.Applied, applied.Status);
        Assert.AreEqual(requested, applied.PersistedSettings);
        Assert.AreEqual(requested, applied.EffectiveSettings);
        Assert.AreEqual(PreferenceApplyStatus.Applied, restored.Status);
        Assert.AreEqual(previous, service.PersistedSettings);
        Assert.AreEqual(previous, service.EffectiveSettings);
        Assert.HasCount(2, appearances);
        Assert.HasCount(2, hostThemes);
        AssertThemeMatches(PreferencesModule.GetTheme("CRT Green"), appearances[0]);
        AssertThemeMatches(PreferencesModule.GetTheme(flatName), appearances[1]);
        Assert.IsTrue(appearances[0].UseCrtEffects);
        Assert.IsFalse(appearances[1].UseCrtEffects);
        AssertThemeMatches(hostThemes[0], appearances[0]);
        AssertThemeMatches(hostThemes[1], appearances[1]);
        CollectionAssert.AreEqual(sessions, terminal.Sessions.ToArray());
        Assert.AreSame(sessions[0], terminal.Sessions[0]);
        Assert.AreSame(sessions[1], terminal.Sessions[1]);
        Assert.AreEqual(101, terminal.Sessions[0].ProcessId);
        Assert.AreEqual("C:\\First", terminal.Sessions[0].WorkingDirectory);
        Assert.AreEqual(202, terminal.Sessions[1].ProcessId);
        Assert.AreEqual("C:\\Second", terminal.Sessions[1].WorkingDirectory);
    }

    [TestMethod]
    [DataRow(false, "persistence")]
    [DataRow(true, "persistence")]
    [DataRow(false, "host")]
    [DataRow(true, "host")]
    public async Task ApplyValidatedAsyncCrtFailureRestoresAppearanceWithoutRestart(bool previouslyCrt, string failedStep)
    {
        var previous = new AppSettings { Theme = previouslyCrt == true ? "CRT Green" : "Dark" };
        var requested = previous with { Theme = previouslyCrt == true ? "Dark" : "CRT Green" };
        var terminal = new SessionPreservingTerminalRuntime(previous, PreferencesModule.GetTheme(previous.Theme));
        var sessions = terminal.Sessions.ToArray();
        var appearances = new List<TerminalTheme>();
        var hostThemes = new List<ThemeDefinition>();
        using var service = CreateService(previous,
                                          settings =>
                                          {
                                              appearances.Add(settings.Appearance.Theme);
                                              return terminal.ApplySettings(settings);
                                          },
                                          settings => DesktopApplied(settings, previous),
                                          (settings, token) =>
                                          {
                                              _ = settings;
                                              token.ThrowIfCancellationRequested();
                                              throw new IOException("Settings could not be saved.");
                                          },
                                          settings =>
                                          {
                                              hostThemes.Add(PreferencesModule.GetTheme(settings.Theme));
                                              if (failedStep == "host" && settings == requested)
                                              {
                                                  throw new InvalidOperationException("Host appearance failed.");
                                              }
                                          },
                                          resolveTheme: PreferencesModule.GetTheme);

        var result = await service.ApplyValidatedAsync(requested, CancellationToken.None);

        Assert.AreEqual(PreferenceApplyStatus.FailedAndRestored, result.Status);
        Assert.AreEqual(previous, result.PersistedSettings);
        Assert.AreEqual(previous, result.EffectiveSettings);
        Assert.HasCount(2, appearances);
        Assert.HasCount(2, hostThemes);
        AssertThemeMatches(PreferencesModule.GetTheme(requested.Theme), appearances[0]);
        AssertThemeMatches(PreferencesModule.GetTheme(previous.Theme), appearances[1]);
        AssertThemeMatches(hostThemes[0], appearances[0]);
        AssertThemeMatches(hostThemes[1], appearances[1]);
        Assert.AreEqual(previouslyCrt, appearances[1].UseCrtEffects);
        CollectionAssert.AreEqual(sessions, terminal.Sessions.ToArray());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ApplyValidatedAsyncReverseMapsEffectsWithIdenticalPalette(bool effectiveCrt)
    {
        var previous = new AppSettings { Theme = effectiveCrt == true ? "Dark" : "CRT Green" };
        var requested = previous with { Theme = effectiveCrt == true ? "CRT Green" : "Dark" };
        // Identical colors deliberately isolate the effect flag from palette matching.
        ThemeDefinition Resolve(string name) => CreateCrtTheme() with
        {
            Name = name,
            UseCrtEffects = name == "CRT Green",
        };
        var effective = SettingsApplicationService.ToTerminalSettings(requested, Resolve(requested.Theme));
        using var service = CreateService(previous,
                                          settings => new TerminalSettingsApplyResult(settings,
                                                                                      SettingsApplicationService.ToTerminalSettings(previous, Resolve(previous.Theme)),
                                                                                      effective,
                                                                                      TerminalSettingsApplyStatus.FailedAndRestoreIncomplete,
                                                                                      "Renderer recovery incomplete."),
                                          settings => DesktopApplied(settings, previous),
                                          resolveTheme: Resolve);

        var result = await service.ApplyValidatedAsync(requested, CancellationToken.None);

        Assert.AreEqual(PreferenceApplyStatus.FailedAndRestoreIncomplete, result.Status);
        Assert.AreEqual(previous, result.PersistedSettings);
        Assert.AreEqual(requested.Theme, result.EffectiveSettings.Theme);
    }

    [TestMethod]
    public async Task ApplyAppearanceCrtFixturePreservesContentAndForeground()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            MainWindow? window = null;
            try
            {
                var resources = new ResourceDictionary
                {
                    ["CanvasBrush"] = Brushes.Black,
                    ["ForegroundBrush"] = Brushes.White,
                    ["RuleBrush"] = Brushes.Gray,
                };
                window = new MainWindow(TimeProvider.System, resources);
                var content = new TextBox { Text = "preserved output 한글" };
                window.SetTerminalContent(content);
                var previous = new AppSettings();
                var crt = PreferencesModule.GetTheme("CRT Green");
                window.ApplyAppearance(previous with { Theme = "CRT Green" }, crt);
                Assert.IsFalse(window.IsVisible);
                AssertBrushColor("#070D09", window.Background);
                window.Show();
                var nativeApi = new DesktopNativeApi();
                var foreground = nativeApi.GetForegroundWindow();
                var focus = System.Windows.Input.Keyboard.FocusedElement;

                foreach (var theme in new[] { crt, PreferencesModule.GetTheme(previous.Theme), crt })
                {
                    window.ApplyAppearance(previous with { Theme = theme.Name }, theme);
                    AssertBrushColor(theme.Canvas, window.Background);
                    AssertBrushColor(theme.Foreground, window.Foreground);
                    AssertBrushColor(theme.Canvas, (Brush)window.Resources["CanvasBrush"]);
                    AssertBrushColor(theme.Foreground, (Brush)window.Resources["ForegroundBrush"]);
                    AssertBrushColor(theme.Muted, (Brush)window.Resources["RuleBrush"]);
                    AssertBrushColor(theme.Accent, (Brush)window.Resources["AccentBrush"]);
                    AssertBrushColor(theme.Muted, ((Border)window.FindName("PanelBorder")).BorderBrush);
                    Assert.AreSame(content, ((ContentPresenter)window.FindName("TerminalContent")).Content);
                    Assert.AreEqual("preserved output 한글", content.Text);
                    Assert.AreSame(focus, System.Windows.Input.Keyboard.FocusedElement);
                    Assert.AreEqual(foreground, nativeApi.GetForegroundWindow());
                    Assert.IsFalse(window.ShowActivated);
                    Assert.IsFalse(window.Topmost);
                }

                completion.SetResult();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
            finally
            {
                window?.CloseForShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(2)));
    }

    private static ThemeDefinition CreateCrtTheme()
    {
        // Deliberate fixture for name-independent opt-in and identical-palette reverse mapping.
        return new ThemeDefinition("CRT Green", "#070D09", "#A8DFB4", "#63846C", "#30F66C", "#30F66C", "#1D4C2D",
                                   PreferencesModule.GetTheme("Dark").AnsiPalette)
        {
            UseCrtEffects = true,
        };
    }

    private static void AssertCatalogPayload(TerminalTheme expected, TerminalAppearanceSettings appearance, string type)
    {
        var snapshot = TerminalView.CreateAppearanceSnapshot(appearance);
        var json = RendererProtocol.SerializeAppearanceMessage(type, snapshot);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var theme = root.GetProperty("payload").GetProperty("theme");

        Assert.AreEqual(type, root.GetProperty("type").GetString());
        Assert.AreEqual(expected.UseCrtEffects, theme.GetProperty("useCrtEffects").GetBoolean());
        Assert.AreEqual(expected.Canvas, theme.GetProperty("canvas").GetString());
        Assert.AreEqual(expected.Foreground, theme.GetProperty("foreground").GetString());
        Assert.AreEqual(expected.Muted, theme.GetProperty("muted").GetString());
        Assert.AreEqual(expected.Accent, theme.GetProperty("accent").GetString());
        Assert.AreEqual(expected.Cursor, theme.GetProperty("cursor").GetString());
        Assert.AreEqual(expected.Selection, theme.GetProperty("selection").GetString());
        CollectionAssert.AreEqual(expected.AnsiPalette.ToArray(),
                                  theme.GetProperty("ansiPalette").EnumerateArray().Select(color => color.GetString()).ToArray());
    }

    private static void AssertThemeMatches(ThemeDefinition expected, TerminalTheme actual)
    {
        Assert.AreEqual(expected.Canvas, actual.Canvas);
        Assert.AreEqual(expected.Foreground, actual.Foreground);
        Assert.AreEqual(expected.Muted, actual.Muted);
        Assert.AreEqual(expected.Accent, actual.Accent);
        Assert.AreEqual(expected.Cursor, actual.Cursor);
        Assert.AreEqual(expected.Selection, actual.Selection);
        Assert.AreEqual(expected.UseCrtEffects, actual.UseCrtEffects);
        CollectionAssert.AreEqual(expected.AnsiPalette.ToArray(), actual.AnsiPalette.ToArray());
    }

    private static void AssertBrushColor(string expected, Brush actual)
    {
        Assert.AreEqual((Color)ColorConverter.ConvertFromString(expected), ((SolidColorBrush)actual).Color);
    }
}
