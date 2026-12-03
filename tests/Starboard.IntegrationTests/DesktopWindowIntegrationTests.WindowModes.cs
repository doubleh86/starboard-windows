using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Starboard.Modules.DesktopIntegration;
using Starboard.Modules.DesktopIntegration.Contracts;
using Starboard.Modules.DesktopIntegration.Infrastructure;
using Starboard.Modules.Preferences;
using Starboard.Modules.Preferences.Contracts;
using Starboard.Modules.Terminal;
using Starboard.Windows.Shell;
using Size = System.Windows.Size;
using WindowDisplayMode = Starboard.Modules.DesktopIntegration.Contracts.WindowDisplayMode;
using WindowedPlacement = Starboard.Modules.DesktopIntegration.Contracts.WindowedPlacement;

namespace Starboard.IntegrationTests;

public sealed partial class DesktopWindowIntegrationTests
{
    [TestMethod]
    public async Task MaximizeWindowedWithoutActivationKeepsOtherWindowInForeground()
    {
        await RunHostLayoutTestAsync(async (window, _, module, _) =>
        {
            await DrainHostDispatcherAsync(window);
            var native = new DesktopNativeApi();
            var foreground = native.GetForegroundWindow();
            Assert.AreNotEqual(new WindowInteropHelper(window).Handle, foreground);

            EnterWindowedMode(window, module, true);
            Assert.AreEqual(WindowState.Maximized, window.WindowState);
            Assert.AreEqual(foreground, native.GetForegroundWindow());

            window.HideWithoutLosingWindowedRestoreState();
            Assert.IsFalse(window.IsVisible);
            window.ShowPanelWithoutActivation();
            Assert.AreEqual(WindowState.Maximized, window.WindowState);
            Assert.AreEqual(foreground, native.GetForegroundWindow());
        });
    }

    [TestMethod]
    public async Task WindowFrameRoundTripKeepsHwndTerminalContentAndRoutesBothCloseRequestsToHide()
    {
        await RunHostLayoutTestAsync(async (window, _, _, _) =>
        {
            using var terminal = new TerminalModule(new NullDiagnosticLog());
            var surface = terminal.Surface;
            var rendererHost = (Grid)surface.FindName("RendererHost");
            var renderer = rendererHost.Children[0];
            window.SetTerminalContent(surface);
            var originalHandle = new WindowInteropHelper(window).Handle;
            var originalChrome = WindowChrome.GetWindowChrome(window);
            var dockedMinimum = new Size(window.MinWidth, window.MinHeight);
            var native = new DesktopNativeApi();
            var foreground = native.GetForegroundWindow();
            var hideRequests = 0;
            window.HideToTrayRequested += (_, _) =>
            {
                hideRequests++;
                window.HideWithoutLosingWindowedRestoreState();
            };

            window.ApplyWindowFrame(new WindowedMinimumSize(640, 360));
            Assert.IsNull(WindowChrome.GetWindowChrome(window));
            Assert.IsTrue(window.IsWindowed);
            Assert.AreEqual(new Size(640, 360), new Size(window.MinWidth, window.MinHeight));
            Assert.AreEqual(WindowStyle.SingleBorderWindow, window.WindowStyle);
            Assert.AreEqual(ResizeMode.CanResize, window.ResizeMode);
            Assert.IsTrue(window.ShowInTaskbar);
            Assert.AreEqual(new Thickness(0), ((Border)window.FindName("PanelBorder")).BorderThickness);
            Assert.IsFalse(window.ShowActivated);
            Assert.AreEqual(foreground, native.GetForegroundWindow());
            SystemCommands.CloseWindow(window);
            await DrainHostDispatcherAsync(window);
            Assert.AreEqual(1, hideRequests);
            Assert.IsFalse(window.IsVisible);

            window.ApplyWindowFrame(null);
            Assert.IsFalse(window.IsVisible);
            Assert.IsFalse(window.IsWindowed);
            Assert.AreEqual(dockedMinimum, new Size(window.MinWidth, window.MinHeight));
            window.Show();
            Assert.AreSame(originalChrome, WindowChrome.GetWindowChrome(window));
            Assert.AreEqual(WindowStyle.None, window.WindowStyle);
            Assert.AreEqual(new Thickness(1, 1, 1, 0), ((Border)window.FindName("PanelBorder")).BorderThickness);
            Assert.AreEqual(ResizeMode.NoResize, window.ResizeMode);
            Assert.IsFalse(window.ShowInTaskbar);
            window.Close();
            await DrainHostDispatcherAsync(window);
            Assert.AreEqual(2, hideRequests);
            Assert.AreEqual(originalHandle, new WindowInteropHelper(window).Handle);
            Assert.AreSame(surface, ((ContentPresenter)window.FindName("TerminalContent")).Content);
            Assert.AreSame(renderer, rendererHost.Children[0]);
        });
    }

