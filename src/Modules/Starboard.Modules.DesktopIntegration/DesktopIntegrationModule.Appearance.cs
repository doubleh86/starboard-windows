using Starboard.Modules.DesktopIntegration.Contracts;
using Starboard.Modules.DesktopIntegration.Infrastructure.Interop;

namespace Starboard.Modules.DesktopIntegration;

public sealed partial class DesktopIntegrationModule
{
    private WindowCaptionColors? _windowCaptionColors;

    /// <summary>Updates native Windowed caption colors from #RRGGBB theme colors without moving or activating it.</summary>
    public void SetWindowCaptionColors(string background, string foreground)
    {
        var colors = WindowCaptionColors.FromHex(background, foreground);
        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);
            _windowCaptionColors = colors;
            ApplyWindowCaptionTheme();
        }
    }

    // 설정·고대비·모드 변경에서 같은 HWND의 색만 갱신하고 Docked는 OS 기본 frame으로 되돌린다.
    private void ApplyWindowCaptionTheme()
    {
        if (isAttached == false || isDisposed == true)
        {
            return;
        }

        runtime.ApplyWindowCaptionTheme(windowHandle,
                                        _windowDisplayMode == WindowDisplayMode.Windowed ? _windowCaptionColors : null);
    }
}
