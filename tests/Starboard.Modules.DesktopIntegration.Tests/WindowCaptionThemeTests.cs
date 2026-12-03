using Starboard.Modules.DesktopIntegration.Infrastructure.Interop;
using Starboard.SharedKernel.Diagnostics;

namespace Starboard.Modules.DesktopIntegration.Tests;

[TestClass]
public sealed class WindowCaptionThemeTests
{
    [TestMethod]
    public void ThemeAndHighContrastUseColorRefAndRestoreSystemDefaults()
    {
        var writes = new List<(nint Window, uint Attribute, uint Value)>();
        var highContrast = false;
        var theme = new WindowCaptionTheme(new TestLog(), (window, attribute, value) =>
        {
            writes.Add((window, attribute, value));
            return 0;
        }, () => true, () => highContrast);
        var colors = WindowCaptionColors.FromHex("#102030", "#A0B0C0");

        Assert.AreEqual(0x302010u, colors.Background);
        Assert.AreEqual(0xC0B0A0u, colors.Foreground);
        theme.Apply(123, colors);
        CollectionAssert.AreEqual(new uint[] { 20, 34, 35, 36 }, writes.Select(write => write.Attribute).ToArray());
        Assert.IsTrue(writes.All(write => write.Window == 123));
        Assert.AreEqual(1u, writes[0].Value);
        Assert.AreEqual(0x3A2A1Au, writes[2].Value);
        Assert.AreEqual(0xC0B0A0u, writes[3].Value);

        writes.Clear();
        highContrast = true;
        theme.Apply(123, colors);
        CollectionAssert.AreEqual(new uint[] { 0, uint.MaxValue, uint.MaxValue, uint.MaxValue },
                                  writes.Select(write => write.Value).ToArray());
        writes.Clear();
        highContrast = false;
        theme.Apply(123, null);
        CollectionAssert.AreEqual(new uint[] { 0, uint.MaxValue, uint.MaxValue, uint.MaxValue },
                                  writes.Select(write => write.Value).ToArray());
    }

    [TestMethod]
    public void LightThemeAndUnsupportedWindowsPreserveNativeFallback()
    {
        var supported = true;
        var writes = new List<uint>();
        var theme = new WindowCaptionTheme(new TestLog(), (_, _, value) =>
        {
            writes.Add(value);
            return 0;
        }, () => supported, () => false);

        theme.Apply(123, WindowCaptionColors.FromHex("#FFFFFF", "#123456"));
        Assert.AreEqual(0u, writes[0]);
        Assert.AreEqual(0x563412u, writes[3]);
        writes.Clear();
        supported = false;
        theme.Apply(123, WindowCaptionColors.FromHex("#102030", "#A0B0C0"));
        supported = true;
        theme.Apply(0, null);
        Assert.IsEmpty(writes);
        Assert.ThrowsExactly<ArgumentException>(() => WindowCaptionColors.FromHex("invalid", "#123456"));
    }

    [TestMethod]
    public void NativeFailureRestoresAllColorsAndReportsMetadataOnce()
    {
        var log = new TestLog();
        var writes = new List<(uint Attribute, uint Value)>();
        var theme = new WindowCaptionTheme(log, (_, attribute, value) =>
        {
            writes.Add((attribute, value));
            return attribute == 35 && value != uint.MaxValue ? unchecked((int)0x80070057) : 0;
        }, () => true, () => false);
        var colors = WindowCaptionColors.FromHex("#102030", "#A0B0C0");

        theme.Apply(123, colors);
        theme.Apply(123, colors);

        Assert.HasCount(16, writes);
        CollectionAssert.AreEqual(new uint[] { 0, uint.MaxValue, uint.MaxValue, uint.MaxValue },
                                  writes.Skip(4).Take(4).Select(write => write.Value).ToArray());
        Assert.AreEqual(1, log.WarningCount);
    }

    private sealed class TestLog : IDiagnosticLog
    {
        internal int WarningCount { get; private set; }

        public void Write(DiagnosticLevel level, string subsystem, string operation, string message,
                          Exception? exception = null)
        {
            Assert.AreEqual("ApplyWindowCaptionTheme", operation);
            StringAssert.Contains(message, "Error=-2147024809; ResetError=0");
            WarningCount++;
        }
    }
}
