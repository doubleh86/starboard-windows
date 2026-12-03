using System.Text.Json;
using Starboard.Modules.Terminal.Application;
using Starboard.Modules.Terminal.Contracts;
using Starboard.Modules.Terminal.Domain;

namespace Starboard.Modules.Terminal.Tests;

[TestClass]
public sealed class RendererProtocolTests
{
    private static readonly TerminalSessionId SessionId = new(Guid.Parse("10000000-0000-0000-0000-000000000001"));

    [TestMethod]
    [DataRow("request-saved-commands", "List")]
    [DataRow("create-saved-command", "Create")]
    [DataRow("update-saved-command", "Update")]
    [DataRow("delete-saved-command", "Delete")]
    [DataRow("copy-saved-command", "Copy")]
    public void SavedCommandGlobalOperationsRequireRendererIdentity(string type, string operation)
    {
        const string Payload = """
            {"requestId":"40000000000000000000000000000001","rendererInstanceId":"50000000000000000000000000000001","expectedRevision":0,"id":"60000000000000000000000000000001","name":"이름","text":"  명령  "}
            """;
        var json = $$"""{"version":2,"type":"{{type}}","payload":{{Payload}}}""";

        Assert.IsTrue(RendererProtocol.TryParse(json, out var ordinary, out _, out var request));
        Assert.IsNull(ordinary);
        Assert.IsNotNull(request);
        Assert.AreEqual(operation, request.Operation.ToString());
        Assert.AreEqual(Guid.Parse("50000000-0000-0000-0000-000000000001"), request.RendererInstanceId);
        if (request.Operation is TerminalSavedCommandOperation.Create or TerminalSavedCommandOperation.Update)
        {
            Assert.AreEqual("  명령  ", request.Text);
        }

        Assert.IsFalse(RendererProtocol.TryParse(json.Replace("rendererInstanceId", "unused", StringComparison.Ordinal),
                                                out _, out _, out _));
        Assert.IsFalse(RendererProtocol.TryParse(json.Replace("40000000000000000000000000000001", new string('0', 32),
                                                             StringComparison.Ordinal), out _, out _, out _));
    }

    [TestMethod]
    public void SavedCommandPasteRejectsInvalidSessionGenerationItemOrRevision()
    {
        const string Json = """
            {"version":2,"type":"paste-saved-command","sessionId":"10000000000000000000000000000001","payload":{"requestId":"40000000000000000000000000000001","rendererInstanceId":"50000000000000000000000000000001","expectedRevision":9007199254740991,"id":"60000000000000000000000000000001","sessionGeneration":3}}
            """;

        Assert.IsTrue(RendererProtocol.TryParse(Json, out _, out _, out var request));
        Assert.IsNotNull(request);
        Assert.AreEqual(TerminalSavedCommandOperation.Paste, request.Operation);
        Assert.AreEqual(new TerminalSessionReference(SessionId.Value, 3), request.Session);
        Assert.AreEqual(9_007_199_254_740_991, request.ExpectedRevision);
        Assert.IsNull(request.Text);
        foreach (var invalid in new[]
                 {
                     Json.Replace("sessionId", "unused", StringComparison.Ordinal),
                     Json.Replace("Generation\":3", "Generation\":0", StringComparison.Ordinal),
                     Json.Replace("60000000000000000000000000000001", new string('0', 32), StringComparison.Ordinal),
                     Json.Replace("9007199254740991", "9007199254740992", StringComparison.Ordinal),
                     Json.Replace("9007199254740991", "-1", StringComparison.Ordinal),
                     Json.Replace("9007199254740991", "0.5", StringComparison.Ordinal),
                 })
        {
            Assert.IsFalse(RendererProtocol.TryParse(invalid, out _, out _, out _));
        }
    }

    [TestMethod]
    public void SavedCommandInputOnlyAcceptsSingleLineOrXtermBracketedSingleLine()
    {
        const string Json = """
            {"version":2,"type":"saved-command-input","sessionId":"10000000000000000000000000000001","payload":{"requestId":"40000000000000000000000000000001","rendererInstanceId":"50000000000000000000000000000001","sessionGeneration":3,"data":"\u001b[200~  명령  \u001b[201~"}}
            """;

        Assert.IsTrue(RendererProtocol.TryParse(Json, out _, out _, out var request));
        Assert.AreEqual("\u001b[200~  명령  \u001b[201~", request?.Text);
        Assert.IsFalse(RendererProtocol.TryParse(Json.Replace("명령", "명령\\r", StringComparison.Ordinal), out _, out _, out _));
        Assert.IsFalse(RendererProtocol.TryParse(Json.Replace("\\u001b[201~", "", StringComparison.Ordinal), out _, out _, out _));
    }

    [TestMethod]
    public void SavedCommandResultOnlyCarriesCommandTextInSuccessfulSnapshot()
    {
        var item = new TerminalSavedCommand(Guid.NewGuid(), "이름", "  명령  ");
        var requestId = Guid.NewGuid();
        var rendererId = Guid.NewGuid();
        var snapshot = new TerminalSavedCommandsSnapshot(12, [item]);
        var result = new TerminalSavedCommandResult(requestId, TerminalSavedCommandStatus.Succeeded, snapshot);
        var json = RendererProtocol.SerializeSavedCommandResult(TerminalSavedCommandOperation.Update, rendererId, result);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.AreEqual(2, root.GetProperty("version").GetInt32());
        Assert.AreEqual("saved-command-operation-result", root.GetProperty("type").GetString());
        Assert.IsFalse(root.TryGetProperty("sessionId", out _));
        var payload = root.GetProperty("payload");
        Assert.AreEqual(requestId.ToString("N"), payload.GetProperty("requestId").GetString());
        Assert.AreEqual(rendererId.ToString("N"), payload.GetProperty("rendererInstanceId").GetString());
        Assert.AreEqual("update", payload.GetProperty("operation").GetString());
        var savedSnapshot = payload.GetProperty("snapshot");
        Assert.AreEqual(12L, savedSnapshot.GetProperty("revision").GetInt64());
        var command = savedSnapshot.GetProperty("commands")[0];
        Assert.AreEqual(item.Id.ToString("N"), command.GetProperty("id").GetString());
        Assert.AreEqual(item.Name, command.GetProperty("name").GetString());
        Assert.AreEqual(item.Text, command.GetProperty("text").GetString());

        var failed = result with { Status = TerminalSavedCommandStatus.RevisionConflict };
        using var failure = JsonDocument.Parse(RendererProtocol.SerializeSavedCommandResult(
            TerminalSavedCommandOperation.Update, rendererId, failed));
        var failurePayload = failure.RootElement.GetProperty("payload");
        Assert.AreEqual("revision-conflict", failurePayload.GetProperty("status").GetString());
        Assert.AreEqual(JsonValueKind.Null, failurePayload.GetProperty("snapshot").ValueKind);
        Assert.IsFalse(RendererProtocol.TryParse(json, out _, out _, out _));
    }

