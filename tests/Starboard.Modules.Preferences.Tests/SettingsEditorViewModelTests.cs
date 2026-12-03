using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Starboard.Modules.Preferences.Contracts;
using Starboard.Modules.Preferences.Presentation;

namespace Starboard.Modules.Preferences.Tests;

[TestClass]
public sealed class SettingsEditorViewModelTests
{
    private static readonly WindowedPlacement _Placement = new(28, 64, 800, 600, "DISPLAY2", 120, 144, true);

    [STATestMethod]
    public void ModePickerSelectionChangesUpdateDraftWithoutApplyingSettings()
    {
        var saveHandler = new RecordingSaveHandler();
        var current = new AppSettings { WindowDisplayMode = WindowDisplayMode.Windowed, WindowedPlacement = _Placement };
        var viewModel = new SettingsEditorViewModel(current, saveHandler);
        var view = new SettingsEditorView(viewModel);
        var picker = (ComboBox)view.FindName("WindowDisplayModePicker");

        view.Dispatcher.Invoke(() =>
        {
            view.Measure(new Size(700, 900));
            view.Arrange(new Rect(0, 0, 700, 900));
            view.UpdateLayout();
            var content = (ContentPresenter)picker.Template.FindName("SelectedContent", picker);
            Assert.AreEqual(2, picker.Items.Count);
            Assert.AreEqual(WindowDisplayMode.Windowed, picker.SelectedValue);
            picker.SelectedIndex = 0;
            Assert.AreEqual(viewModel.WindowDisplayModes[0], content.Content);
            Assert.AreSame(picker.SelectionBoxItemTemplate, content.ContentTemplate);
        }, DispatcherPriority.ContextIdle);

        Assert.AreEqual(WindowDisplayMode.Docked, viewModel.SelectedWindowDisplayMode);
        Assert.AreEqual(0, saveHandler.SaveCount);
    }

    [TestMethod]
    [DataRow("Dark")]
    [DataRow("CRT Green")]
    public void RestoreDefaultsEditsDraftWithoutCallingSaveHandler(string theme)
    {
        var saveHandler = new RecordingSaveHandler();
        var viewModel = new SettingsEditorViewModel(new AppSettings
                                                    {
                                                        Theme = theme,
                                                        FontSize = 16,
                                                        WindowDisplayMode = WindowDisplayMode.Windowed,
                                                    },
                                                    saveHandler);

        viewModel.RestoreDefaults();

        Assert.AreEqual("Tokyo Night", viewModel.Theme);
        Assert.AreEqual("13", viewModel.FontSizeText);
        Assert.AreEqual(WindowDisplayMode.Docked, viewModel.SelectedWindowDisplayMode);
        Assert.AreEqual(0, saveHandler.SaveCount);
        Assert.IsFalse(viewModel.Completion.IsCompleted);
    }

    [TestMethod]
    [DataRow("Dark")]
    [DataRow("CRT Green")]
    public async Task CancelDiscardsDraftAndReturnsOriginalSnapshot(string theme)
    {
        var original = new AppSettings
        {
            Theme = theme,
            WindowDisplayMode = WindowDisplayMode.Windowed,
            WindowedPlacement = _Placement,
            RestoreWorkspaceOnLaunch = true,
            CommandCompletionNotificationsEnabled = true,
        };
        var saveHandler = new RecordingSaveHandler();
        var viewModel = new SettingsEditorViewModel(original, saveHandler);
        viewModel.Theme = "Light";
        viewModel.SelectedWindowDisplayMode = WindowDisplayMode.Docked;
        viewModel.RestoreWorkspaceOnLaunch = false;
        viewModel.CommandCompletionNotificationsEnabled = false;

        viewModel.Cancel();
        var outcome = await viewModel.Completion;

        Assert.AreEqual(theme, viewModel.Theme);
        Assert.AreEqual(WindowDisplayMode.Windowed, viewModel.SelectedWindowDisplayMode);
        Assert.IsTrue(viewModel.RestoreWorkspaceOnLaunch);
        Assert.IsTrue(viewModel.CommandCompletionNotificationsEnabled);
        Assert.AreEqual(SettingsEditorCompletionKind.Canceled, outcome.CompletionKind);
        Assert.AreEqual(original, outcome.Settings);
        Assert.AreEqual(0, saveHandler.SaveCount);
    }

