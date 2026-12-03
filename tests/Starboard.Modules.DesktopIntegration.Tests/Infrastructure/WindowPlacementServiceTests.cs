using System.Windows.Forms;
using Starboard.Modules.DesktopIntegration.Contracts;
using Starboard.Modules.DesktopIntegration.Infrastructure;
using Starboard.Modules.DesktopIntegration.Infrastructure.Interop;

namespace Starboard.Modules.DesktopIntegration.Tests.Infrastructure;

[TestClass]
public sealed class WindowPlacementServiceTests
{
    private const long _ExtendedStyleTopmost = 0x00000008L;

    [STATestMethod]
    public void WindowedPolicyRemovesDockedStylesAndPositionsTheSameHiddenHwnd()
    {
        using var window = new Form();
        var handle = window.Handle;
        WindowPlacementService.ConfigureToolWindow(handle);
        var dockedStyle = NativeMethods.GetWindowLongPtrW(handle, NativeMethods.WindowLongExtendedStyle).ToInt64();
        Assert.AreEqual(NativeMethods.ExtendedStyleToolWindow, dockedStyle & NativeMethods.ExtendedStyleToolWindow);
        _ = NativeMethods.SetWindowLongPtrW(handle, NativeMethods.WindowLongExtendedStyle,
                                            new nint(dockedStyle | NativeMethods.ExtendedStyleNoActivate));
        Assert.IsTrue(NativeMethods.SetWindowPos(handle, new nint(-1), 0, 0, 0, 0,
                                                 NativeMethods.SetWindowPositionNoMove |
                                                 NativeMethods.SetWindowPositionNoSize |
                                                 NativeMethods.SetWindowPositionNoActivate));

        WindowPlacementService.ConfigureWindowedWindow(handle);
        var requestedBounds = new PixelRect(40, 80, 760, 560);
        WindowPlacementService.PlaceWindowedWithoutActivation(handle, requestedBounds);

        var windowedStyle = NativeMethods.GetWindowLongPtrW(handle, NativeMethods.WindowLongExtendedStyle).ToInt64();
        Assert.AreEqual(0L, windowedStyle & (_ExtendedStyleTopmost | NativeMethods.ExtendedStyleToolWindow |
                                             NativeMethods.ExtendedStyleNoActivate));
        Assert.AreEqual(handle, window.Handle);
        Assert.IsFalse(NativeMethods.IsWindowVisible(handle));
        Assert.IsTrue(NativeMethods.GetWindowRect(handle, out var bounds));
        Assert.AreEqual(requestedBounds, new PixelRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));

        WindowPlacementService.ConfigureToolWindow(handle);
        var restoredStyle = NativeMethods.GetWindowLongPtrW(handle, NativeMethods.WindowLongExtendedStyle).ToInt64();
        Assert.AreEqual(NativeMethods.ExtendedStyleToolWindow, restoredStyle & NativeMethods.ExtendedStyleToolWindow);
    }
}
