using Starboard.Modules.DesktopIntegration.Contracts;

namespace Starboard.Modules.DesktopIntegration.Domain;

internal sealed record WindowedMonitor(nint Handle, string DeviceName, PixelRect Bounds, PixelRect WorkArea,
                                       DisplayDpi Dpi, bool IsPrimary);

internal sealed record ResolvedWindowedPlacement(PixelRect Bounds, WindowedMonitor Monitor, bool IsMaximized,
                                                 WindowedMinimumSize MinimumSize);

internal static class WindowedPlacementCalculator
{
    private const double MinimumWidthDip = 640;
    private const double MinimumHeightDip = 360;

    internal static ResolvedWindowedPlacement Resolve(WindowedPlacement? placement,
                                                      IReadOnlyList<WindowedMonitor> monitors, nint dockedMonitor,
                                                      string? dockedDeviceName = null)
    {
        var available = monitors.Where(IsUsableMonitor).ToArray();
        var valid = IsValid(placement) == true ? placement : null;
        var match = valid is null ? null : available.FirstOrDefault(monitor =>
            string.Equals(monitor.DeviceName, valid.MonitorDeviceName, StringComparison.OrdinalIgnoreCase));
        var docked = string.IsNullOrWhiteSpace(dockedDeviceName) == true
            ? available.FirstOrDefault(monitor => dockedMonitor != 0 && monitor.Handle == dockedMonitor)
            : available.FirstOrDefault(monitor =>
                string.Equals(monitor.DeviceName, dockedDeviceName, StringComparison.OrdinalIgnoreCase));
        var target = match ?? docked
            ?? available.FirstOrDefault(monitor => monitor.IsPrimary == true)
            ?? available.FirstOrDefault()
            ?? throw new InvalidOperationException("No monitor has a usable work area for the normal window.");

        var workArea = target.WorkArea;
        var widthPx = Scale(match is null ? WindowedPlacement.DefaultWidthDip : valid!.WidthDip, target.Dpi.X);
        var heightPx = Scale(match is null ? WindowedPlacement.DefaultHeightDip : valid!.HeightDip, target.Dpi.Y);
        var width = (int)Math.Clamp(widthPx, 1, workArea.Width);
        var height = (int)Math.Clamp(heightPx, 1, workArea.Height);
        var left = (workArea.Width - width) / 2;
        var top = (workArea.Height - height) / 2;
        if (match is not null)
        {
            var offsetX = Scale(valid!.LeftOffsetDip, target.Dpi.X);
            var offsetY = Scale(valid.TopOffsetDip, target.Dpi.Y);
            if (offsetX < workArea.Width && offsetX + Math.Max(widthPx, 1) > 0 &&
                offsetY < workArea.Height && offsetY + Math.Max(heightPx, 1) > 0)
            {
                left = (int)Math.Clamp(offsetX, 0, workArea.Width - width);
                top = (int)Math.Clamp(offsetY, 0, workArea.Height - height);
            }
        }

        left += workArea.Left;
        top += workArea.Top;
        var minimumSize = new WindowedMinimumSize(Math.Min(MinimumWidthDip, ToDip(width, target.Dpi.X)),
                                                  Math.Min(MinimumHeightDip, ToDip(height, target.Dpi.Y)));
        return new ResolvedWindowedPlacement(new PixelRect(left, top, left + width, top + height), target,
                                             valid?.IsMaximized == true, minimumSize);
    }

    internal static WindowedPlacement Capture(PixelRect bounds, WindowedMonitor monitor, bool isMaximized)
    {
        return new WindowedPlacement(ToDip((long)bounds.Left - monitor.WorkArea.Left, monitor.Dpi.X),
                                     ToDip((long)bounds.Top - monitor.WorkArea.Top, monitor.Dpi.Y),
                                     ToDip(bounds.Width, monitor.Dpi.X), ToDip(bounds.Height, monitor.Dpi.Y),
                                     monitor.DeviceName, monitor.Dpi, isMaximized);
    }

    internal static bool IsOnScreen(PixelRect bounds, IReadOnlyList<WindowedMonitor> monitors)
    {
        return bounds.IsEmpty == false && monitors.Any(monitor =>
            bounds.Left < monitor.Bounds.Right && bounds.Right > monitor.Bounds.Left &&
            bounds.Top < monitor.Bounds.Bottom && bounds.Bottom > monitor.Bounds.Top);
    }

    private static bool IsUsableMonitor(WindowedMonitor monitor)
    {
        return monitor.WorkArea.IsEmpty == false && monitor.Dpi.X > 0 && monitor.Dpi.Y > 0;
    }

    private static bool IsValid(WindowedPlacement? placement)
    {
        return placement is not null && string.IsNullOrWhiteSpace(placement.MonitorDeviceName) == false &&
            double.IsFinite(placement.LeftOffsetDip) && double.IsFinite(placement.TopOffsetDip) &&
            double.IsFinite(placement.WidthDip) && placement.WidthDip > 0 &&
            double.IsFinite(placement.HeightDip) && placement.HeightDip > 0 &&
            placement.CapturedDpi.X > 0 && placement.CapturedDpi.Y > 0;
    }

    private static double Scale(double dip, uint dpi)
    {
        return Math.Round(dip * (dpi / (double)DisplayDpi.Default), MidpointRounding.AwayFromZero);
    }

    private static double ToDip(long pixels, uint dpi)
    {
        return (double)pixels * DisplayDpi.Default / dpi;
    }
}
