using System.IO;
using Starboard.Modules.Preferences;
using Starboard.Modules.Preferences.Contracts;
using Starboard.Windows.Composition;
using WindowMode = Starboard.Modules.Preferences.Contracts.WindowDisplayMode;

namespace Starboard.IntegrationTests;

public sealed partial class SettingsApplicationServiceTests
{
    private static readonly WindowedPlacement NormalPlacement = new(24, 36, 900, 580, "test-monitor", 144, 144);

    [TestMethod]
    public async Task WindowModeRoundTripWithReplacementFailureReloadsLastCommittedModeAndPlacement()
    {
        var directory = Directory.CreateTempSubdirectory("starboard-mode-settings-");
        try
        {
            var settingsPath = Path.Combine(directory.FullName, "settings.json");
            var preferences = new PreferencesModule(new NullDiagnosticLog(), settingsPath);
            var previous = new AppSettings { Theme = "CRT Green", FontSize = 17 };
            var normal = NormalPlacement;
            var moved = NormalPlacement with { LeftOffsetDip = 86, TopOffsetDip = 52, IsMaximized = true };
            var frames = new List<(WindowMode, WindowedPlacement?)>();
            var tray = new List<WindowMode>();
            await preferences.SaveAsync(previous, CancellationToken.None);
            using (var service = CreateService(previous, settings => TerminalApplied(settings, previous),
                                               settings => DesktopApplied(settings, previous), preferences.SaveAsync,
                                               windowMode: new WindowModeApplication(() => normal,
                                                   (mode, placement) => frames.Add((mode, placement)), tray.Add)))
            {
                var windowed = await service.ApplyWindowModeAsync(WindowMode.Windowed, CancellationToken.None);
                Assert.IsTrue(windowed?.Succeeded);
                normal = moved;
                var docked = await service.ApplyWindowModeAsync(WindowMode.Docked, CancellationToken.None);
                Assert.IsTrue(docked?.Succeeded);
                var duplicate = await service.ApplyWindowModeAsync(WindowMode.Docked, CancellationToken.None);
                Assert.IsNull(duplicate);
                var restored = await service.ApplyWindowModeAsync(WindowMode.Windowed, CancellationToken.None);
                Assert.IsTrue(restored?.Succeeded);

                using var readLock = File.Open(settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var rejected = await service.ApplyWindowModeAsync(WindowMode.Docked, CancellationToken.None);
                Assert.AreEqual(PreferenceApplyStatus.FailedAndRestored, rejected?.Status);
                Assert.AreEqual(WindowMode.Windowed, service.EffectiveSettings.WindowDisplayMode);
                Assert.AreEqual(moved, service.EffectiveSettings.WindowedPlacement);
                await service.StopWindowChangesAsync();
            }

            (WindowMode, WindowedPlacement?)[] expectedFrames =
            [
                (WindowMode.Windowed, null), (WindowMode.Docked, moved), (WindowMode.Windowed, moved),
                (WindowMode.Docked, moved), (WindowMode.Windowed, moved),
            ];
            CollectionAssert.AreEqual(expectedFrames, frames);
            CollectionAssert.AreEqual(new[] { WindowMode.Windowed, WindowMode.Docked, WindowMode.Windowed }, tray);
            Assert.IsEmpty(directory.GetFiles("*.tmp"));

            var restart = new PreferencesModule(new NullDiagnosticLog(), settingsPath);
            var loaded = await restart.LoadAsync(CancellationToken.None);
            Assert.IsFalse(loaded.UsedDefaults);
            Assert.IsNull(loaded.RecoveryMessage);
            Assert.AreEqual(previous with { WindowDisplayMode = WindowMode.Windowed, WindowedPlacement = moved },
                            loaded.Settings);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task WindowModeTrayAndOpenEditorSerializeWithoutOverwritingPlacement()
    {
        var previous = new AppSettings();
        var persistenceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePersistence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new List<AppSettings>();
        var runtime = new List<WindowMode>();
        var tray = new List<WindowMode>();
        using var service = CreateService(previous, settings => TerminalApplied(settings, previous),
                                          settings => DesktopApplied(settings, previous), async (settings, token) =>
                                          {
                                              if (saved.Count == 0)
                                              {
                                                  persistenceEntered.SetResult();
                                                  await releasePersistence.Task.WaitAsync(token);
                                              }

                                              saved.Add(settings);
                                          }, windowMode: new WindowModeApplication(() => NormalPlacement,
                                              (mode, placement) => runtime.Add(mode), tray.Add));
        var editor = service.CreateEditorSaveHandler(WindowMode.Docked);
        var enterWindowed = service.ApplyWindowModeAsync(WindowMode.Windowed, CancellationToken.None);
        await persistenceEntered.Task;
        var saveEditor = editor.SaveAsync(previous with { FontSize = 18 }, CancellationToken.None);

        Assert.AreEqual(0, tray.Count);
        Assert.IsFalse(saveEditor.IsCompleted);
        releasePersistence.SetResult();
        Assert.IsTrue((await enterWindowed)!.Succeeded);
        await saveEditor;
        Assert.IsNull(await service.ApplyWindowModeAsync(WindowMode.Windowed, CancellationToken.None));

        CollectionAssert.AreEqual(new[] { WindowMode.Windowed }, runtime);
        CollectionAssert.AreEqual(runtime, tray);
        Assert.HasCount(2, saved);
        Assert.AreEqual(WindowMode.Windowed, saved[^1].WindowDisplayMode);
        Assert.AreEqual(NormalPlacement, saved[^1].WindowedPlacement);
        Assert.AreEqual(18, service.EffectiveSettings.FontSize);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WindowModeFailureRestoresPreviousFrameAndNormalPlacement(bool failFrame)
    {
        var previous = new AppSettings { WindowDisplayMode = WindowMode.Windowed, WindowedPlacement = NormalPlacement };
        var currentPlacement = NormalPlacement with { LeftOffsetDip = 78, IsMaximized = true };
        var frames = new List<(WindowMode, WindowedPlacement?)>();
        var tray = new List<WindowMode>();
        var actualFrame = WindowMode.Windowed;
        using var service = CreateService(previous, settings => TerminalApplied(settings, previous),
                                          settings => DesktopApplied(settings, previous),
                                          (_, _) => throw new IOException("Atomic replacement failed."),
                                          windowMode: new WindowModeApplication(() => currentPlacement,
                                              (mode, placement) =>
                                              {
                                                  frames.Add((mode, placement));
                                                  if (mode == WindowMode.Docked && failFrame == true)
                                                  {
                                                      throw new InvalidOperationException("Frame rejected.");
                                                  }

                                                  actualFrame = mode;
                                              }, tray.Add));

        var result = await service.ApplyWindowModeAsync(WindowMode.Docked, CancellationToken.None,
                                                        () => actualFrame == WindowMode.Windowed);

        Assert.AreEqual(PreferenceApplyStatus.FailedAndRestored, result!.Status);
        Assert.HasCount(2, frames);
        Assert.AreEqual((WindowMode.Docked, currentPlacement), frames[0]);
        Assert.AreEqual((WindowMode.Windowed, currentPlacement), frames[1]);
        Assert.AreEqual(WindowMode.Windowed, actualFrame);
        Assert.HasCount(0, tray);
        Assert.AreEqual(previous, service.PersistedSettings);
        Assert.AreEqual(previous, service.EffectiveSettings);
    }

    [TestMethod]
    public async Task QueuedTerminalDockAfterFailedWindowedApplyIgnoresActualDockedFrame()
    {
        var previous = new AppSettings();
        var actualFrame = WindowMode.Docked;
        var frames = new List<WindowMode>();
        var persistEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failPersistence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = CreateService(previous, settings => TerminalApplied(settings, previous),
                                          settings => DesktopApplied(settings, previous), async (_, token) =>
                                          {
                                              persistEntered.SetResult();
                                              await failPersistence.Task.WaitAsync(token);
                                              throw new IOException("Atomic replacement failed.");
                                          }, windowMode: new WindowModeApplication(() => NormalPlacement,
                                              (mode, _) =>
                                              {
                                                  actualFrame = mode;
                                                  frames.Add(mode);
                                              }, _ => Assert.Fail("A rolled back frame must not be committed.")));

        var windowed = service.ApplyWindowModeAsync(WindowMode.Windowed, CancellationToken.None);
        await persistEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(WindowMode.Windowed, actualFrame);

        var guardCalls = 0;
        var docked = service.ApplyWindowModeAsync(WindowMode.Docked, CancellationToken.None, () =>
        {
            guardCalls++;
            Assert.AreEqual(WindowMode.Docked, actualFrame);
            return actualFrame == WindowMode.Windowed;
        });
        failPersistence.SetResult();

        Assert.AreEqual(PreferenceApplyStatus.FailedAndRestored, (await windowed)?.Status);
        Assert.IsNull(await docked);
        Assert.AreEqual(1, guardCalls);
        CollectionAssert.AreEqual(new[] { WindowMode.Windowed, WindowMode.Docked }, frames);
    }

    [TestMethod]
    public async Task CancellationBeforeWindowModePersistenceRestoresFrameAndKeepsCommittedTrayMode()
    {
        var previous = new AppSettings();
        using var cancellation = new CancellationTokenSource();
        var frames = new List<WindowMode>();
        var tray = new List<WindowMode>();
        var persistenceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = CreateService(previous, settings => TerminalApplied(settings, previous),
                                          settings => DesktopApplied(settings, previous), async (_, token) =>
                                          {
                                              persistenceStarted.SetResult();
                                              await Task.Delay(Timeout.InfiniteTimeSpan, token);
                                          }, windowMode: new WindowModeApplication(() => NormalPlacement,
                                              (mode, _) => frames.Add(mode), tray.Add));

        var request = service.ApplyWindowModeAsync(WindowMode.Windowed, cancellation.Token);
        await persistenceStarted.Task;
        await cancellation.CancelAsync();
        var result = await request;

        Assert.AreEqual(PreferenceApplyStatus.FailedAndRestored, result!.Status);
        CollectionAssert.AreEqual(new[] { WindowMode.Windowed, WindowMode.Docked }, frames);
        Assert.HasCount(0, tray);
        Assert.AreEqual(previous, service.PersistedSettings);
        Assert.AreEqual(previous, service.EffectiveSettings);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WindowModeShutdownDuringSaveUsesAtomicCommitResultWithoutLateFrameOrTrayChanges(bool committed)
    {
        var previous = new AppSettings();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<WindowMode>();
        var tray = new List<WindowMode>();
        using var service = CreateService(previous, settings => TerminalApplied(settings, previous),
                                          settings => DesktopApplied(settings, previous), async (_, token) =>
                                          {
                                              entered.SetResult();
                                              try
                                              {
                                                  await Task.Delay(Timeout.InfiniteTimeSpan, token);
                                              }
                                              catch (OperationCanceledException) when (committed == true)
                                              {
                                                  return;
                                              }
                                          }, windowMode: new WindowModeApplication(() => NormalPlacement,
                                              (mode, placement) => frames.Add(mode), tray.Add));

        var request = service.ApplyWindowModeAsync(WindowMode.Windowed, CancellationToken.None);
        await entered.Task;
        await service.StopWindowChangesAsync();
        var result = await request;

        Assert.AreEqual(committed, result!.Succeeded);
        CollectionAssert.AreEqual(new[] { WindowMode.Windowed }, frames);
        Assert.HasCount(0, tray);
        Assert.AreEqual(committed ? WindowMode.Windowed : WindowMode.Docked, service.PersistedSettings.WindowDisplayMode);
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => service.ApplyWindowModeAsync(WindowMode.Docked, CancellationToken.None));
    }
}
