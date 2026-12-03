using Starboard.Modules.Terminal.Application;
using Starboard.Modules.Terminal.Contracts;
using Starboard.Modules.Terminal.Infrastructure;

namespace Starboard.Modules.Terminal.Tests;

[TestClass]
public sealed class TerminalSavedCommandDispatchTests
{
    private const string Command = "  Write-Output '한글'  ";

    [TestMethod]
    public async Task CopyReportsOnlyActualClipboardOutcomeAndNeverUsesRendererText()
    {
        var fixture = new DispatchFixture();
        fixture.ClipboardAvailable = false;
        var request = fixture.CreateRequest(TerminalSavedCommandOperation.Copy) with { Text = "not stored" };
        var attempt = fixture.ExecuteAsync(request);
        fixture.CompleteLookup();
        await attempt;

        Assert.AreEqual(Command, fixture.ClipboardAttempts.Single());
        Assert.AreEqual(TerminalSavedCommandStatus.ClipboardFailed, fixture.Results.Single().Status);
        Assert.IsNull(fixture.Results.Single().Snapshot);

        fixture.ClipboardAvailable = true;
        await fixture.ExecuteAsync(request);
        Assert.HasCount(1, fixture.ClipboardAttempts);
        await fixture.ExecuteAsync(request with { RequestId = Guid.NewGuid() });
        Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, fixture.Results[1].Status);
        Assert.HasCount(2, fixture.ClipboardAttempts);
        Assert.HasCount(0, fixture.Pastes);
    }

    [TestMethod]
    [DataRow("paste")]
    [DataRow("copy")]
    public async Task StaleRevisionNeverReleasesStoredText(string operation)
    {
        var fixture = new DispatchFixture();
        var request = fixture.CreateRequest(operation == "copy" ? TerminalSavedCommandOperation.Copy : TerminalSavedCommandOperation.Paste);
        var attempt = fixture.ExecuteAsync(request);
        fixture.CompleteLookup(revision: 5);
        await attempt;

        Assert.AreEqual(TerminalSavedCommandStatus.RevisionConflict, fixture.Results.Single().Status);
        Assert.HasCount(0, fixture.ClipboardAttempts);
        Assert.HasCount(0, fixture.Pastes);
        Assert.IsFalse(fixture.Dispatch.TryConsumePaste(request with { Operation = TerminalSavedCommandOperation.Input }));
    }

    [TestMethod]
    [DataRow("target")]
    [DataRow("renderer")]
    [DataRow("cancel")]
    [DataRow("mutation")]
    public async Task InvalidationDuringLookupPreventsPaste(string invalidation)
    {
        var fixture = new DispatchFixture();
        using var cancellation = new CancellationTokenSource();
        var paste = fixture.CreateRequest(TerminalSavedCommandOperation.Paste);
        var attempt = fixture.ExecuteAsync(paste, cancellation.Token);
        switch (invalidation)
        {
            case "target":
                fixture.TargetCurrent = false;
                break;
            case "renderer":
                fixture.RendererCurrent = false;
                fixture.Dispatch.ResetRenderer();
                break;
            case "cancel":
                cancellation.Cancel();
                break;
            case "mutation":
                await fixture.ExecuteAsync(fixture.CreateRequest(TerminalSavedCommandOperation.Delete));
                break;
        }

        fixture.CompleteLookup();
        await attempt;

        Assert.HasCount(0, fixture.Pastes);
        Assert.HasCount(0, fixture.ClipboardAttempts);
        Assert.IsFalse(fixture.Dispatch.TryConsumePaste(paste with { Operation = TerminalSavedCommandOperation.Input }));
        if (invalidation is "renderer" or "cancel")
        {
            Assert.HasCount(0, fixture.Results);
        }
        else
        {
            Assert.AreEqual(TerminalSavedCommandStatus.TargetChanged, fixture.Results.Last().Status);
        }
    }

    [TestMethod]
    public async Task PasteAuthorizationRequiresMatchingLiveTargetAndAllowsOnlyOneInput()
    {
        var fixture = new DispatchFixture();
        var request = fixture.CreateRequest(TerminalSavedCommandOperation.Paste);
        var attempt = fixture.ExecuteAsync(request);
        await fixture.ExecuteAsync(request);
        fixture.CompleteLookup();
        await attempt;

        Assert.AreEqual(Command, fixture.Pastes.Single());
        Assert.HasCount(0, fixture.ClipboardAttempts);
        var input = request with { Operation = TerminalSavedCommandOperation.Input };
        Assert.IsFalse(fixture.Dispatch.TryConsumePaste(input with { RendererInstanceId = Guid.NewGuid() }));
        Assert.IsFalse(fixture.Dispatch.TryConsumePaste(input with { Session = new TerminalSessionReference(fixture.Session.SessionId, 9) }));
        Assert.IsTrue(fixture.Dispatch.TryConsumePaste(input));
        Assert.IsFalse(fixture.Dispatch.TryConsumePaste(input));

        var next = request with { RequestId = Guid.NewGuid() };
        await fixture.ExecuteAsync(next);
        fixture.TargetCurrent = false;
        var lateInput = input with { RequestId = next.RequestId };
        Assert.IsFalse(fixture.Dispatch.TryConsumePaste(lateInput));
        fixture.TargetCurrent = true;
        Assert.IsFalse(fixture.Dispatch.TryConsumePaste(lateInput));
    }

    [TestMethod]
    public async Task RendererMutationsPersistAndListReflectsCommittedRevisionAfterReopen()
    {
        using var files = new SavedCommandTestFiles();
        var rendererId = Guid.NewGuid();
        var create = new TerminalSavedCommandRendererRequest(TerminalSavedCommandOperation.Create, Guid.NewGuid(), rendererId,
                                                             Name: "이름", Text: Command);
        Guid keptId;
        using (var store = new FileTerminalSavedCommandStore(files.Path))
        {
            var dispatcher = new TerminalSavedCommandDispatch(new TerminalSavedCommandService(store));
            var created = await ExecuteListOperationAsync(dispatcher, create);
            keptId = created.Items.Single().Id;
            var update = new TerminalSavedCommandRendererRequest(TerminalSavedCommandOperation.Update, Guid.NewGuid(), rendererId,
                                                                 keptId, created.Revision, "수정", Command);
            var updated = await ExecuteListOperationAsync(dispatcher, update);
            var added = await ExecuteListOperationAsync(dispatcher, create with
            {
                RequestId = Guid.NewGuid(),
                ExpectedRevision = updated.Revision,
            });
            var remove = new TerminalSavedCommandRendererRequest(TerminalSavedCommandOperation.Delete, Guid.NewGuid(), rendererId,
                                                                 added.Items[1].Id, added.Revision);
            var deleted = await ExecuteListOperationAsync(dispatcher, remove);
            Assert.HasCount(1, deleted.Items);
        }

        using var reopened = new FileTerminalSavedCommandStore(files.Path);
        var newDispatcher = new TerminalSavedCommandDispatch(new TerminalSavedCommandService(reopened));
        var list = new TerminalSavedCommandRendererRequest(TerminalSavedCommandOperation.List, Guid.NewGuid(), Guid.NewGuid());
        var restored = await ExecuteListOperationAsync(newDispatcher, list);
        Assert.AreEqual(4L, restored.Revision);
        Assert.AreEqual(new TerminalSavedCommand(keptId, "수정", Command), restored.Items.Single());
    }

    private static async Task<TerminalSavedCommandsSnapshot> ExecuteListOperationAsync(TerminalSavedCommandDispatch dispatcher,
                                                                                       TerminalSavedCommandRendererRequest request)
    {
        var results = new List<TerminalSavedCommandResult>();
        await dispatcher.ExecuteAsync(request, () => true, () => false, _ => throw new AssertFailedException(),
                                      results.Add, _ => throw new AssertFailedException(), CancellationToken.None);
        var result = results.Single();
        Assert.AreEqual(TerminalSavedCommandStatus.Succeeded, result.Status);
        Assert.IsNotNull(result.Snapshot);
        return result.Snapshot;
    }

    private sealed class DispatchFixture : ITerminalSavedCommandStore
    {
        private readonly Guid itemId = Guid.NewGuid();
        private readonly Guid rendererId = Guid.NewGuid();
        private readonly TaskCompletionSource<TerminalSavedCommandStoreResult> lookup = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal DispatchFixture()
        {
            Dispatch = new TerminalSavedCommandDispatch(new TerminalSavedCommandService(this));
        }

        internal TerminalSavedCommandDispatch Dispatch { get; }
        internal TerminalSessionReference Session { get; } = new(Guid.NewGuid(), 8);
        internal List<string> ClipboardAttempts { get; } = [];
        internal List<string> Pastes { get; } = [];
        internal List<TerminalSavedCommandResult> Results { get; } = [];
        internal bool ClipboardAvailable { get; set; } = true;
        internal bool RendererCurrent { get; set; } = true;
        internal bool TargetCurrent { get; set; } = true;

        public Task<TerminalSavedCommandStoreResult> LoadAsync(CancellationToken cancellationToken)
        {
            return lookup.Task;
        }

        public Task<TerminalSavedCommandStoreResult> MutateAsync(
            long? expectedRevision, Func<List<TerminalSavedCommand>, TerminalSavedCommandStatus> mutate,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.Succeeded,
                                                                      new TerminalSavedCommandsSnapshot(5, [])));
        }

        internal void CompleteLookup(long revision = 4)
        {
            var snapshot = new TerminalSavedCommandsSnapshot(revision, [new TerminalSavedCommand(itemId, "이름", Command)]);
            lookup.SetResult(new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.Succeeded, snapshot));
        }

        internal TerminalSavedCommandRendererRequest CreateRequest(TerminalSavedCommandOperation operation)
        {
            return new TerminalSavedCommandRendererRequest(operation, Guid.NewGuid(), rendererId, itemId, 4,
                                                           Session: operation == TerminalSavedCommandOperation.Paste ? Session : null);
        }

        internal Task ExecuteAsync(TerminalSavedCommandRendererRequest request, CancellationToken cancellationToken = default)
        {
            return Dispatch.ExecuteAsync(request, () => RendererCurrent, () => TargetCurrent, TryCopy,
                                         Results.Add, Pastes.Add, cancellationToken);
        }

        private bool TryCopy(string text)
        {
            ClipboardAttempts.Add(text);
            return ClipboardAvailable;
        }
    }
}