    [TestMethod]
    [DataRow("workspace-sync-begin")]
    [DataRow("workspace-sync-complete")]
    public void SerializeWorkspaceSyncMessagePreservesCompleteSnapshotOrderAndGenerations(string type)
    {
        var registry = new TerminalTabRegistry();
        var first = registry.Add("C:\\Work");
        var second = registry.Add("C:\\Other");
        var snapshot = new TerminalRendererWorkspaceSnapshot(registry.CreateSnapshot(),
                                                             [new TerminalSessionReference(first.SessionId.Value, 3),
                                                              new TerminalSessionReference(second.SessionId.Value, 7)]);

        var json = RendererProtocol.SerializeWorkspaceSyncMessage(type, snapshot);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var payload = root.GetProperty("payload");
        var order = payload.GetProperty("order");

        Assert.AreEqual(2, root.GetProperty("version").GetInt32());
        Assert.AreEqual(type, root.GetProperty("type").GetString());
        Assert.IsFalse(root.TryGetProperty("sessionId", out _));
        Assert.AreEqual(second.SessionId.ToString(), payload.GetProperty("activeSessionId").GetString());
        Assert.AreEqual(2, order.GetArrayLength());
        Assert.AreEqual(first.SessionId.ToString(), order[0].GetProperty("sessionId").GetString());
        Assert.AreEqual(3, order[0].GetProperty("sessionGeneration").GetInt64());
        Assert.AreEqual(second.SessionId.ToString(), order[1].GetProperty("sessionId").GetString());
        Assert.AreEqual(7, order[1].GetProperty("sessionGeneration").GetInt64());
    }

    [TestMethod]
    public void SerializeWorkspaceSyncMessageEmptyWorkspacePreservesEmptyOrderAndNullActiveSession()
    {
        var snapshot = new TerminalRendererWorkspaceSnapshot(new TerminalWorkspaceSnapshot([], null), []);
        var begin = RendererProtocol.SerializeWorkspaceSyncMessage("workspace-sync-begin", snapshot);
        var complete = RendererProtocol.SerializeWorkspaceSyncMessage("workspace-sync-complete", snapshot);
        using var beginDocument = JsonDocument.Parse(begin);
        using var completeDocument = JsonDocument.Parse(complete);
        var payload = completeDocument.RootElement.GetProperty("payload");

        Assert.AreEqual(0, payload.GetProperty("order").GetArrayLength());
        Assert.AreEqual(JsonValueKind.Null, payload.GetProperty("activeSessionId").ValueKind);
        Assert.AreEqual(beginDocument.RootElement.GetProperty("payload").GetRawText(), payload.GetRawText());
    }

    [TestMethod]
    [DataRow("workspace-sync-begin")]
    [DataRow("workspace-sync-complete")]
    public void SerializeWorkspaceSyncMessageRejectsSessionScopeAndRendererDirection(string type)
    {
        Assert.ThrowsExactly<ArgumentException>(() => RendererProtocol.SerializeSessionMessage(type, SessionId, new { }));
        var json = RendererProtocol.SerializeGlobalMessage(type, new { order = Array.Empty<object>(), activeSessionId = (string?)null });

        Assert.IsFalse(RendererProtocol.TryParse(json, out _));
    }

    [TestMethod]
    public void SerializeWorkspaceSyncMessageRejectsUnrelatedType()
    {
        var snapshot = new TerminalRendererWorkspaceSnapshot(new TerminalWorkspaceSnapshot([], null), []);

        Assert.ThrowsExactly<ArgumentException>(() => RendererProtocol.SerializeWorkspaceSyncMessage("initialize", snapshot));
    }

    [TestMethod]
    public void SavedTabDirectoryRequestRequiresRendererSessionAndRequestIdentity()
    {
        const string Valid = """
            {"version":2,"type":"saved-tab-directory-request","sessionId":"10000000000000000000000000000001","payload":{"requestId":"40000000000000000000000000000001","rendererInstanceId":"50000000000000000000000000000001","sessionGeneration":3}}
            """;

        Assert.IsTrue(RendererProtocol.TryParse(Valid, out var message));
        Assert.AreEqual(RendererMessageType.SavedTabDirectoryRequest, message?.Type);
        Assert.AreEqual(SessionId, message?.SessionId);
        Assert.AreEqual(3, message?.SessionGeneration);
        Assert.AreEqual("40000000000000000000000000000001", message?.Data);
        var staleGeneration = Valid.Replace("\"sessionGeneration\":3", "\"sessionGeneration\":0",
                                            StringComparison.Ordinal);
        var invalidRenderer = Valid.Replace("50000000000000000000000000000001", "invalid",
                                            StringComparison.Ordinal);
        Assert.IsFalse(RendererProtocol.TryParse(staleGeneration, out _));
        Assert.IsFalse(RendererProtocol.TryParse(invalidRenderer, out _));
    }

