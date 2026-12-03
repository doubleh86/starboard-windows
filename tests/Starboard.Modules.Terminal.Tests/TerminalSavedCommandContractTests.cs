using Starboard.Modules.Terminal.Application;
using Starboard.Modules.Terminal.Contracts;

namespace Starboard.Modules.Terminal.Tests;

[TestClass]
public sealed class TerminalSavedCommandContractTests
{
    [TestMethod]
    public void SnapshotPreservesItemsWhenOriginalListMutates()
    {
        var id = Guid.NewGuid();
        var source = new List<TerminalSavedCommand> { new TerminalSavedCommand(id, "Fixture", "임시") };
        var snapshot = new TerminalSavedCommandsSnapshot(7, source);
        source.Clear();

        Assert.AreEqual(7L, snapshot.Revision);
        Assert.AreEqual(id, snapshot.Items.Single().Id);
    }

    [TestMethod]
    public void ToStringRedactsUserContent()
    {
        const string name = "fixture-name-39";
        const string text = "fixture-text-39";
        var requestId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var item = new TerminalSavedCommand(id, name, text);
        var snapshot = new TerminalSavedCommandsSnapshot(1, [item]);
        object[] values =
        [
            item,
            snapshot,
            new TerminalSavedCommandCreateRequest(requestId, name, text),
            new TerminalSavedCommandUpdateRequest(requestId, id, 1, name, text),
            new TerminalSavedCommandLookupResult(requestId, TerminalSavedCommandStatus.Succeeded, text),
            new TerminalSavedCommandResult(requestId, TerminalSavedCommandStatus.Succeeded, snapshot),
        ];

        foreach (var value in values)
        {
            var diagnostic = value.ToString();
            Assert.IsNotNull(diagnostic);
            Assert.IsFalse(diagnostic.Contains(name, StringComparison.Ordinal));
            Assert.IsFalse(diagnostic.Contains(text, StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public void ValidateRejectsEmptyOrWhitespaceOnlyFields()
    {
        Assert.AreEqual(TerminalSavedCommandStatus.InvalidName,
                        TerminalSavedCommandValidator.Validate(" \u3000 ", "Fixture", out _));
        Assert.AreEqual(TerminalSavedCommandStatus.InvalidText,
                        TerminalSavedCommandValidator.Validate("Fixture", " \u3000 ", out _));
        Assert.AreEqual(TerminalSavedCommandStatus.InvalidText,
                        TerminalSavedCommandValidator.Validate("Fixture", null, out _));
    }
}
