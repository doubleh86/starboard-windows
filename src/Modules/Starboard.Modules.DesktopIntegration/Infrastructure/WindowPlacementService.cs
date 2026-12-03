using System.ComponentModel;
using System.Runtime.InteropServices;
using Starboard.Modules.DesktopIntegration.Contracts;
using Starboard.Modules.DesktopIntegration.Infrastructure.Interop;

namespace Starboard.Modules.DesktopIntegration.Infrastructure;

internal readonly record struct WindowedWindowObservation(PixelRect? NormalBounds, bool IsMaximized,
                                                          nint MonitorHandle, DisplayDpi Dpi);

internal static class WindowPlacementService
{
    internal static void ConfigureToolWindow(nint windowHandle)
    {
        var currentWindowStyle = ReadWindowStyle(windowHandle, NativeMethods.WindowLongStyle);
        var updatedWindowStyle = new nint(currentWindowStyle | NativeMethods.WindowStyleThickFrame);
        SetWindowStyle(windowHandle, NativeMethods.WindowLongStyle, updatedWindowStyle);

        ConfigureWindowBand(windowHandle, WindowDisplayMode.Docked);
    }

    internal static void ConfigureWindowedWindow(nint windowHandle)
    {
        ConfigureWindowBand(windowHandle, WindowDisplayMode.Windowed);
    }