    [TestMethod]
    public void SavedTabDirectoryResultKeepsUnicodePathInSessionEnvelope()
    {
        var json = RendererProtocol.SerializeSessionMessage("saved-tab-directory-result", SessionId,
                                                            new { requestId = "request", sessionGeneration = 3,
                                                                   currentDirectory = "C:\\한글 폴더" });
        using var document = JsonDocument.Parse(json);
        Assert.AreEqual(SessionId.ToString(), document.RootElement.GetProperty("sessionId").GetString());
        Assert.AreEqual("C:\\한글 폴더",
                        document.RootElement.GetProperty("payload").GetProperty("currentDirectory").GetString());
    }

    [TestMethod]
    public void TryParseWithValidResizeReturnsDimensions()
    {
        const string Json = """
            {"version":2,"type":"resize","sessionId":"10000000000000000000000000000001","payload":{"columns":132,"rows":42}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.Resize, message.Type);
        Assert.AreEqual(SessionId, message.SessionId);
        Assert.AreEqual(132, message.Columns);
        Assert.AreEqual(42, message.Rows);
        Assert.AreEqual(0, message.ClientLayoutRevision);
    }

    [TestMethod]
    public void WindowedLayoutRevisionRoundTripsWithRendererResize()
    {
        var command = RendererProtocol.SerializeGlobalMessage("recover-layout", new { clientLayoutRevision = 25 });
        using var document = JsonDocument.Parse(command);
        Assert.AreEqual(25, document.RootElement.GetProperty("payload").GetProperty("clientLayoutRevision").GetInt32());
        const string Reply = """
            {"version":2,"type":"resize","sessionId":"10000000000000000000000000000001","payload":{"columns":132,"rows":42,"clientLayoutRevision":25}}
            """;

        Assert.IsTrue(RendererProtocol.TryParse(Reply, out var message));
        Assert.AreEqual(25, message?.ClientLayoutRevision);
        Assert.IsFalse(RendererProtocol.TryParse(Reply.Replace(":25", ":-1", StringComparison.Ordinal), out _));
        StringAssert.Contains(RendererProtocol.SerializeGlobalMessage("panel-resize-affordance", new { enabled = false }),
                              "\"enabled\":false");
    }

    [TestMethod]
    public void TryParseNewTabCarriesProfileRequestAndExactSessionGeneration()
    {
        const string Json = """
            {"version":2,"type":"new-tab","sessionId":"10000000000000000000000000000001","payload":{"requestId":"40000000000000000000000000000001","sessionGeneration":7,"profileId":"wsl:Ubuntu-24.04"}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.NewTab, message.Type);
        Assert.AreEqual("40000000000000000000000000000001", message.NewTabRequest?.RequestId.ToString());
        Assert.AreEqual(SessionId.Value, message.NewTabRequest?.Session.SessionId);
        Assert.AreEqual(7, message.NewTabRequest?.Session.Generation);
        Assert.AreEqual("wsl:Ubuntu-24.04", message.NewTabRequest?.ProfileId.ToString());
    }

    [TestMethod]
    public void TryParseDuplicateTabCarriesRequestAndExactSourceGeneration()
    {
        const string Json = """
            {"version":2,"type":"duplicate-tab","sessionId":"10000000000000000000000000000001","payload":{"requestId":"40000000000000000000000000000001","sessionGeneration":7}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.DuplicateTab, message.Type);
        Assert.AreEqual("40000000000000000000000000000001",
                        message.TabDuplicateRequest?.RequestId.ToString());
        Assert.AreEqual(SessionId.Value, message.TabDuplicateRequest?.SourceSession.SessionId);
        Assert.AreEqual(7, message.TabDuplicateRequest?.SourceSession.Generation);
    }

    [TestMethod]
    public void TryParseRetryLaunchProfilesAcceptsOnlyGlobalEmptyPayload()
    {
        const string Json = """
            {"version":2,"type":"retry-launch-profiles","payload":{}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.RetryLaunchProfiles, message.Type);
        Assert.IsNull(message.SessionId);
    }

