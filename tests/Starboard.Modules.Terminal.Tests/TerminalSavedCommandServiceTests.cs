using Starboard.Modules.Terminal.Application;
using Starboard.Modules.Terminal.Contracts;
using Starboard.Modules.Terminal.Infrastructure;

namespace Starboard.Modules.Terminal.Tests;

internal sealed class SavedCommandLookupTestStore(TerminalSavedCommandsSnapshot snapshot) : ITerminalSavedCommandStore
{
    public Task<TerminalSavedCommandStoreResult> LoadAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.Succeeded, snapshot));
    }

    public Task<TerminalSavedCommandStoreResult> MutateAsync(
        long? expectedRevision, Func<List<TerminalSavedCommand>, TerminalSavedCommandStatus> mutate,
        CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }
}

[TestClass]
public sealed class TerminalSavedCommandServiceTests
{
    [TestMethod]
    public async Task CommandsAcrossRestartsPreserveTextAndStableDistinctIds()
    {
        using var files = new SavedCommandTestFiles();
        const string firstText = "  '한글' \"문자열\" 😀  ";
        const string editedText = "  \"수정\" '문자열'  ";
        Guid firstId;
        Guid secondId;

        using (var store = new FileTerminalSavedCommandStore(files.Path))
        {
            var service = new TerminalSavedCommandService(store);
            var first = new TerminalSavedCommandCreateRequest(Guid.NewGuid(), "  같은 이름  ", firstText, 0);
            var second = new TerminalSavedCommandCreateRequest(Guid.NewGuid(), "같은 이름", "다른 본문", 1);
            var created = await service.CreateAsync(first, CancellationToken.None);
            var updated = await service.CreateAsync(second, CancellationToken.None);

            Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, created.Status);
            Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, updated.Status);
            Assert.AreEqual(first.RequestId, created.RequestId);
            Assert.AreEqual(second.RequestId, updated.RequestId);
            firstId = created.Snapshot!.Items.Single().Id;
            secondId = updated.Snapshot!.Items[1].Id;
            Assert.AreNotEqual(Guid.Empty, firstId);
            Assert.AreNotEqual(Guid.Empty, secondId);
            Assert.AreNotEqual(firstId, secondId);
        }

        using (var store = new FileTerminalSavedCommandStore(files.Path))
        {
            var service = new TerminalSavedCommandService(store);
            var requestId = Guid.NewGuid();
            var listing = await service.ListAsync(requestId, CancellationToken.None);
            Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, listing.Status);
            Assert.AreEqual(requestId, listing.RequestId);
            Assert.IsNotNull(listing.Snapshot);
            Assert.AreEqual(2L, listing.Snapshot.Revision);
            Assert.AreEqual(firstId, listing.Snapshot.Items[0].Id);
            Assert.AreEqual(secondId, listing.Snapshot.Items[1].Id);
            Assert.IsTrue(listing.Snapshot.Items.All(item => item.Name == "같은 이름"));
            Assert.IsTrue(listing.Snapshot.Items[0].Text == firstText);

            var edit = new TerminalSavedCommandUpdateRequest(Guid.NewGuid(), firstId, 2, " 수정 ", editedText);
            var edited = await service.UpdateAsync(edit, CancellationToken.None);
            Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, edited.Status);
            Assert.AreEqual(3L, edited.Snapshot?.Revision);
            Assert.AreEqual(firstId, edited.Snapshot?.Items[0].Id);

            var delete = new TerminalSavedCommandDeleteRequest(Guid.NewGuid(), secondId, 3);
            var deleted = await service.DeleteAsync(delete, CancellationToken.None);
            Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, deleted.Status);
            Assert.AreEqual(4L, deleted.Snapshot?.Revision);
        }

        using (var store = new FileTerminalSavedCommandStore(files.Path))
        {
            var service = new TerminalSavedCommandService(store);
            var request = new TerminalSavedCommandLookupRequest(Guid.NewGuid(), firstId, 4);
            var result = await service.ResolveAsync(request, CancellationToken.None);
            var deleted = await service.ResolveAsync(request with { Id = secondId }, CancellationToken.None);
            Assert.AreEqual(request.RequestId, result.RequestId);
            Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, result.Status);
            Assert.IsTrue(result.Text == editedText);
            Assert.AreEqual(TerminalSavedCommandStatus.NotFound, deleted.Status);
            Assert.IsNull(deleted.Text);
        }
    }

    [TestMethod]
    public async Task CommandsWithStaleRevisionOrInvalidEditDoNotCommitOrResolveText()
    {
        using var files = new SavedCommandTestFiles();
        using var store = new FileTerminalSavedCommandStore(files.Path);
        var service = new TerminalSavedCommandService(store);
        var create = new TerminalSavedCommandCreateRequest(Guid.NewGuid(), "Fixture", "기존", 0);
        var created = await service.CreateAsync(create, CancellationToken.None);
        Assert.IsNotNull(created.Snapshot);
        var id = created.Snapshot.Items.Single().Id;
        var original = await File.ReadAllBytesAsync(files.Path);

        var edit = new TerminalSavedCommandUpdateRequest(Guid.NewGuid(), id, 0, "Fixture", "변경");
        var delete = new TerminalSavedCommandDeleteRequest(Guid.NewGuid(), id, 0);
        var lookup = new TerminalSavedCommandLookupRequest(Guid.NewGuid(), id, 0);
        var staleCreate = await service.CreateAsync(create, CancellationToken.None);
        var staleEdit = await service.UpdateAsync(edit, CancellationToken.None);
        var staleDelete = await service.DeleteAsync(delete, CancellationToken.None);
        var staleLookup = await service.ResolveAsync(lookup, CancellationToken.None);
        var invalidEdit = await service.UpdateAsync(edit with { ExpectedRevision = 1, Text = "임시\r\n" },
                                                    CancellationToken.None);
        var missing = await service.DeleteAsync(delete with { ExpectedRevision = 1, Id = Guid.NewGuid() },
                                                CancellationToken.None);

        AssertPriorSnapshot(staleCreate, TerminalSavedCommandStatus.RevisionConflict);
        AssertPriorSnapshot(staleEdit, TerminalSavedCommandStatus.RevisionConflict);
        AssertPriorSnapshot(staleDelete, TerminalSavedCommandStatus.RevisionConflict);
        Assert.AreEqual(TerminalSavedCommandStatus.RevisionConflict, staleLookup.Status);
        Assert.IsNull(staleLookup.Text);
        AssertPriorSnapshot(invalidEdit, TerminalSavedCommandStatus.InvalidText);
        AssertPriorSnapshot(missing, TerminalSavedCommandStatus.NotFound);
        var after = await File.ReadAllBytesAsync(files.Path);
        Assert.IsTrue(original.AsSpan().SequenceEqual(after));

        void AssertPriorSnapshot(TerminalSavedCommandResult result, TerminalSavedCommandStatus status)
        {
            Assert.AreEqual(status, result.Status);
            Assert.IsNotNull(result.Snapshot);
            Assert.AreEqual(1L, result.Snapshot.Revision);
            Assert.IsTrue(result.Snapshot.Items.SequenceEqual(created.Snapshot.Items));
        }
    }

    [TestMethod]
    public async Task CreateAsyncRoundTripsAtExactLimitsAndRejectsOverflow()
    {
        using var files = new SavedCommandTestFiles();
        using var store = new FileTerminalSavedCommandStore(files.Path);
        var service = new TerminalSavedCommandService(store);
        var name = new string('가', 80);
        var text = new string('나', 2_048);
        var request = new TerminalSavedCommandCreateRequest(Guid.NewGuid(), $" {name} ", text);

        var invalidName = await service.CreateAsync(request with { Name = name + "가" }, CancellationToken.None);
        var invalidText = await service.CreateAsync(request with { Text = text + "나" }, CancellationToken.None);
        Assert.AreEqual(TerminalSavedCommandStatus.InvalidName, invalidName.Status);
        Assert.AreEqual(TerminalSavedCommandStatus.InvalidText, invalidText.Status);
        Assert.IsFalse(File.Exists(files.Path));

        var seededItems = Enumerable.Range(0, 49).Select(_ => new TerminalSavedCommand(Guid.NewGuid(), name, text));
        var seeded = await store.MutateAsync(0, items =>
        {
            items.AddRange(seededItems);
            return TerminalSavedCommandStatus.Succeeded;
        }, CancellationToken.None);
        Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, seeded.Status);

        var created = await service.CreateAsync(request, CancellationToken.None);
        Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, created.Status);

        var overLimit = await service.CreateAsync(request, CancellationToken.None);
        Assert.AreEqual(TerminalSavedCommandStatus.LimitReached, overLimit.Status);
        var loaded = await service.ListAsync(Guid.NewGuid(), CancellationToken.None);
        Assert.IsNotNull(loaded.Snapshot);
        Assert.AreEqual(2L, loaded.Snapshot.Revision);
        Assert.AreEqual(50, loaded.Snapshot.Items.Count);
        Assert.IsTrue(loaded.Snapshot.Items.All(item => item.Name == name && item.Text == text));
    }

    [TestMethod]
    [DataRow(0x00)]
    [DataRow(0x09)]
    [DataRow(0x0A)]
    [DataRow(0x0D)]
    [DataRow(0x1B)]
    [DataRow(0x7F)]
    [DataRow(0x80)]
    [DataRow(0x85)]
    [DataRow(0x9F)]
    [DataRow(0x2028)]
    [DataRow(0x2029)]
    [DataRow(0xD800)]
    public async Task CommandsWithForbiddenCharacterFailBothSaveAndHostLookup(int codeUnit)
    {
        using var files = new SavedCommandTestFiles();
        using var store = new FileTerminalSavedCommandStore(files.Path);
        var service = new TerminalSavedCommandService(store);
        var invalid = $"{(char)codeUnit}Fixture";
        var invalidName = new TerminalSavedCommandCreateRequest(Guid.NewGuid(), invalid, "Fixture");
        var invalidText = new TerminalSavedCommandCreateRequest(Guid.NewGuid(), "Fixture", invalid);

        var nameResult = await service.CreateAsync(invalidName, CancellationToken.None);
        var textResult = await service.CreateAsync(invalidText, CancellationToken.None);
        Assert.AreEqual(TerminalSavedCommandStatus.InvalidName, nameResult.Status);
        Assert.AreEqual(TerminalSavedCommandStatus.InvalidText, textResult.Status);
        Assert.IsFalse(File.Exists(files.Path));

        var item = new TerminalSavedCommand(Guid.NewGuid(), "Fixture", invalid);
        var snapshot = new TerminalSavedCommandsSnapshot(1, [item]);
        var lookup = new TerminalSavedCommandService(new SavedCommandLookupTestStore(snapshot));
        var request = new TerminalSavedCommandLookupRequest(Guid.NewGuid(), item.Id, 1);
        var lookupResult = await lookup.ResolveAsync(request, CancellationToken.None);
        Assert.AreEqual(TerminalSavedCommandStatus.InvalidText, lookupResult.Status);
        Assert.IsNull(lookupResult.Text);
    }
}
