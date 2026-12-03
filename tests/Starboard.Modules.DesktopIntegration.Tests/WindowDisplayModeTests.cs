using Starboard.Modules.DesktopIntegration.Contracts;
using Starboard.Modules.DesktopIntegration.Domain;
using Starboard.Modules.DesktopIntegration.Infrastructure;
using Starboard.Modules.DesktopIntegration.Infrastructure.Interop;
using Starboard.SharedKernel.Diagnostics;

namespace Starboard.Modules.DesktopIntegration.Tests;

[TestClass]
public sealed class WindowDisplayModeTests
{
    [TestMethod]
    public void CaptionThemeModeAndSystemChangesKeepWindowPlacementAndActivation()
    {
        var runtime = new ModeRuntime();
        using var module = CreateAttachedModule(runtime);
        module.SetWindowCaptionColors("#102030", "#A0B0C0");
        Assert.IsNull(runtime.CaptionColors.Last());
        module.ApplyWindowDisplayMode(WindowDisplayMode.Windowed, null, _ => { }, _ => { });
        Assert.AreEqual(WindowCaptionColors.FromHex("#102030", "#A0B0C0"), runtime.CaptionColors.Last());
        var placementCount = runtime.WindowedBounds.Count;
        module.SetWindowCaptionColors("#FFFFFF", "#000000");
        module.HandleWindowMessage(Message(DesktopIntegrationModule.WindowMessageThemeChanged));
        module.HandleWindowMessage(Message(DesktopIntegrationModule.WindowMessageSettingChange));
        Assert.AreEqual(WindowCaptionColors.FromHex("#FFFFFF", "#000000"), runtime.CaptionColors.Last());
        Assert.AreEqual(placementCount, runtime.WindowedBounds.Count);
        Assert.AreEqual(0, runtime.ActivationCount);
        module.ApplyWindowDisplayMode(WindowDisplayMode.Docked, null, _ => { }, _ => { });
        Assert.IsNull(runtime.CaptionColors.Last());
    }

    [TestMethod]
    public void WindowedIgnoresDockedMessagesAndRestoresExpandedThenCollapsedOnSameMonitor()
    {
        var runtime = new ModeRuntime();
        using var module = CreateAttachedModule(runtime);
        var collapsed = runtime.DockedBounds.Single();
        module.ToggleExpanded();
        var expanded = runtime.DockedBounds.Last();
        var maximizeRequests = 0;
        module.WindowedMaximizeToggleRequested += (_, _) => maximizeRequests++;
        var layoutRevision = module.LayoutRecoveryRevision;
        var captures = runtime.DockedObservationCount;
        var activations = runtime.ActivationCount;

        module.ApplyWindowDisplayMode(WindowDisplayMode.Windowed, null, minimum =>
        {
            Assert.AreEqual(new WindowedMinimumSize(640, 360), minimum);
            runtime.RaiseEnvironmentEvents();
            Assert.IsNull(module.CapturePanelClientLayout());
        }, _ => { });
        runtime.FullscreenState = PanelFullscreenState.FullscreenOnPanelMonitor;
        runtime.RaiseEnvironmentEvents();
        module.HandleWindowMessage(Message(DesktopIntegrationModule.WindowMessageSettingChange));
        module.HandleWindowMessage(Message(DesktopIntegrationModule.WindowMessageDisplayChange));
        module.Refresh();
        module.ActivatePanel();

        Assert.AreEqual(WindowDisplayMode.Windowed, module.CurrentWindowDisplayMode);
        Assert.IsTrue(module.LayoutRecoveryRevision > layoutRevision);
        Assert.AreEqual(captures, runtime.DockedObservationCount);
        Assert.AreEqual(activations, runtime.ActivationCount);
        Assert.AreEqual(2, runtime.DockedBounds.Count);
        Assert.AreEqual(new PixelRect(-1680, 133, -240, 1033), runtime.WindowedBounds.Single());
        Assert.IsFalse(module.BeginCollapsedPanelResize());
        Assert.IsFalse(module.HandleWindowMessage(Message(NativeMethods.WindowMessageNonClientHitTest), out _));
        Assert.AreEqual(runtime.ClientLayout, module.CapturePanelClientLayout());

        Assert.IsTrue(module.HandleWindowMessage(Message(DesktopIntegrationModule.WindowMessageHotKey, 0x5342)));
        Assert.AreEqual(1, maximizeRequests);
        runtime.FullscreenState = PanelFullscreenState.Normal;
        module.ApplyWindowDisplayMode(WindowDisplayMode.Docked, null, minimum => Assert.IsNull(minimum),
                                      _ => Assert.Fail());
        Assert.AreEqual(expanded, runtime.DockedBounds.Last());
        module.ToggleExpanded();
        Assert.AreEqual(collapsed, runtime.DockedBounds.Last());
        CollectionAssert.AreEqual(new[] { WindowDisplayMode.Windowed, WindowDisplayMode.Docked }, runtime.NativeModes);
    }