    [TestMethod]
    public void TryParseBeginPanelResizeAcceptsOnlyGlobalEmptyPayload()
    {
        const string Json = """
            {"version":2,"type":"begin-panel-resize","payload":{}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.BeginPanelResize, message.Type);
        Assert.IsNull(message.SessionId);
    }

    [TestMethod]
    public void TryParseBeginPanelResizeWithSessionRejectsMessage()
    {
        const string Json = """
            {"version":2,"type":"begin-panel-resize","sessionId":"10000000000000000000000000000001","payload":{}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    [DataRow("new-tab", "00000000000000000000000000000000", 7, "shell:pwsh")]
    [DataRow("new-tab", "40000000000000000000000000000001", 0, "shell:pwsh")]
    [DataRow("new-tab", "40000000000000000000000000000001", 7, "shell:unknown")]
    [DataRow("duplicate-tab", "00000000000000000000000000000000", 7, "shell:pwsh")]
    [DataRow("duplicate-tab", "40000000000000000000000000000001", 0, "shell:pwsh")]
    public void TryParseTabRequestWithInvalidCorrelationRejectsMessage(string type, string requestId,
                                                                       long sessionGeneration, string profileId)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = 2,
                                                type,
                                                sessionId = SessionId.ToString(),
                                                payload = new { requestId, sessionGeneration, profileId },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    public void TryParseCollapsedHeightChangeCarriesCommitAndRollbackTarget()
    {
        const string Json = """
            {"version":2,"type":"change-collapsed-height","payload":{"requestId":"50000000000000000000000000000001","phase":"commit","requestedHeightDip":360,"lastSavedHeightDip":200}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.ChangeCollapsedHeight, message.Type);
        Assert.AreEqual(TerminalCollapsedHeightChangePhase.Commit,
                        message.CollapsedHeightChangeRequest?.Phase);
        Assert.AreEqual(360, message.CollapsedHeightChangeRequest?.RequestedHeightDip);
        Assert.AreEqual(200, message.CollapsedHeightChangeRequest?.LastSavedHeightDip);
    }

    [TestMethod]
    [DataRow("preview", 95, 200)]
    [DataRow("commit", 721, 200)]
    [DataRow("unknown", 360, 200)]
    public void TryParseCollapsedHeightChangeWithInvalidPayloadRejectsMessage(string phase,
                                                                              double requestedHeightDip,
                                                                              double lastSavedHeightDip)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = 2,
                                                type = "change-collapsed-height",
                                                payload = new
                                                {
                                                    requestId = "50000000000000000000000000000001",
                                                    phase,
                                                    requestedHeightDip,
                                                    lastSavedHeightDip,
                                                },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    public void TryParseRendererReadyCarriesRendererInstanceIdentity()
    {
        const string Json = """
            {"version":2,"type":"ready","payload":{"rendererInstanceId":"20000000000000000000000000000001"}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.Ready, message.Type);
        Assert.AreEqual(Guid.Parse("20000000-0000-0000-0000-000000000001"), message.RendererInstanceId);
    }

    [TestMethod]
    [DataRow(TerminalPanelDisplayMode.Docked, "docked")]
    [DataRow(TerminalPanelDisplayMode.Windowed, "windowed")]
    public void SerializePanelDisplayModeUsesGlobalModeMessage(TerminalPanelDisplayMode mode, string expectedMode)
    {
        using var document = JsonDocument.Parse(RendererProtocol.SerializePanelDisplayMode(mode));
        var envelope = document.RootElement;

        Assert.AreEqual(2, envelope.GetProperty("version").GetInt32());
        Assert.AreEqual("panel-display-mode", envelope.GetProperty("type").GetString());
        Assert.IsFalse(envelope.TryGetProperty("sessionId", out _));
        Assert.AreEqual(expectedMode, envelope.GetProperty("payload").GetProperty("mode").GetString());
    }

    [TestMethod]
    public void TryParseDockPanelCarriesCurrentRendererIdentity()
    {
        const string Json = """
            {"version":2,"type":"dock-panel","payload":{"rendererInstanceId":"20000000000000000000000000000001"}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.DockPanel, message.Type);
        Assert.AreEqual(Guid.Parse("20000000-0000-0000-0000-000000000001"), message.RendererInstanceId);
        Assert.IsNull(message.SessionId);
    }

    [TestMethod]
    [DataRow("{}", "")]
    [DataRow("{\"rendererInstanceId\":\"00000000000000000000000000000000\"}", "")]
    [DataRow("{\"rendererInstanceId\":\"20000000-0000-0000-0000-000000000001\"}", "")]
    [DataRow("{\"rendererInstanceId\":\"20000000000000000000000000000001\"}",
             ",\"sessionId\":\"10000000000000000000000000000001\"")]
    public void TryParseDockPanelRejectsInvalidRendererIdentityOrSessionScope(string payload, string extraEnvelope)
    {
        var json = $$"""{"version":2,"type":"dock-panel","payload":{{payload}}{{extraEnvelope}}}""";

        Assert.IsFalse(RendererProtocol.TryParse(json, out _));
    }

    [TestMethod]
    public void TryParsePathDropCarriesExactRendererAndSessionLifetime()
    {
        const string Json = """
            {"version":2,"type":"drop-paths","sessionId":"10000000000000000000000000000001","payload":{"rendererInstanceId":"20000000000000000000000000000001","sessionGeneration":7}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.DropPaths, message.Type);
        Assert.AreEqual(SessionId, message.SessionId);
        Assert.AreEqual(Guid.Parse("20000000-0000-0000-0000-000000000001"), message.RendererInstanceId);
        Assert.AreEqual(7, message.SessionGeneration);
    }

    [TestMethod]
    public void TryParseUrlOpenCarriesValidatedTargetAndExactLifetime()
    {
        const string Json = """
            {"version":2,"type":"open-url-request","sessionId":"10000000000000000000000000000001","payload":{"rendererInstanceId":"20000000000000000000000000000001","sessionGeneration":7,"activation":"ctrl-click","url":"https://example.com/path?q=one"}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.OpenUrlRequest, message.Type);
        Assert.AreEqual(SessionId, message.SessionId);
        Assert.AreEqual(Guid.Parse("20000000-0000-0000-0000-000000000001"), message.RendererInstanceId);
        Assert.AreEqual(7, message.SessionGeneration);
        Assert.AreEqual("https://example.com/path?q=one", message.UrlOpenTarget?.AbsoluteUri);
    }

    [TestMethod]
    [DataRow("click", "https://example.com")]
    [DataRow("ctrl-click", "file:///C:/Windows/System32/calc.exe")]
    [DataRow("ctrl-click", "starboard://settings")]
    [DataRow("ctrl-click", "https://user@example.com/private")]
    [DataRow("ctrl-click", "not a URL")]
    public void TryParseUrlOpenWithoutExplicitSafeWebActivationRejectsMessage(string activation, string url)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = 2,
                                                type = "open-url-request",
                                                sessionId = SessionId.ToString(),
                                                payload = new
                                                {
                                                    rendererInstanceId = "20000000000000000000000000000001",
                                                    sessionGeneration = 1,
                                                    activation,
                                                    url,
                                                },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    [DataRow("00000000000000000000000000000000", 1)]
    [DataRow("20000000000000000000000000000001", 0)]
    public void TryParsePathDropInvalidLifetimeIdentityRejectsMessage(string rendererInstanceId,
                                                                      long sessionGeneration)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = 2,
                                                type = "drop-paths",
                                                sessionId = SessionId.ToString(),
                                                payload = new { rendererInstanceId, sessionGeneration },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    public void TryParseWithUnknownVersionRejectsMessage()
    {
        const string Json = """
            {"version":1,"type":"ready","payload":{}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    [DataRow('x')]
    [DataRow('\\')]
    [DataRow('\0')]
    [DataRow('한')]
    public void MaximumClipboardPayloadFitsEscapedEnvelopeAndBracketedPaste(char character)
    {
        var data = "\u001b[200~" + new string(character, 1_048_576) + "\u001b[201~";
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = 2,
                                                sessionId = SessionId.ToString(),
                                                type = "input",
                                                payload = new { data },
                                            });

        Assert.IsTrue(RendererProtocol.TryParse(json, out var message));
        Assert.IsNotNull(message);
        Assert.AreEqual(data, message.Data);
    }

    [TestMethod]
    public void SmallEncodedEnvelopeDoesNotBypassDecodedInputLimit()
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = 2,
                                                sessionId = SessionId.ToString(),
                                                type = "input",
                                                payload = new { data = new string('x', 1_048_576 + 13) },
                                            });

