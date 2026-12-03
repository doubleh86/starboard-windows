using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Starboard.Modules.Preferences.Presentation;
using PreferencesContracts = Starboard.Modules.Preferences.Contracts;
using ArrowPath = System.Windows.Shapes.Path;

namespace Starboard.Modules.Preferences.Tests;

[TestClass]
public sealed class SettingsEditorViewContrastContractTests
{
    private static readonly string[] BuiltInThemes = ["Dark", "Light", "One Dark", "Tokyo Night", "CRT Green"];

    [TestMethod]
    public void EditorDeclaresReadableForegroundForAllControlStates()
    {
        var xaml = File.ReadAllText(FindRepositoryFile(
            "src/Modules/Starboard.Modules.Preferences/Presentation/SettingsEditorView.xaml"));

        StringAssert.Contains(xaml, "x:Key=\"DisabledForegroundBrush\"");
        StringAssert.Contains(xaml, "x:Key=\"InputErrorBrush\"");
        StringAssert.Contains(xaml, "x:Key=\"InputErrorBackgroundBrush\"");
        StringAssert.Contains(xaml, "TargetType=\"CheckBox\"");
        StringAssert.Contains(xaml, "TargetType=\"ComboBoxItem\"");
        StringAssert.Contains(xaml, "Property=\"Validation.HasError\"");
        StringAssert.Contains(xaml, "Property=\"IsHighlighted\"");
        StringAssert.Contains(xaml, "Content=\"명령 완료 알림\"");
        StringAssert.Contains(xaml, "CommandCompletionNotificationsEnabled");
        Assert.IsFalse(xaml.Contains("Foreground=\"Black\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public void EditorIncludesCrtGreenAlongsideExistingThemeChoices()
    {
        var viewModel = new SettingsEditorViewModel(new PreferencesContracts.AppSettings(), new NoOpSaveHandler());

        CollectionAssert.AreEquivalent(BuiltInThemes,
                                       viewModel.Themes.ToArray());
    }

    [STATestMethod]
    public void PickersRenderReadableClosedAndDropDownSurfaces()
    {
        var view = CreateEditor();
        var pickers = FindVisuals<ComboBox>(view).ToArray();
        Assert.HasCount(3, pickers);

        var surface = SystemParameters.HighContrast == true ? SystemColors.WindowBrush : (SolidColorBrush)view.FindResource("SurfaceBrush");
        var foreground = SystemParameters.HighContrast == true ? SystemColors.WindowTextBrush : (Brush)view.FindResource("ForegroundBrush");
        var selectedBorder = SystemParameters.HighContrast == true ? SystemColors.WindowTextBrush : (Brush)view.FindResource("AccentBrush");
        foreach (var picker in pickers)
        {
            AssertClosedForeground(picker, foreground);
            Assert.AreEqual(surface.Color, ReadClosedSurfacePixel(picker), $"Closed background for '{picker.SelectionBoxItem}'");

            var popup = (Popup)picker.Template.FindName("PART_Popup", picker);
            var popupSurface = (Border)popup.Child;
            Assert.AreEqual(surface, popupSurface.Background);
            Assert.AreEqual(picker.ActualWidth, popupSurface.MinWidth);
            Assert.AreEqual(picker.MaxDropDownHeight, popupSurface.MaxHeight);
            var scrollViewer = (ScrollViewer)popupSurface.Child;
            Assert.AreEqual(ScrollBarVisibility.Auto, scrollViewer.VerticalScrollBarVisibility);
            Assert.IsTrue(scrollViewer.CanContentScroll);
            popupSurface.Measure(new Size(picker.ActualWidth, picker.MaxDropDownHeight));
            popupSurface.Arrange(new Rect(popupSurface.DesiredSize));
            var containers = FindVisuals<ComboBoxItem>(popupSurface).ToArray();
            Assert.HasCount(picker.Items.Count, containers);
            foreach (var item in containers)
            {
                var itemSurface = (Border)item.Template.FindName("ItemSurface", item);
                Assert.AreEqual(surface, itemSurface.Background);
                Assert.AreEqual(foreground, FindVisuals<TextBlock>(itemSurface).Single().Foreground);
                Assert.AreEqual(item.IsSelected == true ? selectedBorder : Brushes.Transparent, itemSurface.BorderBrush);
            }
        }
    }

    [STATestMethod]
    public void PickerRendersDisabledAndInvalidForegroundOnBothTextAndArrow()
    {
        var view = CreateEditor();
        var picker = FindVisuals<ComboBox>(view).Single(candidate => Equals(candidate.SelectedItem, "CRT Green"));
        picker.IsEnabled = false;
        AssertClosedForeground(picker, SystemParameters.HighContrast == true
                                   ? SystemColors.GrayTextBrush
                                   : (Brush)view.FindResource("DisabledForegroundBrush"));

        picker.IsEnabled = true;
        var binding = BindingOperations.GetBindingExpression(picker, ComboBox.SelectedItemProperty);
        Assert.IsNotNull(binding);
        Validation.MarkInvalid(binding, new ValidationError(new ExceptionValidationRule(), binding, "test", null));
        AssertClosedForeground(picker, SystemParameters.HighContrast == true
                                   ? SystemColors.WindowTextBrush
                                   : (Brush)view.FindResource("InputErrorBrush"));
        var button = (ToggleButton)picker.Template.FindName("DropDownButton", picker);
        var surface = (Border)button.Template.FindName("ButtonSurface", button);
        Assert.AreEqual(SystemParameters.HighContrast == true ? SystemColors.WindowBrush : view.FindResource("InputErrorBackgroundBrush"),
                        surface.Background);
    }

    private static void AssertClosedForeground(ComboBox picker, Brush foreground)
    {
        picker.UpdateLayout();
        var content = (ContentPresenter)picker.Template.FindName("SelectedContent", picker);
        var text = FindVisuals<TextBlock>(content).Single();
        Assert.AreEqual(foreground, text.Foreground);
        var button = (ToggleButton)picker.Template.FindName("DropDownButton", picker);
        var arrow = (ArrowPath)button.Template.FindName("DropDownArrow", button);
        Assert.AreEqual(foreground, arrow.Fill);
        Assert.IsFalse(button.IsTabStop);
        Assert.IsFalse(button.Focusable);
    }

    private static Color ReadClosedSurfacePixel(ComboBox picker)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(picker.ActualWidth),
                                            (int)Math.Ceiling(picker.ActualHeight),
                                            96,
                                            96,
                                            PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle(new VisualBrush(picker), null, new Rect(picker.RenderSize));
        }

        bitmap.Render(drawing);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(4, bitmap.PixelHeight / 2, 1, 1), pixel, pixel.Length, 0);
        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    private static SettingsEditorView CreateEditor()
    {
        var settings = new PreferencesContracts.AppSettings { Theme = "CRT Green" };
        var view = new SettingsEditorView(new SettingsEditorViewModel(settings, new NoOpSaveHandler()));
        view.Dispatcher.Invoke(() =>
        {
            view.Measure(new Size(700, 900));
            view.Arrange(new Rect(0, 0, 700, 900));
            view.UpdateLayout();
        }, DispatcherPriority.ContextIdle);
        return view;
    }

    private static IEnumerable<TElement> FindVisuals<TElement>(DependencyObject root) where TElement : DependencyObject
    {
        if (root is TElement element)
        {
            yield return element;
        }

        for (var childIndex = 0; childIndex < VisualTreeHelper.GetChildrenCount(root); childIndex++)
        {
            foreach (var child in FindVisuals<TElement>(VisualTreeHelper.GetChild(root, childIndex)))
            {
                yield return child;
            }
        }
    }

    private static string FindRepositoryFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate) == true)
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        Assert.Fail($"Could not locate repository file '{relativePath}'.");
        return string.Empty;
    }

    private sealed class NoOpSaveHandler : PreferencesContracts.ISettingsEditorSaveHandler
    {
        public Task SaveAsync(PreferencesContracts.AppSettings settings, CancellationToken cancellationToken)
        {
            _ = settings;
            _ = cancellationToken;
            return Task.CompletedTask;
        }
    }
}