    [TestMethod]
    public void ExplorerRecreationKeepsCommittedTrayModeAndDoesNotMoveNormalWindow()
    {
        var runtime = new ModeRuntime();
        using var module = CreateAttachedModule(runtime);
        var requests = new List<WindowDisplayMode>();
        module.WindowDisplayModeRequested += (_, mode) => requests.Add(mode);

        runtime.RequestTrayMode(WindowDisplayMode.Windowed);
        Assert.AreEqual(WindowDisplayMode.Docked, module.CurrentWindowDisplayMode);
        module.ApplyWindowDisplayMode(WindowDisplayMode.Windowed, null, _ => { }, _ => { });
        module.HandleWindowMessage(Message((int)runtime.TaskbarCreatedMessage));
        module.SetTrayWindowDisplayMode(WindowDisplayMode.Windowed);
        module.SetPanelVisible(false);
        module.HandleWindowMessage(Message((int)runtime.TaskbarCreatedMessage));

        CollectionAssert.AreEqual(new[] { WindowDisplayMode.Windowed }, requests);
        CollectionAssert.AreEqual(new[] { (true, WindowDisplayMode.Docked), (false, WindowDisplayMode.Windowed) },
                                  runtime.RecreatedTrayStates);
        Assert.AreEqual(1, runtime.DockedBounds.Count);
        Assert.AreEqual(1, runtime.WindowedBounds.Count);
    }

    [TestMethod]
    public void NormalSampleSurvivesMaximizeMinimizeAndHiddenRoundTrip()
    {
        var runtime = new ModeRuntime();
        using var module = CreateAttachedModule(runtime);
        var presentations = new List<bool>();
        module.PanelPresentationRequested += presentations.Add;
        module.ApplyWindowDisplayMode(WindowDisplayMode.Windowed, null, _ => { }, _ => { });
        var normal = new PixelRect(-1600, 100, -700, 700);
        runtime.WindowedWindow = new WindowedWindowObservation(normal, false, runtime.DockedMonitor.Handle,
                                                               runtime.DockedMonitor.Dpi);
        var sample = module.CaptureWindowedPlacement();
        Assert.IsNotNull(sample);
        Assert.AreEqual(600d, sample.WidthDip);
        runtime.WindowedWindow = new WindowedWindowObservation(null, true, 0, default);
        Assert.AreEqual(sample with { IsMaximized = true }, module.CaptureWindowedPlacement());
        runtime.WindowedWindow = default;
        Assert.AreEqual(sample with { IsMaximized = true }, module.CaptureWindowedPlacement());

        module.SetPanelVisible(false);
        module.ApplyWindowDisplayMode(WindowDisplayMode.Docked, null, _ => { }, _ => Assert.Fail());
        var restoreMaximized = false;
        module.ApplyWindowDisplayMode(WindowDisplayMode.Windowed, null, _ => { }, value => restoreMaximized = value);

        Assert.IsTrue(restoreMaximized);
        Assert.AreEqual(normal, runtime.WindowedBounds.Last());
        Assert.AreEqual(1, runtime.DockedBounds.Count);
        Assert.HasCount(4, presentations);
        Assert.IsTrue(presentations[0]);
        Assert.IsFalse(presentations.Skip(1).Any(visible => visible == true));
    }

