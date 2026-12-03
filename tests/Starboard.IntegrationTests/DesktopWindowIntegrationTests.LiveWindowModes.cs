using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Wpf;
using Starboard.Modules.DesktopIntegration;
using Starboard.Modules.Preferences;
using Starboard.Modules.Preferences.Contracts;
using Starboard.Modules.Terminal;
using Starboard.Modules.Terminal.Contracts;
using Starboard.Windows.Composition;
using Starboard.Windows.Shell;
using WindowDisplayMode = Starboard.Modules.DesktopIntegration.Contracts.WindowDisplayMode;

namespace Starboard.IntegrationTests;

public sealed partial class DesktopWindowIntegrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [TestCategory("LiveWindowModes")]
    public async Task WindowModeRoundTripKeepsLiveWebViewTabsShellStateAndOutput()
    {
        if (Environment.GetEnvironmentVariable("STARBOARD_TEST_LIVE_WINDOW_MODES") != "1")
        {
            Assert.Inconclusive("Opt in with an isolated WEBVIEW2_USER_DATA_FOLDER on an interactive Windows session.");
        }

        var dataFolder = Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER");
        Assert.IsFalse(string.IsNullOrWhiteSpace(dataFolder));
        Assert.IsTrue(Path.IsPathFullyQualified(dataFolder));
        var wsl = Environment.GetEnvironmentVariable("STARBOARD_TEST_WINDOW_MODE_WSL");
        var gate = Path.Combine(dataFolder, $"starboard-mode-probe-{Guid.NewGuid():N}.signal");
        await RunHostLayoutTestAsync(async (window, _, module, _) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            var token = deadline.Token;
            var terminal = new TerminalModule(new NullDiagnosticLog());
            try
            {
                var settings = new AppSettings { ShellExecutable = "pwsh.exe", Theme = "CRT Green" };
                var options = SettingsApplicationService.ToTerminalOptions(settings, PreferencesModule.GetTheme(settings.Theme));
                var surface = terminal.Surface;
                var presentation = (ITerminalPanelPresentation)surface;
                window.SetTerminalContent(surface);
                terminal.NotifyPanelVisibilityChanged(window.IsPresented);
                window.WindowedClientSynchronized += presentation.SynchronizeClientLayout;
                presentation.DockRequested += (_, _) =>
                {
                    module.ApplyWindowDisplayMode(WindowDisplayMode.Docked, null, window.ApplyWindowFrame,
                                                  window.RestoreWindowedState);
                    presentation.SetDisplayMode(TerminalPanelDisplayMode.Docked);
                };
                var rendererHost = (Grid)surface.FindName("RendererHost");
                var renderer = (WebView2)rendererHost.Children[0];
                var hwnd = new WindowInteropHelper(window).Handle;
                await terminal.StartAsync(options, token);
                Assert.IsNotNull(renderer.CoreWebView2, "The isolated WebView2 did not initialize.");
                Assert.AreEqual(Path.GetFullPath(dataFolder), renderer.CoreWebView2.Environment.UserDataFolder, true);

                await renderer.ExecuteScriptAsync("""
                    window.modeProbe = new Map();
                    chrome.webview.addEventListener('message', ({data}) => {
                      if (data.type === 'output') {
                        modeProbe.set(data.sessionId, (modeProbe.get(data.sessionId) ?? '') + data.payload.data);
                      }
                    });
                    """).WaitAsync(token);
                await WaitForLiveRendererAsync(renderer, "document.querySelectorAll('[role=tab]').length === 1", token);
                var first = await ReadActiveLiveTabAsync(renderer, token);
                await LaunchLiveProfileAsync(renderer, "PowerShell 7", token);
                await WaitForLiveRendererAsync(renderer, "document.querySelectorAll('[role=tab]').length === 2", token);
                var second = await ReadActiveLiveTabAsync(renderer, token);
                Assert.AreNotEqual(first, second);
                await RoundTripLiveWindowAsync(window, module, presentation, renderer, token);
                TestContext.WriteLine("Observed the native Windowed frame, visible Dock button and unclipped mount in WebView2; Docked affordance restored.");

                string? linux = null;
                if (string.IsNullOrWhiteSpace(wsl) == false)
                {
                    await LaunchLiveProfileAsync(renderer, wsl, token);
                    await WaitForLiveRendererAsync(renderer, "document.querySelectorAll('[role=tab]').length === 3", token);
                    linux = await ReadActiveLiveTabAsync(renderer, token);
                    const string linuxSetup = "unset HISTFILE; cd /tmp; mode_pid=$$; mode_pwd=$PWD; printf 'MODE_%s\\n' WSL_READY";
                    await SendLiveInputAsync(renderer, linux, linuxSetup, token);
                    await WaitForLiveOutputAsync(renderer, linux, "MODE_WSL_READY", token);
                }

                const string setupSecond = "Set-Location $env:WINDIR; $modePid=$PID; $modePath=$PWD.Path; " +
                    "Write-Output ('MODE_'+'SECOND_READY')";
                await SendLiveInputAsync(renderer, second, setupSecond, token);
                await WaitForLiveOutputAsync(renderer, second, "MODE_SECOND_READY", token);
                var setupFirst = "Set-Location $env:TEMP; $modePid=$PID; $modePath=$PWD.Path; " +
                    $"$modeGate='{gate.Replace("'", "''", StringComparison.Ordinal)}'; Write-Output ('MODE_'+'RUNNING'); " +
                    "while (-not (Test-Path -LiteralPath $modeGate)) { Start-Sleep -Milliseconds 50 }; " +
                    "Write-Output ('MODE_'+'COMPLETE')";
                await SendLiveInputAsync(renderer, first, setupFirst, token);
                await WaitForLiveOutputAsync(renderer, first, "MODE_RUNNING", token);
                var tabsBefore = await renderer.ExecuteScriptAsync(LiveTabStateScript).WaitAsync(token);

                for (var iteration = 0; iteration < 3; iteration++)
                {
                    await RoundTripLiveWindowAsync(window, module, presentation, renderer, token);
                }

                Assert.AreEqual(hwnd, new WindowInteropHelper(window).Handle);
                Assert.AreSame(renderer, rendererHost.Children[0]);
                var tabsAfter = await renderer.ExecuteScriptAsync(LiveTabStateScript).WaitAsync(token);
                Assert.AreEqual(tabsBefore, tabsAfter);
                await File.WriteAllTextAsync(gate, string.Empty, token);
                await WaitForLiveOutputAsync(renderer, first, "MODE_COMPLETE", token);
                const string verifyPowerShell = "if ($PID -eq $modePid -and $PWD.Path -eq $modePath -and $modePath) " +
                    "{ Write-Output ('MODE_'+'PRESERVED') }";
                foreach (var tab in new[] { first, second })
                {
                    await SendLiveInputAsync(renderer, tab, verifyPowerShell, token);
                    await WaitForLiveOutputAsync(renderer, tab, "MODE_PRESERVED", token);
                }

                if (linux is not null)
                {
                    const string verifyLinux = "if [ \"$$\" = \"$mode_pid\" ] && [ \"$PWD\" = \"$mode_pwd\" ]; " +
                        "then printf 'MODE_%s\\n' PRESERVED; fi";
                    await SendLiveInputAsync(renderer, linux, verifyLinux, token);
                    await WaitForLiveOutputAsync(renderer, linux, "MODE_PRESERVED", token);
                }
            }
            finally
            {
                await terminal.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(8));
                File.Delete(gate);
            }
        }, TimeSpan.FromSeconds(80));
    }

    private const string LiveTabStateScript = "[...document.querySelectorAll('[role=tab]')].map(tab => " +
        "[tab.id, tab.textContent, tab.getAttribute('aria-selected')])";

    private static async Task RoundTripLiveWindowAsync(MainWindow window, DesktopIntegrationModule module,
                                                       ITerminalPanelPresentation presentation, WebView2 renderer,
                                                       CancellationToken token)
    {
        var tabsBefore = await renderer.ExecuteScriptAsync(LiveTabStateScript).WaitAsync(token);
        EnterWindowedMode(window, module);
        presentation.SetDisplayMode(TerminalPanelDisplayMode.Windowed);
        window.QueueWindowedClientSynchronization();
        await DrainHostDispatcherAsync(window);
        Assert.AreEqual(WindowStyle.SingleBorderWindow, window.WindowStyle);
        Assert.AreEqual(ResizeMode.CanResize, window.ResizeMode);
        await WaitForLiveRendererAsync(renderer, """
            (() => {
              const dock = document.querySelector('#dock-panel').getBoundingClientRect();
              const mount = document.querySelector('.session-pane:not([hidden]) .terminal-mount').getBoundingClientRect();
              return dock.width > 0 && dock.bottom <= mount.top && mount.height > 0 &&
                mount.bottom <= document.documentElement.clientHeight &&
                document.querySelector('#panel-resize-zone').dataset.resizeEnabled === 'false';
            })()
            """, token);
        Assert.AreEqual(tabsBefore, await renderer.ExecuteScriptAsync(LiveTabStateScript).WaitAsync(token));
        await renderer.ExecuteScriptAsync("document.querySelector('#dock-panel').click()").WaitAsync(token);
        await WaitForLiveRendererAsync(renderer, "document.querySelector('#dock-panel').hidden && " +
                                      "document.querySelector('#panel-resize-zone').dataset.resizeEnabled === 'true'", token);
        Assert.AreEqual(WindowStyle.None, window.WindowStyle);
    }

    private static async Task<string> ReadActiveLiveTabAsync(WebView2 renderer, CancellationToken token)
    {
        const string script = "document.querySelector('[role=tab][aria-selected=true]').id.slice('session-tab-'.length)";
        var raw = await renderer.ExecuteScriptAsync(script).WaitAsync(token);
        return JsonSerializer.Deserialize<string>(raw) ?? throw new InvalidOperationException("No active live tab.");
    }

    private static async Task LaunchLiveProfileAsync(WebView2 renderer, string profile, CancellationToken token)
    {
        await renderer.ExecuteScriptAsync("document.querySelector('#new-tab').click()").WaitAsync(token);
        var findProfile = "[...document.querySelectorAll('.launch-profile')].find(button => " +
            $"button.textContent === {JsonSerializer.Serialize(profile)})";
        await WaitForLiveRendererAsync(renderer, $"Boolean({findProfile})", token);
        await renderer.ExecuteScriptAsync($"({findProfile}).click()").WaitAsync(token);
    }

    private static async Task SendLiveInputAsync(WebView2 renderer, string tab, string command, CancellationToken token)
    {
        var tabElementId = JsonSerializer.Serialize($"session-tab-{tab}");
        await renderer.ExecuteScriptAsync($"document.getElementById({tabElementId}).click()").WaitAsync(token);
        var activeTab = $"document.getElementById({tabElementId}).getAttribute('aria-selected') === 'true'";
        const string activePaneReady = "document.querySelector('.session-pane:not([hidden])').getAttribute('aria-busy') === 'false'";
        await WaitForLiveRendererAsync(renderer, $"{activeTab} && {activePaneReady}", token);
        var input = JsonSerializer.Serialize(new { version = 2, type = "input", sessionId = tab,
                                                   payload = new { data = command + "\r" } });
        await renderer.ExecuteScriptAsync($"chrome.webview.postMessage({input})").WaitAsync(token);
    }

    private static Task WaitForLiveOutputAsync(WebView2 renderer, string tab, string marker, CancellationToken token)
    {
        var session = JsonSerializer.Serialize(tab);
        return WaitForLiveRendererAsync(renderer, $"modeProbe.get({session})?.includes('{marker}') === true", token);
    }

    private static async Task WaitForLiveRendererAsync(WebView2 renderer, string condition, CancellationToken token)
    {
        try
        {
            while (await renderer.ExecuteScriptAsync(condition).WaitAsync(token) != "true")
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested == true)
        {
            Assert.Fail($"The isolated live renderer did not reach the expected observation: {condition}");
        }
    }
}