    private static void ConfigureWindowBand(nint windowHandle, WindowDisplayMode mode)
    {
        var currentStyle = ReadWindowStyle(windowHandle, NativeMethods.WindowLongExtendedStyle);
        var style = currentStyle &
            ~(NativeMethods.ExtendedStyleNoActivate | NativeMethods.ExtendedStyleToolWindow);
        if (mode == WindowDisplayMode.Docked)
        {
            style |= NativeMethods.ExtendedStyleToolWindow;
        }

        SetWindowStyle(windowHandle, NativeMethods.WindowLongExtendedStyle, new nint(style));

        if (NativeMethods.SetWindowPos(windowHandle, NativeMethods.NotTopMost, 0, 0, 0, 0,
                                       NativeMethods.SetWindowPositionNoSize |
                                       NativeMethods.SetWindowPositionNoMove |
                                       NativeMethods.SetWindowPositionNoActivate |
                                       NativeMethods.SetWindowPositionNoOwnerZOrder |
                                       NativeMethods.SetWindowPositionFrameChanged) == false)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    internal static void PlaceWithoutActivation(nint windowHandle, PixelRect rectangle)
    {
        PlaceWithoutActivation(windowHandle, rectangle, NativeMethods.SetWindowPositionShowWindow);
    }

    internal static void PlaceWindowedWithoutActivation(nint windowHandle, PixelRect rectangle)
    {
        PlaceWithoutActivation(windowHandle, rectangle, NativeMethods.SetWindowPositionNoOwnerZOrder);
    }

    internal static bool RestoreNormalStateWithoutActivation(nint windowHandle)
    {
        if (NativeMethods.IsWindowVisible(windowHandle) == false ||
            (NativeMethods.IsZoomed(windowHandle) == false && NativeMethods.IsIconic(windowHandle) == false))
        {
            return false;
        }

        _ = NativeMethods.ShowWindow(windowHandle, NativeMethods.ShowNormalWithoutActivation);
        if (NativeMethods.IsZoomed(windowHandle) == true || NativeMethods.IsIconic(windowHandle) == true)
        {
            throw new InvalidOperationException("Windows did not restore the normal window state.");
        }

        return true;
    }

    internal static void MaximizeWithoutActivation(nint windowHandle)
    {
        if (NativeMethods.IsWindowVisible(windowHandle) == false)
        {
            throw new InvalidOperationException("Only a presented window can be maximized.");
        }

        if (NativeMethods.IsZoomed(windowHandle) == true)
        {
            return;
        }

        var extendedStyle = ReadWindowStyle(windowHandle, NativeMethods.WindowLongExtendedStyle);
        SetWindowStyle(windowHandle, NativeMethods.WindowLongExtendedStyle,
                       new nint(extendedStyle | NativeMethods.ExtendedStyleNoActivate));
        try
        {
            _ = NativeMethods.ShowWindow(windowHandle, NativeMethods.ShowMaximized);
            if (NativeMethods.IsZoomed(windowHandle) == false)
            {
                throw new InvalidOperationException("Windows did not maximize the normal window.");
            }
        }
        finally
        {
            SetWindowStyle(windowHandle, NativeMethods.WindowLongExtendedStyle, new nint(extendedStyle));
        }
    }

    internal static WindowedWindowObservation CaptureWindowedWindow(nint windowHandle)
    {
        if (NativeMethods.IsWindowVisible(windowHandle) == false || NativeMethods.IsIconic(windowHandle) == true)
        {
            return default;
        }

        if (NativeMethods.IsZoomed(windowHandle) == true)
        {
            return new WindowedWindowObservation(null, true, 0, default);
        }

        if (NativeMethods.GetWindowRect(windowHandle, out var rect) == false)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var dpi = NativeMethods.GetDpiForWindow(windowHandle);
        var monitor = NativeMethods.MonitorFromWindow(windowHandle, NativeMethods.MonitorDefaultToNull);
        return new WindowedWindowObservation(new PixelRect(rect.Left, rect.Top, rect.Right, rect.Bottom), false,
                                             monitor, new DisplayDpi(dpi, dpi));
    }

    private static void PlaceWithoutActivation(nint windowHandle, PixelRect rectangle, uint flags)
    {
        if (NativeMethods.SetWindowPos(windowHandle, 0, rectangle.Left, rectangle.Top, rectangle.Width,
                                       rectangle.Height,
                                       NativeMethods.SetWindowPositionNoZOrder |
                                       NativeMethods.SetWindowPositionNoActivate | flags) == false)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    internal static void ActivateOnExplicitRequest(nint windowHandle)
    {
        var currentThreadIdentifier = NativeMethods.GetCurrentThreadId();
        var foregroundWindow = NativeMethods.GetForegroundWindow();
        var foregroundThreadIdentifier = foregroundWindow == 0
            ? 0
            : NativeMethods.GetWindowThreadProcessId(foregroundWindow, out _);
        var inputQueuesAttached = foregroundThreadIdentifier != 0 &&
            foregroundThreadIdentifier != currentThreadIdentifier &&
            NativeMethods.AttachThreadInput(currentThreadIdentifier, foregroundThreadIdentifier, true);

        try
        {
            if (NativeMethods.SetWindowPos(windowHandle, NativeMethods.Top, 0, 0, 0, 0,
                                           NativeMethods.SetWindowPositionNoSize |
                                           NativeMethods.SetWindowPositionNoMove |
                                           NativeMethods.SetWindowPositionShowWindow) == false)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            _ = NativeMethods.SetForegroundWindow(windowHandle);
        }
        finally
        {
            if (inputQueuesAttached == true)
            {
                _ = NativeMethods.AttachThreadInput(currentThreadIdentifier, foregroundThreadIdentifier, false);
            }
        }
    }

    private static long ReadWindowStyle(nint windowHandle, int styleIndex)
    {
        var style = NativeMethods.GetWindowLongPtrW(windowHandle, styleIndex);
        var error = Marshal.GetLastPInvokeError();
        if (style == 0 && error != 0)
        {
            throw new Win32Exception(error);
        }

        return style.ToInt64();
    }

    private static void SetWindowStyle(nint windowHandle, int styleIndex, nint updatedStyle)
    {
        Marshal.SetLastPInvokeError(0);
        var previousStyle = NativeMethods.SetWindowLongPtrW(windowHandle, styleIndex, updatedStyle);
        if (previousStyle == 0 && Marshal.GetLastPInvokeError() != 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }
}
