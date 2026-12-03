namespace Starboard.Modules.Preferences.Contracts;

/// <summary>
/// Persisted normal outer bounds in DIPs relative to the captured monitor's work area,
/// independent of whether the last non-minimized state was maximized.
/// </summary>
public sealed record WindowedPlacement(double LeftOffsetDip, double TopOffsetDip, double WidthDip, double HeightDip,
                                       string MonitorDeviceName, uint DpiX, uint DpiY, bool IsMaximized = false);
