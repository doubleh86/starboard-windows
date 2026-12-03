using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Starboard.Modules.Terminal.Application;
using Starboard.Modules.Terminal.Contracts;
using Starboard.Modules.Terminal.Domain;
using Starboard.SharedKernel.Diagnostics;

namespace Starboard.Modules.Terminal.Presentation;

internal partial class TerminalView
{
    private readonly TerminalSavedCommandDispatch savedCommandDispatch;
    private readonly List<Task> savedCommandTasks = [];
    private long savedCommandSafetyEpoch;

    private void HandleSavedCommand(TerminalSavedCommandRendererRequest request, CoreWebView2 source)
    {
        var token = rendererOperationCancellation.Token;
        var generation = rendererGeneration;
        if (CanRespond() == false)
        {
            return;
        }

        var workspaceEpoch = Interlocked.Read(ref clipboardRequestEpoch);
        var safetyEpoch = savedCommandSafetyEpoch;
        savedCommandTasks.RemoveAll(task => task.IsCompletedSuccessfully);
        savedCommandTasks.Add(request.Operation == TerminalSavedCommandOperation.Input
            ? WriteSavedCommandAsync(request, token)
            : savedCommandDispatch.ExecuteAsync(request, CanRespond, CanPaste, TryCopySavedCommand, Respond, SendPaste, token));

        bool CanRespond()
        {
            return CanApplyRendererCallback(generation, request.RendererInstanceId, token) == true &&
                   ReferenceEquals(source, renderer.CoreWebView2) == true;
        }

        bool CanPaste()
        {
            return request.Session is { } session && pendingSafetyConfirmation is null &&
                   savedCommandSafetyEpoch == safetyEpoch && Interlocked.Read(ref clipboardRequestEpoch) == workspaceEpoch &&
                   rendererSessionGenerations.GetValueOrDefault(new TerminalSessionId(session.SessionId)) == session.Generation &&
                   sessionCoordinator.CanPasteSavedCommand(session) == true;
        }

        void Respond(TerminalSavedCommandResult result)
        {
            PostRendererMessage(RendererProtocol.SerializeSavedCommandResult(request.Operation, request.RendererInstanceId, result));
        }

        void SendPaste(string text)
        {
            if (request.Session is { } session)
            {
                SendSessionMessage("paste", new TerminalSessionId(session.SessionId),
                                   new
                                   {
                                       data = text,
                                       requestId = request.RequestId.ToString("N"),
                                       rendererInstanceId = request.RendererInstanceId.ToString("N"),
                                       sessionGeneration = session.Generation,
                                   });
            }
        }
    }

    private bool TryCopySavedCommand(string text)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (ExternalException)
        {
            diagnosticLog.Write(DiagnosticLevel.Warning, "Terminal", "SavedCommandCopy", "Clipboard access unavailable.");
            return false;
        }
    }

    private async Task WriteSavedCommandAsync(TerminalSavedCommandRendererRequest request, CancellationToken cancellationToken)
    {
        if (request.Session is not { } session || request.Text is not { } text ||
            savedCommandDispatch.TryConsumePaste(request) == false)
        {
            return;
        }

        try
        {
            await sessionCoordinator.WriteSavedCommandAsync(session, text, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested == false)
            {
                diagnosticLog.Write(DiagnosticLevel.Warning, "Terminal", "SavedCommandPaste", "Terminal input could not be delivered.");
            }
        }
    }
}
