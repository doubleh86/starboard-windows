using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Starboard.Modules.DesktopIntegration;
using Starboard.Modules.DesktopIntegration.Contracts;
using Starboard.Modules.DesktopIntegration.Domain;
using Starboard.Modules.DesktopIntegration.Infrastructure;
using Starboard.Modules.DesktopIntegration.Infrastructure.Interop;
using Starboard.SharedKernel.Diagnostics;

namespace Starboard.IntegrationTests;

[TestClass]
public sealed partial class DesktopWindowIntegrationTests
{
    [TestMethod]
    public void SessionReturnDuplicateReverseNotificationsKeepGeometryModeVisibilityAndForegroundPolicy()
    {
        var runtime = new FakeDesktopIntegrationRuntime();
        using var module = CreateModule(runtime);
        var checks = 0;
        module.PanelLayoutCheckRequested += (_, _) => checks++;
        module.Attach(42, new PanelOptions(236));
        module.SetPanelEngaged(true);
        var before = runtime.Placements[runtime.Placements.Count - 1];
        foreach (var kind in new nuint[] { 8, 1, 4, 4, 15 })
        {
            var message = new WindowMessage(42, DesktopIntegrationModule.WindowMessageSessionChange, kind, 12);
            Assert.IsFalse(module.HandleWindowMessage(message));
        }

        Assert.AreEqual(1L, module.LayoutRecoveryRevision);
        Assert.AreEqual(before, runtime.Placements[runtime.Placements.Count - 1]);
        Assert.IsTrue(checks > 1);
        Assert.AreEqual(0, runtime.ActivationCount);
        module.ToggleExpanded();
        var expanded = runtime.Placements[runtime.Placements.Count - 1];
        module.HandleWindowMessage(new WindowMessage(42, DesktopIntegrationModule.WindowMessageSessionChange, 1, 12));
        Assert.AreEqual(expanded, runtime.Placements[runtime.Placements.Count - 1]);
        module.SetPanelVisible(false);
        var hiddenChecks = checks;
        var hiddenPlacements = runtime.Placements.Count;
        module.HandleWindowMessage(new WindowMessage(42, DesktopIntegrationModule.WindowMessageSessionChange, 4, 12));
        module.Refresh();
        Assert.AreEqual(hiddenChecks, checks);
        Assert.AreEqual(hiddenPlacements, runtime.Placements.Count);
        Assert.AreEqual(0, runtime.ActivationCount);
    }

