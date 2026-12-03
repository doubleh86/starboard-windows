using System.ComponentModel;
using System.Windows;
using System.Windows.Shell;
using System.Windows.Threading;
using Starboard.Modules.DesktopIntegration.Contracts;
using Size = System.Windows.Size;

namespace Starboard.Windows.Shell;

public partial class MainWindow
{
    private WindowChrome? dockedChrome;
    private Size? dockedMinimumSize;
    private bool allowClose;
    private WindowState lastWindowedState = WindowState.Normal;
    private bool hasPendingWindowedState;

    internal event EventHandler? HideToTrayRequested;

    internal bool IsWindowed => WindowStyle == WindowStyle.SingleBorderWindow;

    internal bool IsPresented => IsVisible == true && WindowState != WindowState.Minimized;

    internal bool ShouldSaveWindowedMaximized => lastWindowedState == WindowState.Maximized;

    internal void ApplyWindowFrame(WindowedMinimumSize? windowedMinimumSize)
    {
        dockedChrome ??= WindowChrome.GetWindowChrome(this);
        dockedMinimumSize ??= new Size(MinWidth, MinHeight);
        hasPendingWindowedState = false;
        var windowed = windowedMinimumSize.HasValue;
        WindowState = WindowState.Normal;
        WindowChrome.SetWindowChrome(this, windowed == true ? null : dockedChrome);
        WindowStyle = windowed == true ? WindowStyle.SingleBorderWindow : WindowStyle.None;
        ResizeMode = windowed == true ? ResizeMode.CanResize : ResizeMode.NoResize;
        ShowInTaskbar = windowed;
        PanelBorder.BorderThickness = windowed == true ? new Thickness(0) : new Thickness(1, 1, 1, 0);
        MinWidth = windowedMinimumSize?.WidthDip ?? dockedMinimumSize.Value.Width;
        MinHeight = windowedMinimumSize?.HeightDip ?? dockedMinimumSize.Value.Height;
        shortcutGuideWindow?.UpdateDisplayMode(windowed);
    }

    internal void RestoreWindowedState(bool maximized)
    {
        lastWindowedState = maximized == true ? WindowState.Maximized : WindowState.Normal;
        hasPendingWindowedState = true;
        ApplyPendingWindowedState();
    }

    internal void ShowPanelWithoutActivation()
    {
        Show();
        if (IsWindowed == true)
        {
            ApplyPendingWindowedState();
        }
        else
        {
            desktopIntegration?.RestoreNormalStateWithoutActivation();
            WindowState = WindowState.Normal;
        }
    }

    internal void RestoreWindowedOnExplicitRequest()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = lastWindowedState;
        }

        ApplyPendingWindowedState();
        _ = Activate();
    }

    internal void ToggleWindowedMaximization()
    {
        RestoreWindowedState(lastWindowedState != WindowState.Maximized);
    }

    internal void HideWithoutLosingWindowedRestoreState()
    {
        Hide();
        if (IsWindowed == true)
        {
            hasPendingWindowedState = true;
            WindowState = WindowState.Normal;
        }
    }

    internal void CloseForShutdown()
    {
        allowClose = true;
        Close();
    }

    private void HandleWindowClosing(object? sender, CancelEventArgs eventArguments)
    {
        if (allowClose == false)
        {
            eventArguments.Cancel = true;
            _ = Dispatcher.InvokeAsync(() => HideToTrayRequested?.Invoke(this, EventArgs.Empty));
        }
    }

    private void TrackWindowedState(object? sender, EventArgs eventArguments)
    {
        if (IsWindowed == false || IsPresented == false)
        {
            return;
        }

        if (hasPendingWindowedState == true)
        {
            ApplyPendingWindowedState();
        }
        else
        {
            lastWindowedState = WindowState;
        }
    }

    private void ApplyPendingWindowedState()
    {
        if (IsWindowed == false || hasPendingWindowedState == false || IsPresented == false)
        {
            return;
        }

        hasPendingWindowedState = false;
        var module = desktopIntegration ?? throw new InvalidOperationException("The normal window is not attached.");
        if (lastWindowedState == WindowState.Maximized)
        {
            module.MaximizeWindowedWithoutActivation();
            WindowState = WindowState.Maximized;
        }
        else
        {
            module.RestoreNormalStateWithoutActivation();
            WindowState = WindowState.Normal;
        }
    }
}
