namespace Starboard.Modules.DesktopIntegration.Contracts;

/// <summary>
/// The normal outer window bounds in DIPs relative to the captured monitor's work area,
/// with the capture DPI and the last non-minimized state.
/// </summary>
public sealed record WindowedPlacement(double LeftOffsetDip, double TopOffsetDip, double WidthDip, double HeightDip,
                                       string MonitorDeviceName, DisplayDpi CapturedDpi, bool IsMaximized = false)
{
    public const double DefaultWidthDip = 960;
    public const double DefaultHeightDip = 600;
}
