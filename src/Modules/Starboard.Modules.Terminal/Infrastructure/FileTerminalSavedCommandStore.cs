using System.IO;
using System.Security;
using System.Text.Json;
using Starboard.Modules.Terminal.Application;
using Starboard.Modules.Terminal.Contracts;

namespace Starboard.Modules.Terminal.Infrastructure;

internal sealed class FileTerminalSavedCommandStore : ITerminalSavedCommandStore, IDisposable
{
    internal const int MaximumFileSizeBytes = 768 * 1024;

    private static readonly JsonSerializerOptions _serializerOptions = new() { WriteIndented = true };
    private static readonly JsonDocumentOptions _documentOptions = new() { MaxDepth = 8 };
    private static readonly string[] _snapshotProperties = ["schemaVersion", "revision", "items"];
    private static readonly string[] _itemProperties = ["id", "name", "text"];

    private readonly string _path;
    private readonly string _temporaryPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal FileTerminalSavedCommandStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _temporaryPath = _path + ".tmp";
    }

    internal static string GetDefaultPath()
    {
        var localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localApplicationData, "Starboard", "saved-commands.json");
    }

    public async Task<TerminalSavedCommandStoreResult> LoadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TerminalSavedCommandStoreResult> MutateAsync(
        long? expectedRevision, Func<List<TerminalSavedCommand>, TerminalSavedCommandStatus> mutate,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (current.Snapshot is not { } snapshot)
            {
                return current;
            }

            if (expectedRevision.HasValue == true && expectedRevision.Value != snapshot.Revision)
            {
                return new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.RevisionConflict, snapshot);
            }

            if (snapshot.Revision == TerminalSavedCommandsContract.MaximumRevision)
            {
                return new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.RevisionLimitReached, snapshot);
            }

            var items = snapshot.Items.ToList();
            var status = mutate(items);
            if (status != TerminalSavedCommandStatus.Succeeded)
            {
                return new TerminalSavedCommandStoreResult(status, snapshot);
            }

            var next = new TerminalSavedCommandsSnapshot(snapshot.Revision + 1, items);
            try
            {
                await WriteAsync(next, cancellationToken).ConfigureAwait(false);
                return new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.Succeeded, next);
            }
            catch (Exception exception) when (IsStorageException(exception) == true)
            {
                return new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.StorageUnavailable, snapshot);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
    }

    private async Task<TerminalSavedCommandStoreResult> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                                    bufferSize: 4096,
                                                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = stream.Length;
            if (length > MaximumFileSizeBytes)
            {
                return new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.InvalidFile, null);
            }

            var bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            return Parse(bytes);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.Succeeded,
                                                       new TerminalSavedCommandsSnapshot(0, []));
        }
        catch (Exception exception) when (IsStorageException(exception) == true)
        {
            return new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.StorageUnavailable, null);
        }
    }

    private async Task WriteAsync(TerminalSavedCommandsSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new
        {
            schemaVersion = TerminalSavedCommandsContract.CurrentSchemaVersion,
            revision = snapshot.Revision,
            items = snapshot.Items.Select(item => new { id = item.Id.ToString("N"), name = item.Name, text = item.Text }),
        };

        var directory = Path.GetDirectoryName(_path)
            ?? throw new InvalidOperationException("The saved terminal commands path has no parent directory.");
        Directory.CreateDirectory(directory);
        var committed = false;
        try
        {
            await using (var stream = new FileStream(_temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None,
                                                     bufferSize: 4096,
                                                     FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, payload, _serializerOptions, cancellationToken)
                                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(_path) == true)
            {
                File.Replace(_temporaryPath, _path, null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(_temporaryPath, _path);
            }

            committed = true;
        }
        finally
        {
            if (committed == false && File.Exists(_temporaryPath) == true)
            {
                File.Delete(_temporaryPath);
            }
        }
    }

    private static TerminalSavedCommandStoreResult Parse(byte[] bytes)
    {
        var invalid = new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.InvalidFile, null);
        try
        {
            using var document = JsonDocument.Parse(bytes, _documentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("schemaVersion", out var versionElement) == false ||
                versionElement.ValueKind != JsonValueKind.Number)
            {
                return invalid;
            }

            var hasVersion = versionElement.TryGetInt32(out var version);
            if (version > TerminalSavedCommandsContract.CurrentSchemaVersion ||
                (hasVersion == false && versionElement.GetRawText().All(char.IsAsciiDigit) == true))
            {
                return new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.FutureSchema, null);
            }

            if (hasVersion == false || version != TerminalSavedCommandsContract.CurrentSchemaVersion ||
                HasExactlyProperties(root, _snapshotProperties) == false)
            {
                return invalid;
            }

            var revisionElement = root.GetProperty("revision");
            var itemsElement = root.GetProperty("items");
            if (revisionElement.ValueKind != JsonValueKind.Number || revisionElement.TryGetInt64(out var revision) == false ||
                revision < 0 || revision > TerminalSavedCommandsContract.MaximumRevision ||
                itemsElement.ValueKind != JsonValueKind.Array ||
                itemsElement.GetArrayLength() > TerminalSavedCommandsContract.MaximumItems)
            {
                return invalid;
            }

            var identifiers = new HashSet<Guid>();
            var items = new List<TerminalSavedCommand>(itemsElement.GetArrayLength());
            foreach (var element in itemsElement.EnumerateArray())
            {
                if (HasExactlyProperties(element, _itemProperties) == false ||
                    TryReadString(element, "id", out var idText) == false ||
                    Guid.TryParseExact(idText, "N", out var id) == false || id == Guid.Empty || identifiers.Add(id) == false ||
                    TryReadString(element, "name", out var name) == false ||
                    TryReadString(element, "text", out var text) == false ||
                    TerminalSavedCommandValidator.Validate(name, text, out var normalizedName) !=
                    TerminalSavedCommandStatus.Succeeded || name != normalizedName)
                {
                    return invalid;
                }

                items.Add(new TerminalSavedCommand(id, normalizedName, text!));
            }

            return new TerminalSavedCommandStoreResult(TerminalSavedCommandStatus.Succeeded,
                                                       new TerminalSavedCommandsSnapshot(revision, items));
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return invalid;
        }
    }

    private static bool HasExactlyProperties(JsonElement element, string[] properties)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var remaining = new HashSet<string>(properties, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (remaining.Remove(property.Name) == false)
            {
                return false;
            }
        }

        return remaining.Count == 0;
    }

    private static bool TryReadString(JsonElement element, string name, out string? value)
    {
        var property = element.GetProperty(name);
        value = property.ValueKind == JsonValueKind.String ? property.GetString() : null;
        return value is not null;
    }

    private static bool IsStorageException(Exception exception)
    {
        return exception is IOException or UnauthorizedAccessException or SecurityException;
    }
}
