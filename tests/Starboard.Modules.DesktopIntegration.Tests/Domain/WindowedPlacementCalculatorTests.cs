using Starboard.Modules.DesktopIntegration.Contracts;
using Starboard.Modules.DesktopIntegration.Domain;

namespace Starboard.Modules.DesktopIntegration.Tests.Domain;

[TestClass]
public sealed class WindowedPlacementCalculatorTests
{
    private static readonly WindowedMonitor _Primary = new(1, "DISPLAY1", new PixelRect(0, 0, 2560, 1440),
                                                           new PixelRect(32, 48, 2560, 1440),
                                                           new DisplayDpi(96, 96), true);
    private static readonly WindowedMonitor _Secondary = new(2, "DISPLAY2", new PixelRect(-2560, 0, 0, 1600),
                                                             new PixelRect(-2560, 40, 0, 1600),
                                                             new DisplayDpi(192, 192), false);

    [TestMethod]
    [DataRow(96, 32, 16, 640, 400)]
    [DataRow(120, 40, 20, 800, 500)]
    [DataRow(144, 48, 24, 960, 600)]
    [DataRow(192, 64, 32, 1280, 800)]
    public void CaptureAndRestoreUseWorkAreaOriginAndTargetDpi(int dpi, int left, int top, int width, int height)
    {
        var source = new PixelRect(-2496, 72, -1216, 872);
        var saved = WindowedPlacementCalculator.Capture(source, _Secondary, true) with { MonitorDeviceName = "display2" };
        var target = _Secondary with { Dpi = new DisplayDpi((uint)dpi, (uint)dpi) };

        var result = WindowedPlacementCalculator.Resolve(saved, [_Primary, target], _Primary.Handle);

        Assert.AreEqual(new DisplayDpi(192, 192), saved.CapturedDpi);
        Assert.AreEqual(target, result.Monitor);
        Assert.AreEqual(new PixelRect(-2560 + left, 40 + top, -2560 + left + width, 40 + top + height), result.Bounds);
        Assert.IsTrue(result.IsMaximized);
    }

    [TestMethod]
    public void RestoreClampsPartialPlacementAndCentersFullyOffscreenPlacement()
    {
        var saved = new WindowedPlacement(-20, 1350, 800, 500, _Primary.DeviceName, _Primary.Dpi);

        var partial = WindowedPlacementCalculator.Resolve(saved, [_Primary], 0);
        var offscreen = WindowedPlacementCalculator.Resolve(saved with { TopOffsetDip = 1392 }, [_Primary], 0);

        Assert.AreEqual(new PixelRect(32, 940, 832, 1440), partial.Bounds);
        Assert.AreEqual(new PixelRect(896, 494, 1696, 994), offscreen.Bounds);
    }

    [TestMethod]
    public void MissingDeviceFallsBackToDockedMonitorThenPrimaryAndUsesDefaultSize()
    {
        var saved = new WindowedPlacement(16, 32, 600, 480, "Disconnected", new DisplayDpi(120, 120), true);

        var docked = WindowedPlacementCalculator.Resolve(saved, [_Primary, _Secondary], _Secondary.Handle);
        var primary = WindowedPlacementCalculator.Resolve(saved, [_Secondary, _Primary], 42);

        Assert.AreEqual(_Secondary, docked.Monitor);
        Assert.AreEqual(new PixelRect(-2240, 220, -320, 1420), docked.Bounds);
        Assert.AreEqual(new WindowedMinimumSize(640, 360), docked.MinimumSize);
        Assert.AreEqual(_Primary, primary.Monitor);
        Assert.AreEqual(new PixelRect(816, 444, 1776, 1044), primary.Bounds);
        Assert.IsTrue(primary.IsMaximized);
    }

    [TestMethod]
    public void DockedFallbackMatchesDeviceEvenWhenAHandleWasReassigned()
    {
        var reattached = _Secondary with { Handle = 42 };
        var otherMonitor = _Primary with { Handle = _Secondary.Handle };

        var result = WindowedPlacementCalculator.Resolve(null, [otherMonitor, reattached], _Secondary.Handle,
                                                         _Secondary.DeviceName.ToLowerInvariant());

        Assert.AreEqual(reattached, result.Monitor);
    }

    [TestMethod]
    public void InvalidPlacementDefaultsToNormalAndFitsSmallWorkAreaWithoutPrimary()
    {
        var smallWorkArea = new PixelRect(-800, 0, 0, 500);
        var smallMonitor = _Secondary with { WorkArea = smallWorkArea };
        var invalid = new WindowedPlacement(0, 0, double.NaN, 480, smallMonitor.DeviceName, smallMonitor.Dpi, true);

        var result = WindowedPlacementCalculator.Resolve(invalid, [smallMonitor], 0);

        Assert.AreEqual(smallWorkArea, result.Bounds);
        Assert.AreEqual(new WindowedMinimumSize(400, 250), result.MinimumSize);
        Assert.IsFalse(result.IsMaximized);
        Assert.ThrowsExactly<InvalidOperationException>(() => WindowedPlacementCalculator.Resolve(null, [], 0));
    }

    [TestMethod]
    public void ResolveRetainsSavedNormalSizeBelowTheNewMinimum()
    {
        var saved = new WindowedPlacement(10, 20, 540, 300, _Secondary.DeviceName, new DisplayDpi(96, 96));

        var result = WindowedPlacementCalculator.Resolve(saved, [_Primary, _Secondary], 0);

        Assert.AreEqual(new PixelRect(-2540, 80, -1460, 680), result.Bounds);
        Assert.AreEqual(new WindowedMinimumSize(540, 300), result.MinimumSize);
    }

    [TestMethod]
    public void ResolveScalesEachAxisAndRoundsOnlyFinalOffsetAndSize()
    {
        var target = _Primary with { Dpi = new DisplayDpi(120, 144) };
        var saved = new WindowedPlacement(2, 3, 257.2, 201, _Primary.DeviceName, new DisplayDpi(192, 96));

        var result = WindowedPlacementCalculator.Resolve(saved, [target], 0);

        Assert.AreEqual(new PixelRect(35, 53, 357, 355), result.Bounds);
    }
}