    [TestMethod]
    public void DisplayRecoveryOnlyMovesNormalFrameOutsideAllConnectedDisplays()
    {
        var runtime = new ModeRuntime();
        using var module = CreateAttachedModule(runtime);
        module.ApplyWindowDisplayMode(WindowDisplayMode.Windowed, null, _ => { }, _ => { });
        runtime.Monitors = [runtime.PrimaryMonitor];
        var partlyVisible = new PixelRect(-900, 100, 100, 800);
        runtime.WindowedWindow = new WindowedWindowObservation(partlyVisible, false, runtime.PrimaryMonitor.Handle,
                                                               runtime.PrimaryMonitor.Dpi);
        Assert.IsFalse(module.RestoreWindowedBoundsIfOffscreen());
        runtime.WindowedWindow = new WindowedWindowObservation(new PixelRect(-1900, 100, -900, 800), false, 0, default);

        module.HandleWindowMessage(Message(DesktopIntegrationModule.WindowMessageDisplayChange));
        Assert.AreEqual(new PixelRect(480, 215, 1440, 815), runtime.WindowedBounds.Last());
        Assert.AreEqual(1, runtime.DockedBounds.Count);
    }

    [TestMethod]
    public void DockedReturnUsesCurrentTaskbarWhenThePreviousMonitorWasRemoved()
    {
        var runtime = new ModeRuntime();
        using var module = CreateAttachedModule(runtime);
        module.ApplyWindowDisplayMode(WindowDisplayMode.Windowed, null, _ => { }, _ => { });
        runtime.DockedTarget = runtime.PrimaryMonitor;
        runtime.Monitors = [runtime.PrimaryMonitor];

        module.ApplyWindowDisplayMode(WindowDisplayMode.Docked, null, _ => { }, _ => Assert.Fail());

        Assert.AreEqual(new PixelRect(0, 860, 1920, 1030), runtime.DockedBounds.Last());
    }

    [TestMethod]
    public void FailedNativeTransitionQuarantinesDockedPolicyUntilHostReappliesPreviousMode()
    {
        var runtime = new ModeRuntime { FailWindowedPlacement = true };
        using var module = CreateAttachedModule(runtime);

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            module.ApplyWindowDisplayMode(WindowDisplayMode.Windowed, null, _ => { }, _ => Assert.Fail()));
        Assert.AreEqual(WindowDisplayMode.Docked, module.CurrentWindowDisplayMode);
        module.Refresh();
        runtime.RaiseEnvironmentEvents();
        Assert.AreEqual(1, runtime.DockedBounds.Count);
        Assert.IsNull(module.CapturePanelClientLayout());

        module.ApplyWindowDisplayMode(WindowDisplayMode.Docked, null, _ => { }, _ => Assert.Fail());

