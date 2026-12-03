using System.Globalization;
using Starboard.SharedKernel.Diagnostics;

namespace Starboard.Modules.DesktopIntegration.Infrastructure.Interop;

internal readonly record struct WindowCaptionColors(uint Background, uint Foreground)
{
    internal static WindowCaptionColors FromHex(string background, string foreground)
    {
        return new WindowCaptionColors(ParseColor(background), ParseColor(foreground));
    }

    private static uint ParseColor(string color)
    {
        ArgumentNullException.ThrowIfNull(color);
        if (color.Length != 7 || color[0] != '#' ||
            uint.TryParse(color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb) == false)
        {
            throw new ArgumentException("Caption colors must use #RRGGBB format.", nameof(color));
        }

        return ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | ((rgb >> 16) & 0xFF);
    }
}

internal sealed class WindowCaptionTheme
{
    private const uint _SystemColor = uint.MaxValue;
    private readonly IDiagnosticLog _diagnosticLog;
    private readonly Func<nint, uint, uint, int> _setAttribute;
    private readonly Func<bool> _isSupported;
    private readonly Func<bool> _isHighContrast;
    private bool _failureReported;

    internal WindowCaptionTheme(IDiagnosticLog diagnosticLog)
        : this(diagnosticLog, SetAttribute, () => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000),
               () => System.Windows.Forms.SystemInformation.HighContrast)
    {
    }

    internal WindowCaptionTheme(IDiagnosticLog diagnosticLog, Func<nint, uint, uint, int> setAttribute,
                                Func<bool> isSupported, Func<bool> isHighContrast)
    {
        _diagnosticLog = diagnosticLog;
        _setAttribute = setAttribute;
        _isSupported = isSupported;
        _isHighContrast = isHighContrast;
    }

    // Windows 11의 문서화된 DWM 색만 바꾸고 기본 caption·Snap·활성화 정책은 유지한다.
    internal void Apply(nint windowHandle, WindowCaptionColors? colors)
    {
        if (_isSupported() == false || windowHandle == 0)
        {
            return;
        }

        var useTheme = colors.HasValue == true && _isHighContrast() == false;
        var background = useTheme == true ? Mix(colors!.Value.Background, colors.Value.Foreground, 7) : _SystemColor;
        var foreground = useTheme == true ? colors!.Value.Foreground : _SystemColor;
        var border = useTheme == true ? Mix(colors!.Value.Background, colors.Value.Foreground, 24) : _SystemColor;
        var dark = useTheme == true && IsDark(background) == true ? 1u : 0u;
        var error = ApplyAttributes(windowHandle, dark, border, background, foreground);
        if (error >= 0)
        {
            _failureReported = false;
            return;
        }

        // 일부 속성만 적용된 frame을 남기지 않고 OS 기본 색으로 복원한다.
        var resetError = ApplyAttributes(windowHandle, 0, _SystemColor, _SystemColor, _SystemColor);
        if (_failureReported == false)
        {
            _failureReported = true;
            _diagnosticLog.Write(DiagnosticLevel.Warning, "DesktopIntegration", "ApplyWindowCaptionTheme",
                                 $"Native caption colors unavailable. Error={error}; ResetError={resetError}.");
        }
    }

    private int ApplyAttributes(nint windowHandle, uint dark, uint border, uint background, uint foreground)
    {
        var error = 0;
        foreach (var (attribute, value) in new[]
                 {
                     (NativeMethods.DwmWindowAttributeUseImmersiveDarkMode, dark),
                     (NativeMethods.DwmWindowAttributeBorderColor, border),
                     (NativeMethods.DwmWindowAttributeCaptionColor, background),
                     (NativeMethods.DwmWindowAttributeTextColor, foreground),
                 })
        {
            var result = _setAttribute(windowHandle, attribute, value);
            if (result < 0 && error >= 0)
            {
                error = result;
            }
        }

        return error;
    }

    private static uint Mix(uint background, uint foreground, int percent)
    {
        uint result = 0;
        for (var shift = 0; shift < 24; shift += 8)
        {
            var channel = (((background >> shift) & 0xFF) * (100 - percent) +
                           ((foreground >> shift) & 0xFF) * percent) / 100;
            result |= (uint)channel << shift;
        }

        return result;
    }

    private static bool IsDark(uint color)
    {
        return (color & 0xFF) * 299 + ((color >> 8) & 0xFF) * 587 + ((color >> 16) & 0xFF) * 114 < 128_000;
    }

    private static int SetAttribute(nint windowHandle, uint attribute, uint value)
    {
        return NativeMethods.DwmSetWindowAttributeUInt32(windowHandle, attribute, in value, sizeof(uint));
    }
}