    [TestMethod]
    public void SessionReturnForeignWindowSessionOrUncertainGeometryDoesNotRequestInternalRecovery()
    {
        var runtime = new FakeDesktopIntegrationRuntime();
        using var module = CreateModule(runtime);
        module.Attach(42, new PanelOptions(200));
        var checks = 0;
        module.PanelLayoutCheckRequested += (_, _) => checks++;
        module.HandleWindowMessage(new WindowMessage(42, DesktopIntegrationModule.WindowMessageSessionChange, 4, 99));
        module.HandleWindowMessage(new WindowMessage(99, DesktopIntegrationModule.WindowMessageSessionChange, 4, 12));
        Assert.AreEqual(0, checks);
        Assert.AreEqual(0L, module.LayoutRecoveryRevision);
        runtime.Geometry = runtime.Geometry with { TrackingState = DisplayTrackingState.Fallback };
        module.HandleWindowMessage(new WindowMessage(42, DesktopIntegrationModule.WindowMessageSessionChange, 4, 12));
        Assert.AreEqual(0, checks);
        runtime.Geometry = CreateDefaultGeometry();
        module.Refresh();
        Assert.AreEqual(1, checks);
        module.HandleWindowMessage(new WindowMessage(42, 0x0002, 0, 0));
        Assert.AreEqual(1, runtime.SessionDetachCount);
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task LocalWpfPanelPlacementPreservesForegroundAndRestoresCollapsedBounds()
    {
        if (OperatingSystem.IsWindows() == false)
        {
            Assert.Inconclusive("The WPF window smoke test is only available on Windows.");
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => RunLocalWpfPanelSmoke(completion));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        await completion.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(1)));
    }

    [TestMethod]
    public void ReconcileDisplayAndDpiChangesUsesLatestSafeGeometryWithoutActivation()
    {
        var runtime = new FakeDesktopIntegrationRuntime
        {
            Geometry = CreateGeometry(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040),
                                      new PixelRect(0, 1040, 1920, 1080), new DisplayDpi(96, 96)),
        };
        using var module = CreateModule(runtime);
        module.Attach(new nint(42), new PanelOptions(200));

        Assert.AreEqual(new PixelRect(0, 840, 1920, 1040), runtime.Placements[0]);

        runtime.Geometry = CreateGeometry(new PixelRect(-2560, 0, 0, 1440), new PixelRect(-2560, 0, 0, 1400),
                                          new PixelRect(-2560, 1400, 0, 1440), new DisplayDpi(144, 144));
        runtime.RaiseEnvironmentChanged();

        Assert.AreEqual(new PixelRect(-2560, 1100, 0, 1400), runtime.Placements[runtime.Placements.Count - 1]);

        var suggestedRectangle = new NativeRect
        {
            Left = -2500,
            Top = 1000,
            Right = -100,
            Bottom = 1300,
        };
        var rectanglePointer = Marshal.AllocHGlobal(Marshal.SizeOf<NativeRect>());
        try
        {
            Marshal.StructureToPtr(suggestedRectangle, rectanglePointer, false);
            _ = module.HandleWindowMessage(new WindowMessage(new nint(42),
                                                             DesktopIntegrationModule.WindowMessageDpiChanged,
                                                             PackDpi(144, 144), rectanglePointer));
        }
        finally
        {
            Marshal.FreeHGlobal(rectanglePointer);
        }

        Assert.AreEqual(new PixelRect(-2560, 1100, 0, 1400), runtime.Placements[runtime.Placements.Count - 1]);
        Assert.AreEqual(0, runtime.ActivationCount);
    }

    [TestMethod]
    public void ReconcileAfterWorkAreaWidensKeepsUncertainFrameThenRestoresFullWidth()
    {
        var runtime = new FakeDesktopIntegrationRuntime
        {
            Geometry = CreateGeometry(new PixelRect(0, 0, 1040, 1080), new PixelRect(0, 0, 1040, 1040),
                                      new PixelRect(0, 1040, 1040, 1080), new DisplayDpi(96, 96)),
        };
        using var module = CreateModule(runtime);
        module.Attach(new nint(42), new PanelOptions(236));
        module.SetPanelEngaged(true);
        var narrowBounds = new PixelRect(0, 804, 1040, 1040);
        Assert.AreEqual(narrowBounds, runtime.Placements[^1]);

        var recoveredGeometry = CreateDefaultGeometry();
        runtime.Geometry = recoveredGeometry with
        {
            TaskbarPresence = TaskbarPresence.Unknown,
            TrackingState = DisplayTrackingState.Fallback,
        };
        runtime.RaiseEnvironmentChanged();
        Assert.AreEqual(narrowBounds, runtime.Placements[^1]);

        runtime.Geometry = recoveredGeometry with { TaskbarPresence = TaskbarPresence.Concealed };
        runtime.RaiseEnvironmentChanged();
        var fullWidthBounds = new PixelRect(0, 804, 1920, 1040);
        Assert.AreEqual(fullWidthBounds, runtime.Placements[^1]);

        runtime.Geometry = recoveredGeometry;
        runtime.RaiseEnvironmentChanged();
        Assert.AreEqual(fullWidthBounds, runtime.Placements[^1]);

        module.Refresh();
        runtime.Geometry = recoveredGeometry with
        {
            TaskbarPresence = TaskbarPresence.Unknown,
            TrackingState = DisplayTrackingState.Fallback,
        };
        runtime.RaiseEnvironmentChanged();
        Assert.AreEqual(fullWidthBounds, runtime.Placements[^1]);
        runtime.Geometry = recoveredGeometry;
        runtime.RaiseEnvironmentChanged();
        module.ToggleExpanded();
        module.ToggleExpanded();
        Assert.AreEqual(fullWidthBounds, runtime.Placements[^1]);
        Assert.AreEqual(0, runtime.ActivationCount);
    }

    [TestMethod]
    public void ReconcileActivePanelAfterEdgeAndDpiChangeReplacesContainedOldFrame()
    {
        var runtime = new FakeDesktopIntegrationRuntime
        {
            Geometry = CreateGeometry(new PixelRect(0, 0, 1040, 1080), new PixelRect(0, 0, 1040, 1040),
                                      new PixelRect(0, 1040, 1040, 1080), new DisplayDpi(96, 96)),
        };
        using var module = CreateModule(runtime);
        module.Attach(new nint(42), new PanelOptions(200));
        module.SetPanelEngaged(true);

        var monitorBounds = new PixelRect(0, 0, 1920, 1080);
        var workArea = new PixelRect(0, 0, 1860, 1080);
        var dpi = new DisplayDpi(144, 144);
        runtime.Geometry = new DesktopGeometrySnapshot(
            new TaskbarSnapshot(TaskbarEdge.Right, new PixelRect(1860, 0, 1920, 1080),
                                monitorBounds, workArea, false, dpi.X),
            new MonitorSnapshot(new nint(2), monitorBounds, workArea, dpi),
            TaskbarPresence.Visible, DisplayTrackingState.Tracked, null, null);
        runtime.RaiseEnvironmentChanged();

        Assert.AreEqual(new PixelRect(1560, 0, 1860, 1080), runtime.Placements[^1]);
        module.Refresh();
        Assert.AreEqual(new PixelRect(1560, 0, 1860, 1080), runtime.Placements[^1]);
        Assert.AreEqual(0, runtime.ActivationCount);
    }

    [TestMethod]
    public void ReconcileUnknownTaskbarAfterMonitorRemovalUsesConnectedFallbackFrame()
    {
        var runtime = new FakeDesktopIntegrationRuntime
        {
            Geometry = CreateDefaultGeometry(),
        };
        using var module = CreateModule(runtime);
        module.Attach(new nint(42), new PanelOptions(200));
        module.SetPanelEngaged(true);

        var connectedGeometry = CreateGeometry(new PixelRect(-1280, 0, 0, 1024),
                                               new PixelRect(-1280, 0, 0, 984),
                                               new PixelRect(-1280, 984, 0, 1024),
                                               new DisplayDpi(96, 96), new nint(2));
        runtime.Geometry = connectedGeometry with
        {
            TaskbarPresence = TaskbarPresence.Unknown,
            TrackingState = DisplayTrackingState.Fallback,
        };
        runtime.RaiseEnvironmentChanged();
        var fallbackBounds = new PixelRect(-1280, 784, 0, 984);
        Assert.AreEqual(fallbackBounds, runtime.Placements[^1]);

        runtime.Geometry = connectedGeometry;
        module.Refresh();
        Assert.AreEqual(fallbackBounds, runtime.Placements[^1]);
        Assert.AreEqual(0, runtime.ActivationCount);
    }

    [TestMethod]
    public void ReconcileConcealedTaskbarAfterEdgeChangeDoesNotKeepOldAnchor()
    {
        var runtime = new FakeDesktopIntegrationRuntime
        {
            Geometry = CreateDefaultGeometry(),
        };
        using var module = CreateModule(runtime);
        module.Attach(new nint(42), new PanelOptions(200));
        module.SetPanelEngaged(true);

        var monitorBounds = new PixelRect(0, 0, 1920, 1080);
        var workArea = new PixelRect(0, 40, 1920, 1080);
        runtime.Geometry = new DesktopGeometrySnapshot(
            new TaskbarSnapshot(TaskbarEdge.Top, new PixelRect(0, 0, 1920, 40),
                                monitorBounds, workArea, true, 96),
            new MonitorSnapshot(new nint(1), monitorBounds, workArea, new DisplayDpi(96, 96)),
            TaskbarPresence.Concealed, DisplayTrackingState.Tracked, null, null);
        runtime.RaiseEnvironmentChanged();

        Assert.AreEqual(new PixelRect(0, 40, 1920, 240), runtime.Placements[^1]);
        Assert.AreEqual(0, runtime.ActivationCount);
    }

    [TestMethod]
    public void ReconcileUserHiddenAcrossFullscreenAndExplorerRecoveryRemainsHidden()
    {
        var runtime = new FakeDesktopIntegrationRuntime
        {
            Geometry = CreateDefaultGeometry(),
        };
        using var module = CreateModule(runtime);
        var presentations = new List<bool>();
        module.PanelPresentationRequested += presentations.Add;
        module.Attach(new nint(42), new PanelOptions(200));

        module.SetPanelVisible(false);
        runtime.Fullscreen = CreateFullscreen(PanelFullscreenState.FullscreenOnPanelMonitor);
        runtime.RaiseForegroundChanged();
        _ = module.HandleWindowMessage(new WindowMessage(new nint(42), unchecked((int)runtime.TaskbarCreatedMessage), 0,
                                                         0));
        runtime.Fullscreen = CreateFullscreen(PanelFullscreenState.Normal);
        runtime.RaiseForegroundChanged();

        Assert.HasCount(2, presentations);
        Assert.IsTrue(presentations[0]);
        Assert.IsFalse(presentations[1]);
        Assert.AreEqual(1, runtime.TrayRecreationCount);
        Assert.AreEqual(0, runtime.ActivationCount);
    }

    [TestMethod]
    public void ReconcileFullscreenEntryAndExitSuppressesThenRestoresWithoutFocusChange()
    {
        var runtime = new FakeDesktopIntegrationRuntime
        {
            Geometry = CreateDefaultGeometry(),
        };
        using var module = CreateModule(runtime);
        var presentations = new List<bool>();
        module.PanelPresentationRequested += presentations.Add;
        module.Attach(new nint(42), new PanelOptions(200));

        runtime.Fullscreen = CreateFullscreen(PanelFullscreenState.FullscreenOnPanelMonitor);
        runtime.RaiseForegroundChanged();
        module.ActivatePanel();

        Assert.AreEqual(0, runtime.ActivationCount);

        runtime.Fullscreen = CreateFullscreen(PanelFullscreenState.Normal);
        runtime.RaiseForegroundChanged();

        Assert.HasCount(3, presentations);
        Assert.IsTrue(presentations[0]);
        Assert.IsFalse(presentations[1]);
        Assert.IsTrue(presentations[2]);
        Assert.AreEqual(0, runtime.ActivationCount);
        Assert.AreEqual(new PixelRect(0, 840, 1920, 1040), runtime.Placements[runtime.Placements.Count - 1]);
    }

    [TestMethod]
    public void ExpandCollapseAndMonitorRemovalRestoresSameFrameOrLatestConnectedWorkArea()
    {
        var runtime = new FakeDesktopIntegrationRuntime
        {
            Geometry = CreateDefaultGeometry(),
        };
        using var module = CreateModule(runtime);
        module.Attach(new nint(42), new PanelOptions(200));
        var originalCollapsedBounds = runtime.Placements[runtime.Placements.Count - 1];

        module.ToggleExpanded();
        module.ToggleExpanded();

        Assert.AreEqual(originalCollapsedBounds, runtime.Placements[runtime.Placements.Count - 1]);

        module.ToggleExpanded();
        runtime.Geometry = CreateGeometry(new PixelRect(-1280, 0, 0, 1024), new PixelRect(-1280, 0, 0, 984),
                                          new PixelRect(-1280, 984, 0, 1024), new DisplayDpi(96, 96), new nint(2));
        module.ToggleExpanded();

        Assert.AreEqual(new PixelRect(-1280, 784, 0, 984), runtime.Placements[runtime.Placements.Count - 1]);
        Assert.AreEqual(0, runtime.ActivationCount);
    }

    [TestMethod]
    public void ExplicitSummonWithConcealedTaskbarShowsAndActivatesOnlyOutsideFullscreen()
    {
        var runtime = new FakeDesktopIntegrationRuntime
        {
            Geometry = CreateDefaultGeometry(TaskbarPresence.Concealed),
        };
        using var module = CreateModule(runtime);
        var presentations = new List<bool>();
        module.PanelPresentationRequested += presentations.Add;
        module.Attach(new nint(42), new PanelOptions(200));

        module.ActivatePanel();

        Assert.AreEqual(1, runtime.ActivationCount);
        Assert.HasCount(2, presentations);
        Assert.IsFalse(presentations[0]);
        Assert.IsTrue(presentations[1]);

        runtime.Fullscreen = CreateFullscreen(PanelFullscreenState.FullscreenOnPanelMonitor);
        runtime.RaiseForegroundChanged();
        module.ActivatePanel();

        Assert.AreEqual(1, runtime.ActivationCount);
        Assert.HasCount(3, presentations);
        Assert.IsFalse(presentations[0]);
        Assert.IsTrue(presentations[1]);
        Assert.IsFalse(presentations[2]);
    }

    [TestMethod]
    public void TraySignalsAfterExplorerRecoveryAreForwardedExactlyOnce()
    {
        var runtime = new FakeDesktopIntegrationRuntime
        {
            Geometry = CreateDefaultGeometry(),
        };
        using var module = CreateModule(runtime);
        var toggleCount = 0;
        var summonCount = 0;
        var exitCount = 0;
        module.PanelVisibilityToggleRequested += (_, _) => toggleCount++;
        module.PanelSummonRequested += (_, _) => summonCount++;
        module.ExitRequested += (_, _) => exitCount++;
        module.Attach(new nint(42), new PanelOptions(200));

        runtime.RaiseTraySignals();
        _ = module.HandleWindowMessage(new WindowMessage(new nint(42), unchecked((int)runtime.TaskbarCreatedMessage), 0,
                                                         0));
        runtime.RaiseTraySignals();

        Assert.AreEqual(2, toggleCount);
        Assert.AreEqual(2, summonCount);
        Assert.AreEqual(2, exitCount);
        Assert.AreEqual(1, runtime.TrayRecreationCount);
    }

    private static DesktopIntegrationModule CreateModule(FakeDesktopIntegrationRuntime runtime)
    {
        return new DesktopIntegrationModule(new NullDiagnosticLog(), runtime, false);
    }

    private static void RunLocalWpfPanelSmoke(TaskCompletionSource completion)
    {
        Window? window = null;
        DesktopIntegrationModule? module = null;

        try
        {
            var runtime = new LocalWindowSmokeRuntime();
            var foregroundBeforeShow = runtime.ForegroundWindow;
            window = new Window
            {
                AllowsTransparency = false,
                Height = 200,
                ResizeMode = ResizeMode.NoResize,
                ShowActivated = false,
                ShowInTaskbar = false,
                Topmost = false,
                Width = 900,
                WindowStyle = WindowStyle.None,
            };
            System.Windows.Shell.WindowChrome.SetWindowChrome(
                window,
                new System.Windows.Shell.WindowChrome
                {
                    CaptionHeight = 0,
                    CornerRadius = new CornerRadius(0),
                    GlassFrameThickness = new Thickness(0),
                    ResizeBorderThickness = new Thickness(0),
                    UseAeroCaptionButtons = false,
                });
            window.Show();

            var windowHandle = new WindowInteropHelper(window).Handle;
            module = new DesktopIntegrationModule(new NullDiagnosticLog(), runtime, false);
            module.SetPanelEngaged(true);
            module.PanelPresentationRequested += isVisible =>
            {
                if (isVisible == true)
                {
                    window.Show();
                    return;
                }

                window.Hide();
            };
            module.Attach(windowHandle, new PanelOptions(200));

            var collapsedBounds = runtime.GetWindowBounds(windowHandle);
            var workArea = runtime.CurrentGeometry.Monitor.WorkArea;
            Assert.AreEqual(TaskbarEdge.Bottom, runtime.CurrentGeometry.Taskbar.Edge);
            Assert.IsTrue(IsWithin(collapsedBounds, workArea));
            Assert.AreEqual(runtime.CurrentGeometry.Taskbar.TaskbarBounds.Top, collapsedBounds.Bottom);

            module.ToggleExpanded();
            var expandedBounds = runtime.GetWindowBounds(windowHandle);
            Assert.AreEqual(workArea, expandedBounds);

            module.ToggleExpanded();
            var restoredBounds = runtime.GetWindowBounds(windowHandle);
            Assert.AreEqual(collapsedBounds, restoredBounds);
            Assert.AreEqual(foregroundBeforeShow, runtime.ForegroundWindow);
            completion.SetResult();
        }
        catch (Exception exception)
        {
            completion.SetException(exception);
        }
        finally
        {
            module?.Dispose();
            window?.Close();
        }
    }

    private static bool IsWithin(PixelRect bounds, PixelRect workArea)
    {
        return bounds.IsEmpty == false &&
            bounds.Left >= workArea.Left &&
            bounds.Top >= workArea.Top &&
            bounds.Right <= workArea.Right &&
            bounds.Bottom <= workArea.Bottom;
    }

    private static DesktopGeometrySnapshot CreateDefaultGeometry(TaskbarPresence taskbarPresence = TaskbarPresence.Visible)
    {
        return CreateGeometry(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040),
                              new PixelRect(0, 1040, 1920, 1080), new DisplayDpi(96, 96), new nint(1), taskbarPresence);
    }

    private static DesktopGeometrySnapshot CreateGeometry(PixelRect monitorBounds, PixelRect workArea,
                                                          PixelRect taskbarBounds, DisplayDpi dpi,
                                                          nint monitorHandle = default,
                                                          TaskbarPresence taskbarPresence = TaskbarPresence.Visible)
    {
        if (monitorHandle == 0)
        {
            monitorHandle = new nint(1);
        }

        return new DesktopGeometrySnapshot(new TaskbarSnapshot(TaskbarEdge.Bottom, taskbarBounds, monitorBounds,
                                                               workArea, taskbarPresence != TaskbarPresence.Visible,
                                                               dpi.Y),
                                           new MonitorSnapshot(monitorHandle, monitorBounds, workArea, dpi),
                                           taskbarPresence, DisplayTrackingState.Tracked, null, null);
    }

    private static FullscreenObservation CreateFullscreen(PanelFullscreenState state)
    {
        return new FullscreenObservation(state, true, null, PanelWindowActivation.PreserveForeground,
                                         PanelWindowZOrder.PreserveNormal);
    }

    private static nuint PackDpi(uint dpiX, uint dpiY)
    {
        return dpiX | ((nuint)dpiY << 16);
    }

    private sealed class FakeDesktopIntegrationRuntime : IDesktopIntegrationRuntime
    {
        private nint _attachedWindow = 42;

        internal PanelClientLayout? ClientLayout { get; set; }

        internal int ClientCaptureCount { get; private set; }

        public PanelClientLayout? CapturePanelClientLayout(nint windowHandle)
        {
            Assert.AreEqual(_attachedWindow, windowHandle);
            ClientCaptureCount++;

            return ClientLayout;
        }

        internal int SessionDetachCount { get; private set; }

        public bool IsCurrentSessionNotification(WindowMessage message)
        {
            return SessionDetachCount == 0 && message.WindowHandle == _attachedWindow && message.LongParameter == 12;
        }

        public void DetachSessionNotifications() => SessionDetachCount++;

        public uint TaskbarCreatedMessage { get; } = 0xC123;

        public DesktopGeometrySnapshot Geometry { get; set; } = CreateDefaultGeometry();

        public FullscreenObservation Fullscreen { get; set; } =
            CreateFullscreen(PanelFullscreenState.Normal);

        public List<PixelRect> Placements { get; } = [];

        public int ActivationCount { get; private set; }

        public int TrayRecreationCount { get; private set; }

        public event EventHandler? EnvironmentChanged;

        public event EventHandler? ForegroundChanged;

        public event EventHandler? TrayToggleVisibilityRequested;

        public event EventHandler? TraySummonRequested;

        public event EventHandler? TrayExitRequested;

        public void Attach(nint windowHandle)
        {
            Assert.AreNotEqual(0, windowHandle);
            _attachedWindow = windowHandle;
        }

        public bool RegisterHotKey(nint windowHandle, int identifier, uint virtualKey)
        {
            _ = windowHandle;
            _ = identifier;
            _ = virtualKey;

            return true;
        }

        public void UnregisterHotKey(nint windowHandle, int identifier)
        {
            _ = windowHandle;
            _ = identifier;
        }

        public DesktopGeometrySnapshot CaptureGeometry(nint panelWindowHandle)
        {
            _ = panelWindowHandle;
            return Geometry;
        }

        public FullscreenObservation CaptureFullscreen(nint panelWindowHandle, MonitorSnapshot panelMonitor)
        {
            _ = panelWindowHandle;
            _ = panelMonitor;

            return Fullscreen;
        }

        public void PlaceWithoutActivation(nint windowHandle, PixelRect bounds)
        {
            _ = windowHandle;
            Placements.Add(bounds);
        }

        public IReadOnlyList<WindowedMonitor> CaptureWindowedMonitors(nint windowHandle)
        {
            var monitor = Geometry.Monitor;
            return [new WindowedMonitor(monitor.Handle, "TestDisplay", monitor.Bounds, monitor.WorkArea,
                                        monitor.Dpi, true)];
        }

        public WindowedWindowObservation CaptureWindowedWindow(nint windowHandle) => default;

        public void ConfigureWindowDisplayMode(nint windowHandle, WindowDisplayMode mode)
        {
            if (windowHandle != 42 && mode == WindowDisplayMode.Windowed)
            {
                WindowPlacementService.ConfigureWindowedWindow(windowHandle);
            }
        }

        public void PlaceWindowedWithoutActivation(nint windowHandle, PixelRect bounds)
        {
            Placements.Add(bounds);
        }

        public bool BeginTopResize(nint windowHandle)
        {
            _ = windowHandle;
            return false;
        }

        public void ActivateOnExplicitRequest(nint windowHandle)
        {
            _ = windowHandle;
            ActivationCount++;
        }

        public void SetTrayPanelVisible(bool isVisible)
        {
            _ = isVisible;
        }

        public void RecreateTrayIcon(bool isVisible)
        {
            _ = isVisible;
            TrayRecreationCount++;
        }

        public void Dispose()
        {
        }

        internal void RaiseEnvironmentChanged()
        {
            EnvironmentChanged?.Invoke(this, EventArgs.Empty);
        }

        internal void RaiseForegroundChanged()
        {
            ForegroundChanged?.Invoke(this, EventArgs.Empty);
        }

        internal void RaiseTraySignals()
        {
            TrayToggleVisibilityRequested?.Invoke(this, EventArgs.Empty);
            TraySummonRequested?.Invoke(this, EventArgs.Empty);
            TrayExitRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class LocalWindowSmokeRuntime : IDesktopIntegrationRuntime
    {
        private readonly DesktopNativeApi _nativeApi = new();
        private readonly TaskbarService _taskbarService;

        internal LocalWindowSmokeRuntime()
        {
            _taskbarService = new TaskbarService(_nativeApi);
        }

        public uint TaskbarCreatedMessage => 0;

        internal nint ForegroundWindow => _nativeApi.GetForegroundWindow();

        internal DesktopGeometrySnapshot CurrentGeometry { get; private set; } =
            CreateDefaultGeometry();

        public event EventHandler? EnvironmentChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? ForegroundChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? TrayToggleVisibilityRequested
        {
            add { }
            remove { }
        }

        public event EventHandler? TraySummonRequested
        {
            add { }
            remove { }
        }

        public event EventHandler? TrayExitRequested
        {
            add { }
            remove { }
        }

        public void Attach(nint windowHandle)
        {
            WindowPlacementService.ConfigureToolWindow(windowHandle);
        }

        public bool RegisterHotKey(nint windowHandle, int identifier, uint virtualKey)
        {
            _ = windowHandle;
            _ = identifier;
            _ = virtualKey;

            return true;
        }

        public void UnregisterHotKey(nint windowHandle, int identifier)
        {
            _ = windowHandle;
            _ = identifier;
        }

        public DesktopGeometrySnapshot CaptureGeometry(nint panelWindowHandle)
        {
            CurrentGeometry = _taskbarService.CaptureLatest(panelWindowHandle);
            return CurrentGeometry;
        }

        public FullscreenObservation CaptureFullscreen(nint panelWindowHandle, MonitorSnapshot panelMonitor)
        {
            _ = panelWindowHandle;
            _ = panelMonitor;

            return CreateFullscreen(PanelFullscreenState.Normal);
        }

        public void PlaceWithoutActivation(nint windowHandle, PixelRect bounds)
        {
            WindowPlacementService.PlaceWithoutActivation(windowHandle, bounds);
        }

        public bool BeginTopResize(nint windowHandle)
        {
            _ = windowHandle;
            return false;
        }

        public void ActivateOnExplicitRequest(nint windowHandle)
        {
            throw new InvalidOperationException("The background placement smoke test must not activate its panel.");
        }

        public void SetTrayPanelVisible(bool isVisible)
        {
            _ = isVisible;
        }

        public void RecreateTrayIcon(bool isVisible)
        {
            _ = isVisible;
        }

        public PixelRect GetWindowBounds(nint windowHandle)
        {
            return _nativeApi.GetWindowBounds(windowHandle);
        }

        public void Dispose()
        {
        }
    }

    private sealed class NullDiagnosticLog : IDiagnosticLog
    {
        public void Write(DiagnosticLevel level, string subsystem, string operation, string message,
                          Exception? exception = null)
        {
            _ = level;
            _ = subsystem;
            _ = operation;
            _ = message;
            _ = exception;
        }
    }
}
