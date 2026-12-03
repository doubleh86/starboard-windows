using System.Text.Json;
using Starboard.Modules.Preferences.Contracts;
using DesktopContracts = Starboard.Modules.DesktopIntegration.Contracts;

namespace Starboard.ArchitectureTests;

[TestClass]
public sealed class WindowModeContractTests
{
    private static readonly string[] _modeNames = ["Docked", "Windowed"];
    private static readonly int[] _modeValues = [0, 1];

    [TestMethod]
    public void ModeAndPlacementContractsAreModuleOwnedWithMatchingValues()
    {
        Assert.AreSame(typeof(DesktopContracts.PanelMode).Assembly, typeof(DesktopContracts.WindowDisplayMode).Assembly);
        Assert.AreSame(typeof(DesktopContracts.PanelMode).Assembly, typeof(DesktopContracts.WindowedPlacement).Assembly);
        Assert.AreSame(typeof(AppSettings).Assembly, typeof(WindowDisplayMode).Assembly);
        Assert.AreSame(typeof(AppSettings).Assembly, typeof(WindowedPlacement).Assembly);

        CollectionAssert.AreEqual(_modeNames, Enum.GetNames<WindowDisplayMode>());
        CollectionAssert.AreEqual(_modeNames, Enum.GetNames<DesktopContracts.WindowDisplayMode>());
        CollectionAssert.AreEqual(_modeValues, Enum.GetValuesAsUnderlyingType<WindowDisplayMode>());
        CollectionAssert.AreEqual(_modeValues, Enum.GetValuesAsUnderlyingType<DesktopContracts.WindowDisplayMode>());
    }

    [TestMethod]
    public void MissingModeAndPlacementRetainDockedDefaults()
    {
        var defaults = new AppSettings();
        var legacy = JsonSerializer.Deserialize<AppSettings>("""{"schemaVersion":7,"collapsedHeightDip":235}""",
                                                             JsonSerializerOptions.Web);

        Assert.IsNotNull(legacy);
        Assert.AreEqual(235d, legacy.CollapsedHeightDip);
        Assert.AreEqual(200d, defaults.CollapsedHeightDip);
        Assert.AreEqual(WindowDisplayMode.Docked, defaults.WindowDisplayMode);
        Assert.AreEqual(defaults.WindowDisplayMode, legacy.WindowDisplayMode);
        Assert.IsNull(defaults.WindowedPlacement);
        Assert.IsNull(legacy.WindowedPlacement);
    }

    [TestMethod]
    public void PreferencesPlacementRoundTripsNormalBoundsIndependentlyOfMaximization()
    {
        var desktopPlacement = new DesktopContracts.WindowedPlacement(-8.5, 32,
                                                                      DesktopContracts.WindowedPlacement.DefaultWidthDip,
                                                                      DesktopContracts.WindowedPlacement.DefaultHeightDip,
                                                                      @"\\.\DISPLAY2",
                                                                      new DesktopContracts.DisplayDpi(120, 144));
        var placement = new WindowedPlacement(desktopPlacement.LeftOffsetDip, desktopPlacement.TopOffsetDip,
                                              desktopPlacement.WidthDip, desktopPlacement.HeightDip,
                                              desktopPlacement.MonitorDeviceName,
                                              desktopPlacement.CapturedDpi.X, desktopPlacement.CapturedDpi.Y);
        Assert.IsFalse(desktopPlacement.IsMaximized);
        Assert.IsFalse(placement.IsMaximized);
        Assert.AreEqual(960d, placement.WidthDip);
        Assert.AreEqual(600d, placement.HeightDip);

        var settings = new AppSettings
        {
            WindowDisplayMode = WindowDisplayMode.Windowed,
            WindowedPlacement = placement with { IsMaximized = true },
        };

        var json = JsonSerializer.Serialize(settings, JsonSerializerOptions.Web);
        StringAssert.Contains(json, "\"windowDisplayMode\":1");
        StringAssert.Contains(json, "\"windowedPlacement\":");
        Assert.AreEqual(settings, JsonSerializer.Deserialize<AppSettings>(json, JsonSerializerOptions.Web));
    }
}
