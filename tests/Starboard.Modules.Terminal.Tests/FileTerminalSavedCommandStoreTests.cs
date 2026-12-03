using System.Text.Json;
using Starboard.Modules.Terminal.Application;
using Starboard.Modules.Terminal.Contracts;
using Starboard.Modules.Terminal.Infrastructure;

namespace Starboard.Modules.Terminal.Tests;

internal sealed class SavedCommandTestFiles : IDisposable
{
    private readonly string _directory = Directory.CreateDirectory(
        System.IO.Path.Combine(AppContext.BaseDirectory, $"saved-command-tests-{Guid.NewGuid():N}")).FullName;

    internal string Path => System.IO.Path.Combine(_directory, "saved-commands.json");

    public void Dispose()
    {
        File.Delete(Path + ".tmp");
        File.Delete(Path);
        Directory.Delete(_directory);
    }
}

[TestClass]
public sealed class FileTerminalSavedCommandStoreTests
{
    private static readonly string[] _rootProperties = ["schemaVersion", "revision", "items"];
    private static readonly string[] _itemProperties = ["id", "name", "text"];

    [TestMethod]
    public async Task LoadAsyncMissingFileReturnsIndependentEmptyRevision()
    {
        using var files = new SavedCommandTestFiles();
        using var store = new FileTerminalSavedCommandStore(files.Path);

        var result = await store.LoadAsync(CancellationToken.None);

        Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, result.Status);
        Assert.IsNotNull(result.Snapshot);
        Assert.AreEqual(0L, result.Snapshot.Revision);
        Assert.AreEqual(0, result.Snapshot.Items.Count);
        Assert.IsFalse(File.Exists(files.Path));
        Assert.AreEqual("saved-commands.json", Path.GetFileName(FileTerminalSavedCommandStore.GetDefaultPath()));
        Assert.AreNotEqual(FileTerminalSavedTabStore.GetDefaultPath(), FileTerminalSavedCommandStore.GetDefaultPath());
    }

    [TestMethod]
    public async Task MutateAsyncFileLockedAgainstReplaceRollsBackAndCanRetry()
    {
        using var files = new SavedCommandTestFiles();
        using var store = new FileTerminalSavedCommandStore(files.Path);
        var service = new TerminalSavedCommandService(store);
        var created = await service.CreateAsync(new TerminalSavedCommandCreateRequest(Guid.NewGuid(), "Fixture", "기존"),
                                                CancellationToken.None);
        Assert.IsNotNull(created.Snapshot);
        var original = await File.ReadAllBytesAsync(files.Path);
        var id = created.Snapshot.Items.Single().Id;
        var request = new TerminalSavedCommandUpdateRequest(Guid.NewGuid(), id, 1, "Fixture", "변경");

        using (var reader = new FileStream(files.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = await service.UpdateAsync(request, CancellationToken.None);

            Assert.AreEqual(TerminalSavedCommandStatus.StorageUnavailable, failed.Status);
            Assert.AreEqual(request.RequestId, failed.RequestId);
            Assert.IsNotNull(failed.Snapshot);
            Assert.AreEqual(1L, failed.Snapshot.Revision);
            Assert.IsTrue(failed.Snapshot.Items.SequenceEqual(created.Snapshot.Items));
            Assert.IsFalse(File.Exists(files.Path + ".tmp"));
        }

        var afterFailure = await File.ReadAllBytesAsync(files.Path);
        Assert.IsTrue(original.AsSpan().SequenceEqual(afterFailure));
        var retried = await service.UpdateAsync(request, CancellationToken.None);
        Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, retried.Status);
        Assert.AreEqual(2L, retried.Snapshot?.Revision);
        Assert.AreEqual(id, retried.Snapshot?.Items.Single().Id);
        Assert.IsFalse(File.Exists(files.Path + ".tmp"));
    }

    [TestMethod]
    public async Task LoadAsyncUnreadableFileDoesNotTreatItAsMissing()
    {
        using var files = new SavedCommandTestFiles();
        using var store = new FileTerminalSavedCommandStore(files.Path);
        var service = new TerminalSavedCommandService(store);
        var request = new TerminalSavedCommandCreateRequest(Guid.NewGuid(), "Fixture", "임시");
        var created = await service.CreateAsync(request, CancellationToken.None);
        Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, created.Status);

        using (var reader = new FileStream(files.Path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var load = await service.ListAsync(Guid.NewGuid(), CancellationToken.None);
            var failed = await service.CreateAsync(request, CancellationToken.None);

            Assert.AreEqual(TerminalSavedCommandStatus.StorageUnavailable, load.Status);
            Assert.AreEqual(TerminalSavedCommandStatus.StorageUnavailable, failed.Status);
            Assert.IsNull(load.Snapshot);
            Assert.IsNull(failed.Snapshot);
        }

        var restored = await store.LoadAsync(CancellationToken.None);
        Assert.AreEqual(1L, restored.Snapshot?.Revision);
        Assert.AreEqual(1, restored.Snapshot?.Items.Count);
    }

    [TestMethod]
    public async Task MutateAsyncUnsupportedOrInvalidFilePreservesOriginalBytes()
    {
        using var files = new SavedCommandTestFiles();
        using var store = new FileTerminalSavedCommandStore(files.Path);
        var service = new TerminalSavedCommandService(store);
        var request = new TerminalSavedCommandCreateRequest(Guid.NewGuid(), "Fixture", "임시");
        var id = Guid.NewGuid().ToString("N");
        var validItem = $$"""{"id":"{{id}}","name":"Fixture","text":"\uAC00"}""";
        var invalidText = $$"""{"id":"{{id}}","name":"Fixture","text":"\u2028"}""";
        var invalidSurrogate = $$"""{"id":"{{id}}","name":"Fixture","text":"\ud800"}""";
        var invalidDocuments = new string[]
        {
            "{",
            """{"schemaVersion":1,"items":[]}""",
            """{"schemaVersion":1,"revision":-1,"items":[]}""",
            """{"schemaVersion":1,"revision":9007199254740992,"items":[]}""",
            """{"schemaVersion":1,"revision":0,"revision":1,"items":[]}""",
            $$"""{"schemaVersion":1,"revision":1,"items":[{{validItem}},{{validItem}}]}""",
            $$"""{"schemaVersion":1,"revision":1,"items":[{{invalidText}}]}""",
            $$"""{"schemaVersion":1,"revision":1,"items":[{{invalidSurrogate}}]}""",
            new string(' ', FileTerminalSavedCommandStore.MaximumFileSizeBytes + 1),
        };
        var futureDocuments = new[]
        {
            """{"schemaVersion":2,"unknownShape":true}""",
            """{"schemaVersion":12345678901234567890}""",
        };

        foreach (var json in invalidDocuments)
        {
            await AssertFileProtectedAsync(json, TerminalSavedCommandStatus.InvalidFile);
        }

        foreach (var json in futureDocuments)
        {
            await AssertFileProtectedAsync(json, TerminalSavedCommandStatus.FutureSchema);
        }

        async Task AssertFileProtectedAsync(string json, TerminalSavedCommandStatus status)
        {
            await File.WriteAllTextAsync(files.Path, json);
            var original = await File.ReadAllBytesAsync(files.Path);
            var loaded = await store.LoadAsync(CancellationToken.None);
            var rejected = await service.CreateAsync(request, CancellationToken.None);

            Assert.AreEqual(status, loaded.Status);
            Assert.AreEqual(status, rejected.Status);
            Assert.IsNull(loaded.Snapshot);
            Assert.IsNull(rejected.Snapshot);
            var after = await File.ReadAllBytesAsync(files.Path);
            Assert.IsTrue(original.AsSpan().SequenceEqual(after));
            Assert.IsFalse(File.Exists(files.Path + ".tmp"));
        }
    }

    [TestMethod]
    public async Task MutateAsyncConcurrentWritesSerializeRevisionAndPersistWholeDocument()
    {
        using var files = new SavedCommandTestFiles();
        using var store = new FileTerminalSavedCommandStore(files.Path);
        var service = new TerminalSavedCommandService(store);
        var writes = Enumerable.Range(1, 8).Select(index =>
            service.CreateAsync(new TerminalSavedCommandCreateRequest(Guid.NewGuid(), $"Fixture {index}", "임시"),
                                CancellationToken.None));

        var results = await Task.WhenAll(writes);
        Assert.IsTrue(results.All(result => result.Status == TerminalSavedCommandStatus.Succeeded));
        CollectionAssert.AreEquivalent(Enumerable.Range(1, 8).Select(value => (long)value).ToArray(),
                                       results.Select(result => result.Snapshot!.Revision).ToArray());
        var loaded = await store.LoadAsync(CancellationToken.None);
        Assert.IsNotNull(loaded.Snapshot);
        Assert.AreEqual(8, loaded.Snapshot.Items.Select(item => item.Id).Distinct().Count());

        var request = new TerminalSavedCommandDeleteRequest(Guid.NewGuid(), loaded.Snapshot.Items[0].Id, 8);
        var otherRequest = new TerminalSavedCommandDeleteRequest(Guid.NewGuid(), loaded.Snapshot.Items[1].Id, 8);
        var competing = await Task.WhenAll(service.DeleteAsync(request, CancellationToken.None),
                                           service.DeleteAsync(otherRequest, CancellationToken.None));
        CollectionAssert.AreEquivalent(new[] { TerminalSavedCommandStatus.Succeeded,
                                               TerminalSavedCommandStatus.RevisionConflict },
                                       competing.Select(result => result.Status).ToArray());

        var bytes = await File.ReadAllBytesAsync(files.Path);
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        CollectionAssert.AreEquivalent(_rootProperties,
                                       root.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual(9L, root.GetProperty("revision").GetInt64());
        Assert.AreEqual(7, root.GetProperty("items").GetArrayLength());
        CollectionAssert.AreEquivalent(_itemProperties,
                                       root.GetProperty("items")[0].EnumerateObject()
                                           .Select(property => property.Name).ToArray());
        Assert.IsFalse(File.Exists(files.Path + ".tmp"));
    }
}
