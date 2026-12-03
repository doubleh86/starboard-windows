using Starboard.Modules.Preferences.Contracts;

namespace Starboard.Modules.Preferences.Application;

internal static class SettingsValidator
{
    private const int _WindowModeSchemaVersion = 8;

    internal static AppSettings Normalize(AppSettings? candidate)
    {
        if (candidate is null)
        {
            return new AppSettings();
        }

        var theme = ThemeCatalog.IsKnown(candidate.Theme) == true
            ? candidate.Theme
            : "Tokyo Night";
        var collapsedHeightDip = candidate.CollapsedHeightDip;
        if (candidate.SchemaVersion < 2 && collapsedHeightDip == 96)
        {
            collapsedHeightDip = 116;
        }

        if (candidate.SchemaVersion < 3 && collapsedHeightDip == 116)
        {
            collapsedHeightDip = 148;
        }

        if (candidate.SchemaVersion < 4 && collapsedHeightDip == 148)
        {
            collapsedHeightDip = 200;
        }

        var supportsWindowMode = candidate.SchemaVersion >= _WindowModeSchemaVersion;

        return candidate with
        {
            SchemaVersion = AppSettings.CurrentSchemaVersion,
            Theme = theme,
            CollapsedHeightDip = Math.Clamp(collapsedHeightDip, 96, 720),
            WindowDisplayMode = supportsWindowMode == true && candidate.WindowDisplayMode == WindowDisplayMode.Windowed
                ? WindowDisplayMode.Windowed
                : WindowDisplayMode.Docked,
            WindowedPlacement = supportsWindowMode == true ? NormalizePlacement(candidate.WindowedPlacement) : null,
            FontFamily = string.IsNullOrWhiteSpace(candidate.FontFamily) == true
                ? "Cascadia Mono"
                : candidate.FontFamily.Trim(),
            FontSize = Math.Clamp(candidate.FontSize, 8, 32),
            Opacity = Math.Clamp(candidate.Opacity, 0.72, 1),
            PreferredMonitor = string.IsNullOrWhiteSpace(candidate.PreferredMonitor) == true
                ? "Taskbar"
                : candidate.PreferredMonitor.Trim(),
            ExpandShortcut = string.IsNullOrWhiteSpace(candidate.ExpandShortcut) == true
                ? "Ctrl+Alt+E"
                : candidate.ExpandShortcut.Trim(),
            ActivationShortcut = string.IsNullOrWhiteSpace(candidate.ActivationShortcut) == true
                ? "Ctrl+Alt+S"
                : candidate.ActivationShortcut.Trim(),
        };
    }

    private static WindowedPlacement? NormalizePlacement(WindowedPlacement? placement)
    {
        if (placement is null || double.IsFinite(placement.LeftOffsetDip) == false ||
            double.IsFinite(placement.TopOffsetDip) == false || double.IsFinite(placement.WidthDip) == false ||
            double.IsFinite(placement.HeightDip) == false || placement.WidthDip <= 0 || placement.HeightDip <= 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(placement.MonitorDeviceName) == true || placement.DpiX == 0 || placement.DpiY == 0)
        {
            return null;
        }

        return placement;
    }
}