        Assert.IsTrue(json.Length < RendererProtocol.MaximumMessageLength);
        Assert.IsFalse(RendererProtocol.TryParse(json, out _));
    }

    [TestMethod]
    public void OutputAcknowledgementIncludesRendererSessionAndBatchIdentity()
    {
        const string json = """
            {"version":2,"type":"output-ack","sessionId":"10000000000000000000000000000001",
             "payload":{"rendererInstanceId":"20000000000000000000000000000001","sessionGeneration":3,"sequence":17}}
            """;

        Assert.IsTrue(RendererProtocol.TryParse(json, out var message));
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.OutputAcknowledged, message.Type);
        Assert.AreEqual(3L, message.SessionGeneration);
        Assert.AreEqual(17L, message.OutputSequence);
        Assert.AreEqual(Guid.ParseExact("20000000000000000000000000000001", "N"), message.RendererInstanceId);
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("-1")]
    [DataRow("1.5")]
    [DataRow("9007199254740992")]
    [DataRow("\"17\"")]
    [DataRow("null")]
    public void OutputAcknowledgementRejectsInvalidSequence(string sequence)
    {
        var json = """
            {"version":2,"type":"output-ack","sessionId":"10000000000000000000000000000001",
             "payload":{"rendererInstanceId":"20000000000000000000000000000001","sessionGeneration":3,"sequence":
            """ + sequence + "}}";

        Assert.IsFalse(RendererProtocol.TryParse(json, out _));
    }

    [TestMethod]
    public void TryParseWithOversizedInputRejectsMessage()
    {
        var data = new string('x', RendererProtocol.MaximumMessageLength + 1);
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = RendererProtocol.CurrentVersion,
                                                sessionId = SessionId.ToString(),
                                                type = "input",
                                                payload = new { data },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    public void TryParseWithNonStringInputRejectsMessageWithoutThrowing()
    {
        const string Json = """
            {"version":2,"type":"input","sessionId":"10000000000000000000000000000001","payload":{"data":42}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    [DataRow("input", "Input")]
    [DataRow("copy", "Copy")]
    public void TryParseDataMessageReturnsTargetSessionAndData(string type, string expectedType)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = 2,
                                                type,
                                                sessionId = SessionId.ToString(),
                                                payload = new { data = "한글 input" },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(expectedType, message.Type.ToString());
        Assert.AreEqual(SessionId, message.SessionId);
        Assert.AreEqual("한글 input", message.Data);
    }

    [TestMethod]
    [DataRow("input", "{\"data\":\"text\"}")]
    [DataRow("resize", "{\"columns\":80,\"rows\":24}")]
    [DataRow("copy", "{\"data\":\"text\"}")]
    [DataRow("paste-request", "{}")]
    [DataRow("drop-paths", "{\"rendererInstanceId\":\"20000000000000000000000000000001\",\"sessionGeneration\":1}")]
    [DataRow("open-url-request", "{\"rendererInstanceId\":\"20000000000000000000000000000001\",\"sessionGeneration\":1,\"activation\":\"ctrl-click\",\"url\":\"https://example.com\"}")]
    [DataRow("select-session", "{}")]
    [DataRow("close-session", "{}")]
    [DataRow("restart-session", "{}")]
    [DataRow("session-error", "{}")]
    public void TryParseSessionMessageWithoutIdentifierRejectsMessage(string type, string payload)
    {
        var json = $"{{\"version\":2,\"type\":\"{type}\",\"payload\":{payload}}}";

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("not-a-guid")]
    [DataRow("00000000000000000000000000000000")]
    [DataRow("10000000-0000-0000-0000-000000000001")]
    public void TryParseSessionMessageWithInvalidIdentifierRejectsMessage(string sessionId)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = 2,
                                                type = "paste-request",
                                                sessionId,
                                                payload = new { },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    public void TryParseGlobalMessageWithSessionIdentifierRejectsMessage()
    {
        const string Json = """
            {"version":2,"type":"ready","sessionId":"10000000000000000000000000000001","payload":{}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    [DataRow("select-session", "SelectSession")]
    [DataRow("paste-request", "PasteRequest")]
    [DataRow("close-session", "CloseSession")]
    [DataRow("restart-session", "RestartSession")]
    [DataRow("session-error", "SessionError")]
    public void TryParseSessionCommandReturnsItsIdentifier(string type, string expectedType)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = 2,
                                                type,
                                                sessionId = SessionId.ToString(),
                                                payload = new { },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(expectedType, message.Type.ToString());
        Assert.AreEqual(SessionId, message.SessionId);
    }

    [TestMethod]
    public void TryParseMessageWithoutPayloadRejectsMessage()
    {
        const string Json = """
            {"version":2,"type":"ready"}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    public void SerializeSessionMessageIncludesProtocolVersionAndIdentifier()
    {
        var json = RendererProtocol.SerializeSessionMessage("output", SessionId, new { data = "hello" });
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.AreEqual(2, root.GetProperty("version").GetInt32());
        Assert.AreEqual("output", root.GetProperty("type").GetString());
        Assert.AreEqual(SessionId.ToString(), root.GetProperty("sessionId").GetString());
        Assert.AreEqual("hello", root.GetProperty("payload").GetProperty("data").GetString());
    }

    [TestMethod]
    public void SerializeGlobalMessageOmitsSessionIdentifier()
    {
        var json = RendererProtocol.SerializeGlobalMessage("initialize", new { });
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.AreEqual(2, root.GetProperty("version").GetInt32());
        Assert.IsFalse(root.TryGetProperty("sessionId", out _));
    }

    [TestMethod]
    public void SerializeAppearanceMessageUsesGlobalScope()
    {
        var json = RendererProtocol.SerializeGlobalMessage("apply-appearance",
                                                           new { fontFamily = "Cascadia Mono", fontSize = 15 });
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.AreEqual("apply-appearance", root.GetProperty("type").GetString());
        Assert.IsFalse(root.TryGetProperty("sessionId", out _));
        Assert.AreEqual("Cascadia Mono", root.GetProperty("payload").GetProperty("fontFamily").GetString());
    }

    [TestMethod]
    public void SerializeLaunchProfileQueryResultKeepsWslIdentityAndFailureDistinct()
    {
        var profiles = new[]
        {
            TerminalLaunchProfile.CreateBuiltIn(TerminalShellKind.Pwsh, "PowerShell 7"),
            TerminalLaunchProfile.CreateWsl("Ubuntu-24.04", "Ubuntu 24.04"),
        };
        var result = new TerminalLaunchProfileQueryResult(TerminalLaunchProfileQueryStatus.WslDiscoveryFailed,
                                                          profiles, "WSL 목록을 불러오지 못했습니다.");

        var json = RendererProtocol.SerializeLaunchProfileQueryResult(result);
        using var document = JsonDocument.Parse(json);
        var payload = document.RootElement.GetProperty("payload");
        var wsl = payload.GetProperty("profiles")[1];

        Assert.AreEqual("launch-profiles-result", document.RootElement.GetProperty("type").GetString());
        Assert.IsFalse(document.RootElement.TryGetProperty("sessionId", out _));
        Assert.AreEqual("wsl-discovery-failed", payload.GetProperty("status").GetString());
        Assert.AreEqual("wsl:Ubuntu-24.04", wsl.GetProperty("profileId").GetString());
        Assert.AreEqual("wsl-distribution", wsl.GetProperty("kind").GetString());
        Assert.AreEqual("Ubuntu-24.04", wsl.GetProperty("wslDistributionName").GetString());
        Assert.AreEqual(JsonValueKind.Null, wsl.GetProperty("shellKind").ValueKind);
    }

    [TestMethod]
    public void SerializeCollapsedHeightChangeResultPreservesRollbackCorrelation()
    {
        var requestId = new TerminalCollapsedHeightChangeRequestId(
            Guid.Parse("50000000-0000-0000-0000-000000000001"));
        var result = new TerminalCollapsedHeightChangeResult(requestId,
                                                             TerminalCollapsedHeightChangeStatus.Reverted, 200,
                                                             "높이를 저장하지 못했습니다.");

        var json = RendererProtocol.SerializeCollapsedHeightChangeResult(result);
        using var document = JsonDocument.Parse(json);
        var payload = document.RootElement.GetProperty("payload");

        Assert.AreEqual("collapsed-height-change-result", document.RootElement.GetProperty("type").GetString());
        Assert.AreEqual("50000000000000000000000000000001", payload.GetProperty("requestId").GetString());
        Assert.AreEqual("reverted", payload.GetProperty("status").GetString());
        Assert.AreEqual(200, payload.GetProperty("appliedHeightDip").GetDouble());
        Assert.AreEqual("높이를 저장하지 못했습니다.", payload.GetProperty("failureMessage").GetString());
    }

    [TestMethod]
    [DataRow("rename-session", "name", "서버", "RenameSession")]
    [DataRow("move-session", "direction", "left", "MoveSession")]
    [DataRow("set-starting-directory", "startingDirectory", "C:\\Work\\Server", "SetStartingDirectory")]
    public void TryParseWorkspaceTabCommandReturnsSessionScopedPayload(string type, string propertyName, string value,
                                                                       string expectedType)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = RendererProtocol.CurrentVersion,
                                                type,
                                                sessionId = SessionId.ToString(),
                                                payload = new Dictionary<string, string> { [propertyName] = value },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(expectedType, message.Type.ToString());
        Assert.AreEqual(SessionId, message.SessionId);
        Assert.AreEqual(value, message.Data);
    }

    [TestMethod]
    public void SerializeWorkspaceSaveStatusUsesGlobalScope()
    {
        var json = RendererProtocol.SerializeGlobalMessage("workspace-save-status",
                                                           new { state = "failed", message = "구성을 저장하지 못했습니다." });
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.AreEqual("workspace-save-status", root.GetProperty("type").GetString());
        Assert.IsFalse(root.TryGetProperty("sessionId", out _));
        Assert.AreEqual("failed", root.GetProperty("payload").GetProperty("state").GetString());
    }

    [TestMethod]
    public void SerializeSessionMessageWithEmptyIdentifierThrows()
    {
        Assert.ThrowsExactly<ArgumentException>(() => RendererProtocol.SerializeSessionMessage("output", default, new { data = "hello" }));
    }

    [TestMethod]
    public void SerializeGlobalMessageWithSessionTargetTypeThrows()
    {
        Assert.ThrowsExactly<ArgumentException>(() => RendererProtocol.SerializeGlobalMessage("output", new { data = "hello" }));
    }

    [TestMethod]
    public void SerializeSessionMessageWithGlobalTypeThrows()
    {
        Assert.ThrowsExactly<ArgumentException>(() => RendererProtocol.SerializeSessionMessage("initialize", SessionId, new { }));
        Assert.ThrowsExactly<ArgumentException>(() => RendererProtocol.SerializeSessionMessage("apply-appearance", SessionId, new { }));
    }

    [TestMethod]
    [DataRow("confirmed", TerminalConfirmationResult.Confirmed)]
    [DataRow("cancelled", TerminalConfirmationResult.Cancelled)]
    public void TryParseConfirmationResponseReturnsCorrelationAndResult(
        string result, TerminalConfirmationResult expectedResult)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = RendererProtocol.CurrentVersion,
                                                type = "confirmation-response",
                                                sessionId = SessionId.ToString(),
                                                payload = new
                                                {
                                                    requestId = "20000000000000000000000000000001",
                                                    sessionGeneration = 7,
                                                    result,
                                                },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.ConfirmationResponse, message.Type);
        Assert.AreEqual(SessionId, message.SessionId);
        Assert.IsNotNull(message.ConfirmationResponse);
        Assert.AreEqual(new TerminalConfirmationRequestId(
                            Guid.Parse("20000000-0000-0000-0000-000000000001")),
                        message.ConfirmationResponse.Token.RequestId);
        Assert.AreEqual(SessionId.Value, message.ConfirmationResponse.Token.Session.SessionId);
        Assert.AreEqual(7L, message.ConfirmationResponse.Token.Session.Generation);
        Assert.AreEqual(expectedResult, message.ConfirmationResponse.Result);
    }

    [TestMethod]
    [DataRow("00000000000000000000000000000000", 1, "confirmed")]
    [DataRow("not-a-request", 1, "confirmed")]
    [DataRow("20000000000000000000000000000001", 0, "confirmed")]
    [DataRow("20000000000000000000000000000001", 1, "dismissed")]
    public void TryParseConfirmationResponseWithInvalidCorrelationRejectsMessage(string requestId,
                                                                                 long sessionGeneration,
                                                                                 string result)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = RendererProtocol.CurrentVersion,
                                                type = "confirmation-response",
                                                sessionId = SessionId.ToString(),
                                                payload = new { requestId, sessionGeneration, result },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    [DataRow("confirmation-request")]
    [DataRow("confirmation-cancel")]
    [DataRow("path-drop-result")]
    [DataRow("url-open-result")]
    [DataRow("new-output-state")]
    public void SerializeSafetyStateMessageUsesSessionScope(string type)
    {
        var json = RendererProtocol.SerializeSessionMessage(type, SessionId, new { sessionGeneration = 2 });
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.AreEqual(type, root.GetProperty("type").GetString());
        Assert.AreEqual(SessionId.ToString(), root.GetProperty("sessionId").GetString());
        Assert.AreEqual(2, root.GetProperty("payload").GetProperty("sessionGeneration").GetInt32());
    }

    [TestMethod]
    public void TryParseCreateSavedTabFixtureReturnsValidatedGlobalRequest()
    {
        const string Json = """
            {"version":2,"type":"create-saved-tab","payload":{"requestId":"40000000000000000000000000000001","name":"서버","startingDirectory":"C:\\Work\\Server","shellKind":"pwsh"}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.CreateSavedTab, message.Type);
        Assert.IsNull(message.SessionId);
        Assert.IsNotNull(message.SavedTabCreateRequest);
        Assert.AreEqual("40000000000000000000000000000001", message.SavedTabCreateRequest.RequestId.ToString());
        Assert.AreEqual("서버", message.SavedTabCreateRequest.Name);
        Assert.AreEqual("C:\\Work\\Server", message.SavedTabCreateRequest.StartingDirectory);
        Assert.AreEqual(TerminalShellKind.Pwsh, message.SavedTabCreateRequest.ShellKind);
    }

    [TestMethod]
    public void TryParseUpdateSavedTabFixtureReturnsStableIdentity()
    {
        const string Json = """
            {"version":2,"type":"update-saved-tab","payload":{"requestId":"40000000000000000000000000000001","savedTabId":"30000000000000000000000000000001","name":"웹","startingDirectory":"D:\\Work\\Web","shellKind":"cmd"}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.UpdateSavedTab, message.Type);
        Assert.IsNotNull(message.SavedTabUpdateRequest);
        Assert.AreEqual("30000000000000000000000000000001",
                        message.SavedTabUpdateRequest.SavedTab.SavedTabId.ToString());
        Assert.AreEqual("웹", message.SavedTabUpdateRequest.SavedTab.Name);
        Assert.AreEqual(TerminalShellKind.Cmd, message.SavedTabUpdateRequest.SavedTab.ShellKind);
    }

    [TestMethod]
    [DataRow("delete-saved-tab", "DeleteSavedTab")]
    [DataRow("launch-saved-tab", "LaunchSavedTab")]
    public void TryParseSavedTabTargetFixtureReturnsCorrelatedGlobalRequest(string type, string expectedType)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = RendererProtocol.CurrentVersion,
                                                type,
                                                payload = new
                                                {
                                                    requestId = "40000000000000000000000000000001",
                                                    savedTabId = "30000000000000000000000000000001",
                                                },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(expectedType, message.Type.ToString());
        Assert.IsNull(message.SessionId);
        var requestId = message.SavedTabDeleteRequest?.RequestId ?? message.SavedTabLaunchRequest?.RequestId;
        var savedTabId = message.SavedTabDeleteRequest?.SavedTabId ?? message.SavedTabLaunchRequest?.SavedTabId;
        Assert.AreEqual("40000000000000000000000000000001", requestId?.ToString());
        Assert.AreEqual("30000000000000000000000000000001", savedTabId?.ToString());
    }

    [TestMethod]
    public void TryParseCancelSavedTabLaunchFixtureCarriesOnlyPendingRequestIdentity()
    {
        const string Json = """
            {"version":2,"type":"cancel-saved-tab-launch","payload":{"requestId":"40000000000000000000000000000001"}}
            """;

        var parsed = RendererProtocol.TryParse(Json, out var message);

        Assert.IsTrue(parsed);
        Assert.IsNotNull(message);
        Assert.AreEqual(RendererMessageType.CancelSavedTabLaunch, message.Type);
        Assert.IsNotNull(message.SavedTabLaunchCancellation);
        Assert.AreEqual("40000000000000000000000000000001",
                        message.SavedTabLaunchCancellation.RequestId.ToString());
    }

    [TestMethod]
    [DataRow("create-saved-tab")]
    [DataRow("update-saved-tab")]
    [DataRow("delete-saved-tab")]
    [DataRow("launch-saved-tab")]
    [DataRow("cancel-saved-tab-launch")]
    public void TryParseSavedTabCommandWithSessionIdentifierRejectsMessage(string type)
    {
        var json = JsonSerializer.Serialize(new
                                            {
                                                version = RendererProtocol.CurrentVersion,
                                                type,
                                                sessionId = SessionId.ToString(),
                                                payload = new
                                                {
                                                    requestId = "40000000000000000000000000000001",
                                                    savedTabId = "30000000000000000000000000000001",
                                                    name = "서버",
                                                    startingDirectory = "C:\\Work",
                                                    shellKind = "automatic",
                                                },
                                            });

        var parsed = RendererProtocol.TryParse(json, out var message);

        Assert.IsFalse(parsed);
        Assert.IsNull(message);
    }

    [TestMethod]
    [DataRow("saved-tabs-snapshot")]
    [DataRow("saved-tab-operation-result")]
    [DataRow("saved-tab-launch-result")]
    public void SerializeSavedTabHostFixtureUsesGlobalScope(string type)
    {
        var json = RendererProtocol.SerializeGlobalMessage(type,
                                                           new
                                                           {
                                                               requestId = "40000000000000000000000000000001",
                                                               maximumSavedTabs = 20,
                                                               maximumRunningTabs = 8,
                                                           });
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.AreEqual(RendererProtocol.CurrentVersion, root.GetProperty("version").GetInt32());
        Assert.AreEqual(type, root.GetProperty("type").GetString());
        Assert.IsFalse(root.TryGetProperty("sessionId", out _));
        Assert.AreEqual(20, root.GetProperty("payload").GetProperty("maximumSavedTabs").GetInt32());
        Assert.AreEqual(8, root.GetProperty("payload").GetProperty("maximumRunningTabs").GetInt32());
    }

    [TestMethod]
    public void SerializeSavedTabsSnapshotFixtureUsesStableNamesAndStringIdentifiers()
    {
        var savedTab = new TerminalSavedTab(
            new TerminalSavedTabId(Guid.Parse("30000000-0000-0000-0000-000000000001")),
            "서버", "C:\\Work\\Server", TerminalShellKind.PowerShell);
        var snapshot = new TerminalSavedTabsSnapshot(TerminalSavedTabsContract.CurrentSchemaVersion, [savedTab]);

        var json = RendererProtocol.SerializeSavedTabsSnapshot(snapshot, runningTabCount: 3);
        using var document = JsonDocument.Parse(json);
        var payload = document.RootElement.GetProperty("payload");
        var tab = payload.GetProperty("tabs")[0];

        Assert.AreEqual(1, payload.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual(20, payload.GetProperty("maximumSavedTabs").GetInt32());
        Assert.AreEqual(3, payload.GetProperty("runningTabCount").GetInt32());
        Assert.AreEqual(8, payload.GetProperty("maximumRunningTabs").GetInt32());
        Assert.AreEqual("30000000000000000000000000000001", tab.GetProperty("savedTabId").GetString());
        Assert.AreEqual("서버", tab.GetProperty("name").GetString());
        Assert.AreEqual("C:\\Work\\Server", tab.GetProperty("startingDirectory").GetString());
        Assert.AreEqual("powershell", tab.GetProperty("shellKind").GetString());
    }

    [TestMethod]
    public void SerializeSavedTabLaunchResultFixturePreservesCorrelationAndRuntimeLimit()
    {
        var requestId = new TerminalSavedTabRequestId(
            Guid.Parse("40000000-0000-0000-0000-000000000001"));
        var savedTabId = new TerminalSavedTabId(
            Guid.Parse("30000000-0000-0000-0000-000000000001"));
        var session = new TerminalSessionReference(SessionId.Value, 4);
        var result = new TerminalSavedTabLaunchResult(requestId, savedTabId,
                                                      TerminalSavedTabLaunchStatus.Started, session, null);

        var json = RendererProtocol.SerializeSavedTabLaunchResult(result, runningTabCount: 8);
        using var document = JsonDocument.Parse(json);
        var payload = document.RootElement.GetProperty("payload");

        Assert.AreEqual("saved-tab-launch-result", document.RootElement.GetProperty("type").GetString());
        Assert.AreEqual("40000000000000000000000000000001", payload.GetProperty("requestId").GetString());
        Assert.AreEqual("30000000000000000000000000000001", payload.GetProperty("savedTabId").GetString());
        Assert.AreEqual("started", payload.GetProperty("status").GetString());
        Assert.AreEqual(SessionId.ToString(), payload.GetProperty("sessionId").GetString());
        Assert.AreEqual(4, payload.GetProperty("sessionGeneration").GetInt64());
        Assert.AreEqual(8, payload.GetProperty("runningTabCount").GetInt32());
        Assert.AreEqual(8, payload.GetProperty("maximumRunningTabs").GetInt32());
    }

    [TestMethod]
    public void SerializeSavedTabOperationResultFixtureUsesKebabCaseStatus()
    {
        var requestId = new TerminalSavedTabRequestId(
            Guid.Parse("40000000-0000-0000-0000-000000000001"));
        var result = new TerminalSavedTabOperationResult(requestId, TerminalSavedTabOperation.Create,
                                                         TerminalSavedTabOperationStatus.SavedTabLimitReached,
                                                         null, "저장 한도에 도달했습니다.");

        var json = RendererProtocol.SerializeSavedTabOperationResult(result, runningTabCount: 2);
        using var document = JsonDocument.Parse(json);
        var payload = document.RootElement.GetProperty("payload");

        Assert.AreEqual("create", payload.GetProperty("operation").GetString());
        Assert.AreEqual("saved-tab-limit-reached", payload.GetProperty("status").GetString());
        Assert.AreEqual(JsonValueKind.Null, payload.GetProperty("snapshot").ValueKind);
        Assert.AreEqual("저장 한도에 도달했습니다.", payload.GetProperty("failureMessage").GetString());
    }
}
