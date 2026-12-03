using System.Text.Json;
using Starboard.Modules.Preferences.Contracts;
using Starboard.Modules.Preferences.Infrastructure;
using Starboard.SharedKernel.Diagnostics;

namespace Starboard.Modules.Preferences.Tests;

[TestClass]
public sealed class JsonSettingsStoreTests
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    [DataRow("Dark")]
    [DataRow("Light")]
    [DataRow("One Dark")]
    [DataRow("Tokyo Night")]
    [DataRow("CRT Green")]
    public async Task SaveAsyncWithBuiltInThemePreservesSelectionAcrossReload(string themeName)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            var store = new JsonSettingsStore(new TestDiagnosticLog(), settingsPath);
            await store.SaveAsync(new AppSettings { Theme = themeName }, CancellationToken.None);

            var reloadedStore = new JsonSettingsStore(new TestDiagnosticLog(), settingsPath);
            var result = await reloadedStore.LoadAsync(CancellationToken.None);
            var theme = PreferencesModule.GetTheme(result.Settings.Theme);

            Assert.IsFalse(result.UsedDefaults);
            Assert.IsNull(result.RecoveryMessage);
            Assert.AreEqual(themeName, result.Settings.Theme);
            Assert.AreEqual(themeName, theme.Name);
            Assert.AreEqual(themeName == "CRT Green", theme.UseCrtEffects);
            Assert.AreEqual(8, result.Settings.SchemaVersion);
            Assert.AreEqual("Cascadia Mono", result.Settings.FontFamily);
            Assert.AreEqual(13, result.Settings.FontSize);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [TestMethod]
    [DataRow("{}", "Tokyo Night")]
    [DataRow("{\"schemaVersion\":1,\"theme\":\"Dark\"}", "Dark")]
    [DataRow("{\"schemaVersion\":1,\"theme\":\"CRT Green\"}", "CRT Green")]
    [DataRow("{\"theme\":null}", "Tokyo Night")]
    [DataRow("{\"theme\":\"\"}", "Tokyo Night")]
    [DataRow("{\"theme\":\"Unknown\"}", "Tokyo Night")]
    public async Task LoadAsyncWithLegacyOrInvalidThemePreservesNormalization(string json, string expectedTheme)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            await File.WriteAllTextAsync(settingsPath, json);
            var store = new JsonSettingsStore(new TestDiagnosticLog(), settingsPath);

            var result = await store.LoadAsync(CancellationToken.None);
            var theme = PreferencesModule.GetTheme(result.Settings.Theme);

            Assert.IsFalse(result.UsedDefaults);
            Assert.IsNull(result.RecoveryMessage);
            Assert.AreEqual(expectedTheme, result.Settings.Theme);
            Assert.AreEqual(expectedTheme == "CRT Green", theme.UseCrtEffects);
            Assert.AreEqual(WindowDisplayMode.Docked, result.Settings.WindowDisplayMode);
            Assert.IsNull(result.Settings.WindowedPlacement);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [TestMethod]
    [DataRow(1, 200)]
    [DataRow(7, 96)]
    public async Task LoadAsyncWithLegacySchemaMigratesHeightAndDiscardsUnsupportedWindowFields(int schema, int expectedHeight)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            var legacy = new AppSettings
            {
                SchemaVersion = schema,
                CollapsedHeightDip = 96,
                Theme = "CRT Green",
                ActivationShortcut = " Ctrl+Shift+S ",
                WindowDisplayMode = WindowDisplayMode.Windowed,
                WindowedPlacement = new WindowedPlacement(-40.25, 16, 960, 540, @"\\.\DISPLAY2", 120, 144, true),
            };
            await File.WriteAllTextAsync(settingsPath, JsonSerializer.Serialize(legacy, SerializerOptions));
            var store = new JsonSettingsStore(new TestDiagnosticLog(), settingsPath);

            var result = await store.LoadAsync(CancellationToken.None);

            var expected = legacy with
            {
                SchemaVersion = 8,
                CollapsedHeightDip = expectedHeight,
                ActivationShortcut = "Ctrl+Shift+S",
                WindowDisplayMode = WindowDisplayMode.Docked,
                WindowedPlacement = null,
            };
            Assert.AreEqual(expected, result.Settings);
            Assert.IsNull(result.RecoveryMessage);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [TestMethod]
    [DataRow("42")]
    [DataRow("2147483648")]
    [DataRow("\"Windowed\"")]
    [DataRow("null")]
    [DataRow("{\"mode\":1}")]
    public async Task LoadAsyncWithInvalidModeDefaultsOnlyModeAndRetainsValidPlacement(string modeJson)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            var json = $$"""
                {
                  "schemaVersion": 8,
                  "theme": "CRT Green",
                  "collapsedHeightDip": 245,
                  "windowDisplayMode": {{modeJson}},
                  "windowedPlacement": {
                    "leftOffsetDip": -12.5, "topOffsetDip": 0, "widthDip": 960, "heightDip": 540,
                    "monitorDeviceName": "DISPLAY2", "dpiX": 120, "dpiY": 144
                  }
                }
                """;
            await File.WriteAllTextAsync(settingsPath, json);
            var store = new JsonSettingsStore(new TestDiagnosticLog(), settingsPath);

            var result = await store.LoadAsync(CancellationToken.None);

            Assert.IsFalse(result.UsedDefaults);
            Assert.IsNull(result.RecoveryMessage);
            Assert.AreEqual(WindowDisplayMode.Docked, result.Settings.WindowDisplayMode);
            Assert.AreEqual(new WindowedPlacement(-12.5, 0, 960, 540, "DISPLAY2", 120, 144), result.Settings.WindowedPlacement);
            Assert.AreEqual("CRT Green", result.Settings.Theme);
            Assert.AreEqual(245, result.Settings.CollapsedHeightDip);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [TestMethod]
    [DataRow("[]")]
    [DataRow("null")]
    [DataRow("{\"topOffsetDip\":0,\"widthDip\":800,\"heightDip\":500,\"dpiX\":120,\"dpiY\":144,\"monitorDeviceName\":\"DISPLAY2\"}")]
    [DataRow("{\"leftOffsetDip\":\"wrong type\",\"topOffsetDip\":0,\"widthDip\":800,\"heightDip\":500,\"dpiX\":120,\"dpiY\":144,\"monitorDeviceName\":\"DISPLAY2\"}")]
    [DataRow("{\"leftOffsetDip\":0,\"topOffsetDip\":0,\"widthDip\":800,\"heightDip\":500,\"dpiX\":-120,\"dpiY\":144,\"monitorDeviceName\":\"DISPLAY2\"}")]
    public async Task LoadAsyncWithIncompleteOrMalformedPlacementRetainsModeAndOtherSettings(string placementJson)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            var json = $$"""{"schemaVersion":8,"windowDisplayMode":1,"windowedPlacement":{{placementJson}},"fontSize":18}""";
            await File.WriteAllTextAsync(settingsPath, json);
            var store = new JsonSettingsStore(new TestDiagnosticLog(), settingsPath);

            var result = await store.LoadAsync(CancellationToken.None);

            Assert.IsFalse(result.UsedDefaults);
            Assert.IsNull(result.RecoveryMessage);
            Assert.AreEqual(WindowDisplayMode.Windowed, result.Settings.WindowDisplayMode);
            Assert.IsNull(result.Settings.WindowedPlacement);
            Assert.AreEqual(18, result.Settings.FontSize);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [TestMethod]
    public async Task LoadAsyncCorruptedPrimaryWithValidBackupRestoresPreviousSettings()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            await File.WriteAllTextAsync(settingsPath, "not valid json");
            const string backupSettingsJson = """
                {
                  "schemaVersion": 4,
                  "theme": "Dark",
                  "fontSize": 15
                }
                """;
            await File.WriteAllTextAsync(settingsPath + ".bak", backupSettingsJson);
            var store = new JsonSettingsStore(new TestDiagnosticLog(), settingsPath);

            var result = await store.LoadAsync(CancellationToken.None);

            Assert.IsFalse(result.UsedDefaults);
            Assert.AreEqual("Dark", result.Settings.Theme);
            Assert.AreEqual(15, result.Settings.FontSize);
            Assert.AreEqual("Ctrl+Alt+S", result.Settings.ActivationShortcut);
            Assert.IsFalse(result.Settings.CommandCompletionNotificationsEnabled);
            Assert.AreEqual("설정 파일을 읽지 못해 이전 설정으로 복구했습니다.", result.RecoveryMessage);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [TestMethod]
    public async Task SaveAsyncReplacesPrimaryOnlyAfterCompleteTemporaryDocumentAndKeepsBackup()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            var store = new JsonSettingsStore(new TestDiagnosticLog(), settingsPath);
            var placement = new WindowedPlacement(-42.5, 32.25, 960.5, 540.75, @"\\.\DISPLAY2", 120, 144);
            var previous = new AppSettings
            {
                Theme = "Dark",
                CollapsedHeightDip = 245,
                WindowedPlacement = placement,
            };
            var next = previous with
            {
                Theme = "Light",
                CommandCompletionNotificationsEnabled = true,
                WindowDisplayMode = WindowDisplayMode.Windowed,
                WindowedPlacement = placement with { IsMaximized = true },
            };
            await store.SaveAsync(previous, CancellationToken.None);
            await store.SaveAsync(next, CancellationToken.None);

            var result = await new JsonSettingsStore(new TestDiagnosticLog(), settingsPath).LoadAsync(CancellationToken.None);
            var currentJson = await File.ReadAllTextAsync(settingsPath);
            var backupJson = await File.ReadAllTextAsync(settingsPath + ".bak");
            using var currentDocument = JsonDocument.Parse(currentJson);
            var backup = JsonSerializer.Deserialize<AppSettings>(backupJson, SerializerOptions);

            Assert.AreEqual(next, result.Settings);
            Assert.AreEqual(1, currentDocument.RootElement.GetProperty("windowDisplayMode").GetInt32());
            Assert.AreEqual(previous, backup);
            Assert.AreEqual(0, Directory.GetFiles(directory, "*.tmp").Length);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SaveAsyncWithCanceledOrBlockedReplacementRetainsPreviousModeAndPlacement(bool canceled)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var settingsPath = Path.Combine(directory, "settings.json");
            var store = new JsonSettingsStore(new TestDiagnosticLog(), settingsPath);
            var backup = new AppSettings { Theme = "Dark" };
            var previous = backup with
            {
                WindowDisplayMode = WindowDisplayMode.Windowed,
                WindowedPlacement = new WindowedPlacement(40, 50, 800, 600, @"\\.\DISPLAY2", 120, 144, true),
            };
            await store.SaveAsync(backup, CancellationToken.None);
            await store.SaveAsync(previous, CancellationToken.None);
            var requested = new AppSettings();

            if (canceled == true)
            {
                await Assert.ThrowsAsync<OperationCanceledException>(() => store.SaveAsync(requested, new CancellationToken(true)));
            }
            else
            {
                using var lockedPrimary = File.Open(settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(requested, CancellationToken.None));
            }

            var result = await store.LoadAsync(CancellationToken.None);
            var backupJson = await File.ReadAllTextAsync(settingsPath + ".bak");

            Assert.AreEqual(previous, result.Settings);
            Assert.AreEqual(backup, JsonSerializer.Deserialize<AppSettings>(backupJson, SerializerOptions));
            Assert.HasCount(0, Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    [TestMethod]
    public async Task SaveAsyncFailureDoesNotOverwriteTheExistingSettingsFile()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var blockedPath = Path.Combine(directory, "blocked");
            await File.WriteAllTextAsync(blockedPath, "existing file");
            var settingsPath = Path.Combine(blockedPath, "settings.json");
            var store = new JsonSettingsStore(new TestDiagnosticLog(), settingsPath);

            await Assert.ThrowsExactlyAsync<IOException>(async () =>
                await store.SaveAsync(new AppSettings { Theme = "Dark" }, CancellationToken.None));

            var existingContent = await File.ReadAllTextAsync(blockedPath);
            Assert.AreEqual("existing file", existingContent);
        }
        finally
        {
            DeleteTemporaryDirectory(directory);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Starboard.Preferences.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        return directory;
    }

    private static void DeleteTemporaryDirectory(string directory)
    {
        if (Directory.Exists(directory) == true)
        {
            Directory.Delete(directory, true);
        }
    }

    private sealed class TestDiagnosticLog : IDiagnosticLog
    {
        public void Write(DiagnosticLevel level, string subsystem, string operation, string message,
                          Exception? exception = null)
        {
        }
    }
}
