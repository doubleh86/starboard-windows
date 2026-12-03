using System.IO;
using System.Text.Json;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Starboard.Modules.DesktopIntegration.Contracts;
using Starboard.Modules.DesktopIntegration.Infrastructure.Interop;
using Starboard.Modules.Preferences;
using Starboard.Modules.Preferences.Contracts;
using Starboard.SharedKernel.Diagnostics;

namespace Starboard.IntegrationTests;

public sealed partial class DesktopWindowIntegrationTests
{
    private static readonly string[] _appearanceThemeNames = ["Dark", "Light", "One Dark", "Tokyo Night", "CRT Green"];
    private static readonly JsonSerializerOptions _appearanceJsonOptions = new()
                                                                         {
                                                                             PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                                                                         };

    [TestMethod]
    [TestCategory("LiveWindowModes")]
    public async Task WindowedAppearanceUsesThemedNativeCaptionAndComfortableOfflineRenderer()
    {
        if (Environment.GetEnvironmentVariable("STARBOARD_TEST_LIVE_WINDOW_MODES") != "1")
        {
            Assert.Inconclusive("Opt in with an isolated WEBVIEW2_USER_DATA_FOLDER on an interactive Windows session.");
        }

        var dataFolder = Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER");
        Assert.IsFalse(string.IsNullOrWhiteSpace(dataFolder));
        Assert.IsTrue(Path.IsPathFullyQualified(dataFolder));
        await RunHostLayoutTestAsync(async (window, _, module, _) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var token = deadline.Token;
            using var renderer = new WebView2();
            window.SetTerminalContent(renderer);
            EnterWindowedMode(window, module);
            window.Width = 900;
            window.Height = 600;
            var environment = await CoreWebView2Environment.CreateAsync(null, dataFolder, null);
            await renderer.EnsureCoreWebView2Async(environment).WaitAsync(token);
            renderer.CoreWebView2.SetVirtualHostNameToFolderMapping("starboard-appearance.test", FindAppearanceAssets(),
                                                                    CoreWebView2HostResourceAccessKind.DenyCors);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            renderer.CoreWebView2.WebMessageReceived += (_, message) =>
            {
                using var document = JsonDocument.Parse(message.WebMessageAsJson);
                if (document.RootElement.GetProperty("type").GetString() == "ready")
                {
                    ready.TrySetResult();
                }
            };
            renderer.Source = new Uri("https://starboard-appearance.test/index.html");
            await ready.Task.WaitAsync(token);
            // 실제 배포 asset에 합성 payload를 보내고 사용자 shell은 시작하지 않는다.
            const string sessionId = "20000000000000000000000000000001";
            await DeliverAppearanceProbeAsync(renderer, "panel-display-mode", new { mode = "windowed" }, token);
            var session = new
            {
                name = "PowerShell 1", state = "running", exitCode = (int?)null, sessionGeneration = 1, order = 0,
                canAddSession = true, startingDirectory = "C:\\Projects\\Starboard", homeDirectory = "C:\\Projects",
                shellKind = "pwsh",
            };
            await DeliverAppearanceProbeAsync(renderer, "session-upsert", session, token, sessionId);
            await DeliverAppearanceProbeAsync(renderer, "activate-session", new { }, token, sessionId);
            var output = new
            {
                sessionGeneration = 1, sequence = 1,
                data = "PS C:\\Projects\\Starboard> dotnet build\r\nBuild succeeded.\r\n    0 Warning(s)\r\n    0 Error(s)\r\n" +
                       string.Concat(Enumerable.Repeat("Starboard · 한글 출력 · scrollback\r\n", 45)),
            };
            await DeliverAppearanceProbeAsync(renderer, "output", output, token, sessionId);

            var captionLog = new CaptionProbeLog();
            var caption = new WindowCaptionTheme(captionLog);
            var hwnd = new WindowInteropHelper(window).Handle;
            foreach (var name in _appearanceThemeNames)
            {
                var theme = PreferencesModule.GetTheme(name);
                window.ApplyAppearance(new AppSettings { Theme = name }, theme);
                caption.Apply(hwnd, WindowCaptionColors.FromHex(theme.Canvas, theme.Foreground));
                var appearance = new
                {
                    fontFamily = "Cascadia Mono", fontSize = 14,
                    theme = new { theme.Canvas, theme.Foreground, theme.Muted, theme.Accent, theme.Cursor,
                                  theme.Selection, theme.AnsiPalette, theme.UseCrtEffects },
                };
                await DeliverAppearanceProbeAsync(renderer, "apply-appearance", appearance, token);
                await WaitForLiveRendererAsync(renderer, """
                    (() => {
                      const tab = document.querySelector('[role=tab]');
                      const strip = document.querySelector('.tab-strip');
                      const viewport = document.querySelector('.xterm-viewport');
                      const dock = document.querySelector('#dock-panel').getBoundingClientRect();
                      return tab && viewport && getComputedStyle(tab).fontSize === '13px' &&
                        strip.getBoundingClientRect().height === 40 && dock.height === 39 &&
                        getComputedStyle(viewport).scrollbarWidth === 'thin' &&
                        getComputedStyle(viewport).scrollbarColor !== 'auto' &&
                        viewport.getBoundingClientRect().bottom <= document.documentElement.clientHeight;
                    })()
                    """, token);
                Assert.AreEqual(0, captionLog.WarningCount, "DWM rejected the native caption theme.");
            }

            window.Width = 640;
            window.Height = 360;
            await DrainHostDispatcherAsync(window);
            await WaitForLiveRendererAsync(renderer, """
                (() => {
                  const dock = document.querySelector('#dock-panel').getBoundingClientRect();
                  const plus = document.querySelector('#new-tab').getBoundingClientRect();
                  return dock.right <= innerWidth && plus.right <= dock.left &&
                    document.querySelector('.xterm-viewport').getBoundingClientRect().height > 0;
                })()
                """, token);
            var secondSession = new
            {
                name = "Logs", state = "running", exitCode = (int?)null, sessionGeneration = 1, order = 1,
                canAddSession = true, startingDirectory = "C:\\Projects\\Starboard", homeDirectory = "C:\\Projects",
                shellKind = "pwsh",
            };
            await DeliverAppearanceProbeAsync(renderer, "session-upsert", secondSession, token,
                                              "20000000000000000000000000000002");
            var completed = new
            {
                sessionGeneration = 1, sequence = 2,
                data = "\u001b[2J\u001b[HPS C:\\Projects\\Starboard> dotnet build\r\n  Restoring projects...\r\n" +
                       "  All projects are up-to-date.\r\n\r\nBuild succeeded.\r\n    0 Warning(s)\r\n    0 Error(s)\r\n\r\n" +
                       "PS C:\\Projects\\Starboard> exit\r\n",
            };
            await DeliverAppearanceProbeAsync(renderer, "output", completed, token, sessionId);
            await DeliverAppearanceProbeAsync(renderer, "session-upsert", session with { state = "exited", exitCode = (int?)0 },
                                              token, sessionId);
            await WaitForLiveRendererAsync(renderer, """
                (() => {
                  const pane = document.querySelector('.session-pane:not([hidden])');
                  const status = pane.querySelector('.session-status');
                  const mount = pane.querySelector('.terminal-mount').getBoundingClientRect();
                  return !status.hidden && !status.classList.contains('is-error') &&
                    mount.bottom <= status.getBoundingClientRect().top &&
                    status.getBoundingClientRect().bottom <= innerHeight &&
                    document.querySelectorAll('[role=tab]').length === 2;
                })()
                """, token);
            var preview = Environment.GetEnvironmentVariable("STARBOARD_TEST_APPEARANCE_PREVIEW");
            if (string.IsNullOrWhiteSpace(preview) == false)
            {
                window.Width = 900;
                window.Height = 600;
                await DrainHostDispatcherAsync(window);
                using var stream = File.Create(preview);
                await renderer.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            }
        }, TimeSpan.FromSeconds(50));
    }

    private static async Task DeliverAppearanceProbeAsync(WebView2 renderer, string type, object payload,
                                                          CancellationToken token, string? sessionId = null)
    {
        var envelope = new Dictionary<string, object> { ["version"] = 2, ["type"] = type, ["payload"] = payload };
        if (sessionId is not null)
        {
            envelope["sessionId"] = sessionId;
        }

        var message = JsonSerializer.Serialize(envelope, _appearanceJsonOptions);
        await renderer.ExecuteScriptAsync($"chrome.webview.dispatchEvent(new MessageEvent('message', {{ data: {message} }}));")
            .WaitAsync(token);
    }

    private static string FindAppearanceAssets()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && File.Exists(Path.Combine(directory.FullName, "Starboard.Windows.sln")) == false)
        {
            directory = directory.Parent;
        }

        Assert.IsNotNull(directory);
        return Path.Combine(directory.FullName, "src", "Modules", "Starboard.Modules.Terminal", "Presentation", "Renderer", "dist");
    }

    private sealed class CaptionProbeLog : IDiagnosticLog
    {
        internal int WarningCount { get; private set; }

        public void Write(DiagnosticLevel level, string subsystem, string operation, string message,
                          Exception? exception = null)
        {
            if (level == DiagnosticLevel.Warning)
            {
                WarningCount++;
            }
        }
    }
}