        Assert.AreEqual(2, runtime.DockedBounds.Count);
        Assert.AreEqual(runtime.DockedBounds[0], runtime.DockedBounds[1]);
    }

    private static DesktopIntegrationModule CreateAttachedModule(ModeRuntime runtime)
    {
        var module = new DesktopIntegrationModule(new NullDiagnosticLog(), runtime, false);
        module.Attach(111, new PanelOptions(170));
        return module;
    }

    private static WindowMessage Message(int messageId, nuint wordParameter = 0)
    {
        return new WindowMessage(111, messageId, wordParameter, 0);
    }

    private sealed class ModeRuntime : IDesktopIntegrationRuntime
    {
        private WindowDisplayMode _committedTrayMode;

        public ModeRuntime()
        {
            Monitors = [PrimaryMonitor, DockedMonitor];
        }

        public uint TaskbarCreatedMessage => 0xC010;
        public WindowedMonitor PrimaryMonitor { get; } = new(1, "DISPLAY1", new PixelRect(0, 0, 1920, 1080),
                                                             new PixelRect(0, 0, 1920, 1030), new DisplayDpi(96, 96), true);
        public WindowedMonitor DockedMonitor { get; } = new(2, "DISPLAY2", new PixelRect(-1920, 20, 0, 1200),
                                                            new PixelRect(-1920, 20, 0, 1146), new DisplayDpi(144, 144), false);
        public IReadOnlyList<WindowedMonitor> Monitors { get; set; }
        public WindowedMonitor? DockedTarget { get; set; }
        public PanelClientLayout ClientLayout { get; } = new(new PixelRect(100, 100, 800, 800), 684, 660,
                                                             new DisplayDpi(144, 144));
        public int DockedObservationCount { get; private set; }
        public int ActivationCount { get; private set; }
        public bool FailWindowedPlacement { get; init; }
        public PanelFullscreenState FullscreenState { get; set; }
        public WindowedWindowObservation WindowedWindow { get; set; }
        public List<PixelRect> DockedBounds { get; } = [];
        public List<PixelRect> WindowedBounds { get; } = [];
        public List<WindowDisplayMode> NativeModes { get; } = [];
        public List<WindowCaptionColors?> CaptionColors { get; } = [];
        public List<(bool, WindowDisplayMode)> RecreatedTrayStates { get; } = [];

        public event EventHandler? EnvironmentChanged;
        public event EventHandler? ForegroundChanged;
        public event EventHandler<WindowDisplayMode>? TrayWindowDisplayModeRequested;
        public event EventHandler? TrayToggleVisibilityRequested { add { } remove { } }
        public event EventHandler? TraySummonRequested { add { } remove { } }
        public event EventHandler? TrayExitRequested { add { } remove { } }

        public DesktopGeometrySnapshot CaptureGeometry(nint panelWindowHandle)
        {
            DockedObservationCount++;
            var target = DockedTarget ?? DockedMonitor;
            var taskbar = new PixelRect(target.Bounds.Left, target.WorkArea.Bottom, target.Bounds.Right,
                                        target.Bounds.Bottom);
            return new DesktopGeometrySnapshot(new TaskbarSnapshot(TaskbarEdge.Bottom, taskbar, target.Bounds,
                                                                   target.WorkArea, false, target.Dpi.Y),
                                               new MonitorSnapshot(target.Handle, target.Bounds, target.WorkArea, target.Dpi),
                                               TaskbarPresence.Visible, DisplayTrackingState.Tracked, null, null,
                                               target.DeviceName);
        }

        public FullscreenObservation CaptureFullscreen(nint panelWindowHandle, MonitorSnapshot panelMonitor)
        {
            DockedObservationCount++;
            return new FullscreenObservation(FullscreenState, true, null, PanelWindowActivation.PreserveForeground,
                                             PanelWindowZOrder.PreserveNormal);
        }

        public void PlaceWindowedWithoutActivation(nint windowHandle, PixelRect bounds)
        {
            if (FailWindowedPlacement == true)
            {
                throw new InvalidOperationException("Injected native placement failure.");
            }

            WindowedBounds.Add(bounds);
        }

        public void RaiseEnvironmentEvents()
        {
            EnvironmentChanged?.Invoke(this, EventArgs.Empty);
            ForegroundChanged?.Invoke(this, EventArgs.Empty);
        }

        public void RequestTrayMode(WindowDisplayMode mode) => TrayWindowDisplayModeRequested?.Invoke(this, mode);
        public void Attach(nint windowHandle) { }
        public bool RegisterHotKey(nint windowHandle, int identifier, uint virtualKey) => true;
        public void UnregisterHotKey(nint windowHandle, int identifier) { }
        public bool BeginTopResize(nint windowHandle) => true;
        public void PlaceWithoutActivation(nint windowHandle, PixelRect bounds) => DockedBounds.Add(bounds);
        public void ConfigureWindowDisplayMode(nint windowHandle, WindowDisplayMode mode) => NativeModes.Add(mode);
        public void ApplyWindowCaptionTheme(nint windowHandle, WindowCaptionColors? colors) => CaptionColors.Add(colors);
        public void ActivateOnExplicitRequest(nint windowHandle) => ActivationCount++;
        public PanelClientLayout? CapturePanelClientLayout(nint windowHandle) => ClientLayout;
        public IReadOnlyList<WindowedMonitor> CaptureWindowedMonitors(nint windowHandle) => Monitors;
        public WindowedWindowObservation CaptureWindowedWindow(nint windowHandle) => WindowedWindow;
        public void SetTrayWindowDisplayMode(WindowDisplayMode mode) => _committedTrayMode = mode;
        public void SetTrayPanelVisible(bool isVisible) { }
        public void RecreateTrayIcon(bool isVisible) => RecreatedTrayStates.Add((isVisible, _committedTrayMode));
        public void Dispose() { }
    }

    private sealed class NullDiagnosticLog : IDiagnosticLog
    {
        public void Write(DiagnosticLevel level, string subsystem, string operation, string message,
                          Exception? exception = null) { }
    }
}