    [TestMethod]
    public async Task SaveAsyncInvalidShortcutDoesNotCallHandlerAndShowsFieldError()
    {
        var saveHandler = new RecordingSaveHandler();
        var viewModel = new SettingsEditorViewModel(new AppSettings(), saveHandler)
        {
            ExpandShortcut = "E",
        };

        await viewModel.SaveAsync(CancellationToken.None);

        Assert.AreEqual(0, saveHandler.SaveCount);
        Assert.IsTrue(viewModel.ExpandShortcutError.Length > 0);
        Assert.IsFalse(viewModel.Completion.IsCompleted);
    }

    [TestMethod]
    public async Task SaveAsyncHandlerFailurePreservesDraftAndKeepsEditorOpen()
    {
        var saveHandler = new RecordingSaveHandler
        {
            ExceptionToThrow = new IOException("Write failed."),
        };
        var current = new AppSettings { WindowedPlacement = _Placement, CollapsedHeightDip = 245 };
        var viewModel = new SettingsEditorViewModel(current, saveHandler)
        {
            Theme = "Light",
            SelectedWindowDisplayMode = WindowDisplayMode.Windowed,
            CommandCompletionNotificationsEnabled = true,
        };

        await viewModel.SaveAsync(CancellationToken.None);

        Assert.AreEqual(1, saveHandler.SaveCount);
        Assert.AreEqual("Light", viewModel.Theme);
        Assert.AreEqual(WindowDisplayMode.Windowed, viewModel.SelectedWindowDisplayMode);
        Assert.IsTrue(viewModel.CommandCompletionNotificationsEnabled);
        Assert.AreEqual("설정을 저장하지 못했습니다. 편집한 값은 그대로 유지됩니다.", viewModel.SaveError);
        Assert.IsFalse(viewModel.Completion.IsCompleted);

        viewModel.Cancel();
        var outcome = await viewModel.Completion;

        Assert.AreEqual(current, outcome.Settings);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SaveAsyncWhenCanceledWhileSavingReportsTheSnapshotSelectedAtCommit(bool committed)
    {
        var finishSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveHandler = new RecordingSaveHandler
        {
            SaveOperation = token => committed == true ? finishSave.Task : finishSave.Task.WaitAsync(token),
        };
        var current = new AppSettings { WindowedPlacement = _Placement, CollapsedHeightDip = 245 };
        var viewModel = new SettingsEditorViewModel(current, saveHandler)
        {
            SelectedWindowDisplayMode = WindowDisplayMode.Windowed,
        };

        var saving = viewModel.SaveAsync(CancellationToken.None);
        await viewModel.SaveAsync(CancellationToken.None);
        viewModel.Cancel();
        finishSave.SetResult();
        await saving;
        var outcome = await viewModel.Completion;

        var expectedCompletion = committed == true ? SettingsEditorCompletionKind.Saved : SettingsEditorCompletionKind.Canceled;
        var expectedSnapshot = committed == true ? current with { WindowDisplayMode = WindowDisplayMode.Windowed } : current;
        Assert.AreEqual(1, saveHandler.SaveCount);
        Assert.AreEqual(expectedCompletion, outcome.CompletionKind);
        Assert.AreEqual(expectedSnapshot, outcome.Settings);
    }

    [TestMethod]
    public async Task SaveAsyncHostRetryGuidanceShowsSpecificMessageAndKeepsEditorOpen()
    {
        var saveHandler = new RecordingSaveHandler
        {
            ExceptionToThrow = new SettingsEditorSaveException("설정은 저장했지만 작업공간 삭제를 재시도해야 합니다."),
        };
        var viewModel = new SettingsEditorViewModel(new AppSettings { RestoreWorkspaceOnLaunch = true }, saveHandler)
        {
            RestoreWorkspaceOnLaunch = false,
        };

        await viewModel.SaveAsync(CancellationToken.None);

        Assert.AreEqual("설정은 저장했지만 작업공간 삭제를 재시도해야 합니다.", viewModel.SaveError);
        Assert.IsFalse(viewModel.RestoreWorkspaceOnLaunch);
        Assert.IsFalse(viewModel.Completion.IsCompleted);

        viewModel.Cancel();
        var outcome = await viewModel.Completion;

        Assert.IsFalse(outcome.Settings.RestoreWorkspaceOnLaunch);
    }

    [TestMethod]
    [DataRow("One Dark")]
    [DataRow("CRT Green")]
    public async Task SaveAsyncValidDraftCompletesWithRequestedSettings(string theme)
    {
        var saveHandler = new RecordingSaveHandler();
        var viewModel = new SettingsEditorViewModel(new AppSettings { WindowedPlacement = _Placement }, saveHandler)
        {
            Theme = theme,
            SelectedWindowDisplayMode = WindowDisplayMode.Windowed,
            CollapsedHeightText = "240",
            FontFamily = "Consolas",
            FontSizeText = "15",
            OpacityText = "0.9",
            StartWithWindows = true,
            ExpandShortcut = "Ctrl+Shift+E",
            ActivationShortcut = "Ctrl+Shift+S",
            RestoreWorkspaceOnLaunch = true,
            CommandCompletionNotificationsEnabled = true,
        };

        await viewModel.SaveAsync(CancellationToken.None);
        Assert.IsTrue(viewModel.Completion.IsCompletedSuccessfully);
        var outcome = await viewModel.Completion;

        Assert.AreEqual(1, saveHandler.SaveCount);
        Assert.AreEqual(SettingsEditorCompletionKind.Saved, outcome.CompletionKind);
        Assert.AreEqual(theme, outcome.Settings.Theme);
        Assert.AreEqual(outcome.Settings, saveHandler.LastSettings);
        Assert.AreEqual(WindowDisplayMode.Windowed, outcome.Settings.WindowDisplayMode);
        Assert.AreEqual(_Placement, outcome.Settings.WindowedPlacement);
        Assert.AreEqual(240, outcome.Settings.CollapsedHeightDip);
        Assert.AreEqual("Ctrl+Shift+S", outcome.Settings.ActivationShortcut);
        Assert.IsTrue(outcome.Settings.RestoreWorkspaceOnLaunch);
        Assert.IsTrue(outcome.Settings.CommandCompletionNotificationsEnabled);
    }

    [TestMethod]
    public async Task SynchronizeCollapsedHeightUpdatesDraftAndCancellationSnapshot()
    {
        var saveHandler = new RecordingSaveHandler();
        var viewModel = new SettingsEditorViewModel(new AppSettings { CollapsedHeightDip = 200 }, saveHandler)
        {
            CollapsedHeightText = "240",
        };

        viewModel.SynchronizeCollapsedHeight(320);
        viewModel.Cancel();
        var outcome = await viewModel.Completion;

        Assert.AreEqual("320", viewModel.CollapsedHeightText);
        Assert.AreEqual(320, outcome.Settings.CollapsedHeightDip);
        Assert.AreEqual(0, saveHandler.SaveCount);
    }

    private sealed class RecordingSaveHandler : ISettingsEditorSaveHandler
    {
        public int SaveCount { get; private set; }

        public AppSettings? LastSettings { get; private set; }

        public Exception? ExceptionToThrow { get; init; }

        public Func<CancellationToken, Task>? SaveOperation { get; init; }

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            SaveCount++;
            LastSettings = settings;
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            return SaveOperation?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }
    }
}