    [TestMethod]
    public async Task WindowedFrameMinimizeRecallAndExpandRestorePreviousNormalSize()
    {
        await RunHostLayoutTestAsync(async (window, _, module, _) =>
        {
            EnterWindowedMode(window, module);
            window.Width = 720;
            window.Height = 430;
            window.ApplyAppearance(new AppSettings { CollapsedHeightDip = 270, FontSize = 18 },
                                   PreferencesModule.GetTheme("CRT Green"));
            await DrainHostDispatcherAsync(window);

            window.ToggleWindowedMaximization();
            Assert.AreEqual(WindowState.Maximized, window.WindowState);
            window.WindowState = WindowState.Minimized;
            Assert.IsFalse(window.IsPresented);
            Assert.IsTrue(window.ShouldSaveWindowedMaximized);
            window.RestoreWindowedOnExplicitRequest();
            Assert.AreEqual(WindowState.Maximized, window.WindowState);

            window.ToggleWindowedMaximization();
            await DrainHostDispatcherAsync(window);
            Assert.AreEqual(WindowState.Normal, window.WindowState);
            Assert.AreEqual(720d, window.ActualWidth, 2d);
            Assert.AreEqual(430d, window.ActualHeight, 2d);

            window.WindowState = WindowState.Minimized;
            window.ToggleWindowedMaximization();
            Assert.AreEqual(WindowState.Minimized, window.WindowState);
            Assert.IsTrue(window.ShouldSaveWindowedMaximized);
            window.RestoreWindowedOnExplicitRequest();
            Assert.AreEqual(WindowState.Maximized, window.WindowState);

            window.HideWithoutLosingWindowedRestoreState();
            window.ToggleWindowedMaximization();
            Assert.IsFalse(window.IsVisible);
            Assert.IsFalse(window.ShouldSaveWindowedMaximized);
            window.ShowPanelWithoutActivation();
            await DrainHostDispatcherAsync(window);
            Assert.AreEqual(WindowState.Normal, window.WindowState);
            Assert.AreEqual(720d, window.ActualWidth, 2d);
            Assert.AreEqual(430d, window.ActualHeight, 2d);
        });
    }

    [TestMethod]
    public async Task WindowedClientSynchronizesClientSizeRatherThanOuterFrame()
    {
        await RunHostLayoutTestAsync(async (window, runtime, _, _) =>
        {
            window.ApplyWindowFrame(new WindowedMinimumSize(640, 360));
            var dpi = VisualTreeHelper.GetDpi(window);
            var windowDpi = new DisplayDpi((uint)Math.Round(dpi.PixelsPerInchX), (uint)Math.Round(dpi.PixelsPerInchY));
            var root = (Border)window.FindName("PanelBorder");
            var widths = new List<double>();
            window.WindowedClientSynchronized += () => widths.Add(root.ActualWidth);
            runtime.ClientLayout = new PanelClientLayout(new PixelRect(0, 0, 1000, 900), 0, 360, windowDpi);
            window.QueueWindowedClientSynchronization();
            await DrainHostDispatcherAsync(window);
            Assert.HasCount(0, widths);

            runtime.ClientLayout = new PanelClientLayout(new PixelRect(0, 0, 1000, 900), 640, 360, windowDpi);
            window.QueueWindowedClientSynchronization();
            window.QueueWindowedClientSynchronization();
            await DrainHostDispatcherAsync(window);
            Assert.HasCount(1, widths);
            Assert.AreEqual(640 / dpi.DpiScaleX, widths[0], 1d);
        });
    }

    private static void EnterWindowedMode(MainWindow window, DesktopIntegrationModule module, bool maximized = false)
    {
        var placement = new WindowedPlacement(100, 100, 720, 430, "TestDisplay", new DisplayDpi(96, 96), maximized);
        module.ApplyWindowDisplayMode(WindowDisplayMode.Windowed, placement, window.ApplyWindowFrame,
                                      window.RestoreWindowedState);
    }
}
