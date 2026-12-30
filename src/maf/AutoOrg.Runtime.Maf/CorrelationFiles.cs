using AutoOrg.Core;
using AutoOrg.Runtime;

namespace AutoOrg.Runtime.Maf;

/// <summary>
/// The organization's file store plus the files each correlation has seen. Agents can only pass on files that an
/// inbound message, a tool result or <c>create_file</c> made available in their correlation.
/// </summary>
internal sealed class CorrelationFiles(IFileStore store, string scope, bool requireKnownFiles)
{
    private const int MaxTrackedCorrelations = 4096;
    private readonly object _gate = new();
    private readonly Dictionary<string, (LinkedListNode<string> Node, Dictionary<string, OrgFile> Files)> _files = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();

    public IFileStore Store { get; } = store;
    public string Scope { get; set; } = scope;

    public void Register(string correlationId, IEnumerable<OrgFile> files)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(correlationId, out var entry))
            {
                if (_files.Count >= MaxTrackedCorrelations && _order.Last is { } oldest)
                {
                    _files.Remove(oldest.Value);
                    _order.RemoveLast();
                }
                var node = _order.AddFirst(correlationId);
                entry = (node, new Dictionary<string, OrgFile>(StringComparer.Ordinal));
                _files[correlationId] = entry;
            }
            else
            {
                _order.Remove(entry.Node);
                _order.AddFirst(entry.Node);
            }
            foreach (var file in files)
                entry.Files[file.Id] = file;
        }
    }

    private Dictionary<string, OrgFile>? Snapshot(string correlationId)
    {
        lock (_gate)
        {
            return _files.TryGetValue(correlationId, out var entry)
                ? new Dictionary<string, OrgFile>(entry.Files, StringComparer.Ordinal)
                : null;
        }
    }

    public void RegisterEnvelope(OrgEnvelope env, IReadOnlyDictionary<string, MsgDecl> messages)
    {
        if (!messages.TryGetValue(env.MsgType, out var decl) || !OrgFile.HasFileFields(decl)) return;
        var extracted = OrgFile.ExtractFiles(env.Payload, decl.Fields);
        if (extracted.Count > 0)
            Register(env.CorrelationId, extracted.Select(x => x.File));
    }

    public void RegisterReturned(string correlationId, string returnType, object? value)
    {
        if (value is null) return;
        if (OrgFile.IsFileType(returnType) && OrgFile.TryFromObject(value, out var single, out _) && single is not null)
        {
            Register(correlationId, [single]);
        }
        else if (OrgFile.IsFileListType(returnType) && value is System.Collections.IEnumerable seq and not string)
        {
            var found = new List<OrgFile>();
            foreach (var item in seq)
                if (OrgFile.TryFromObject(item, out var f, out _) && f is not null) found.Add(f);
            if (found.Count > 0) Register(correlationId, found);
        }
    }

    /// <summary>Resolves a model-supplied file argument, or explains why it was rejected.</summary>
    public (object? Value, string? Error) ResolveArgument(string corrId, string fieldName, string typeName, object? rawVal)
    {
        if (rawVal is null)
        {
            if (OrgFile.IsOptionalType(typeName)) return (null, null);
            return (null, $"Rejected: field '{fieldName}' ({typeName}) is required.");
        }

        var allowed = Snapshot(corrId);

        (Dictionary<string, object?>? Dict, string? Err) ResolveOne(object? item)
        {
            if (item is string fileId)
            {
                var trimmed = fileId.Trim();
                if (allowed is not null && allowed.TryGetValue(trimmed, out var known))
                    return (known.ToDictionary(), null);
                return (null, $"Rejected: file '{trimmed}' is not available in correlation '{corrId}'. Pass a file id from the inbound message, a tool result, or create_file.");
            }
            if (OrgFile.TryFromObject(item, out var parsed, out var parseErr) && parsed is not null)
            {
                if (requireKnownFiles)
                {
                    if (allowed is null || !allowed.TryGetValue(parsed.Id, out var known))
                        return (null, $"Rejected: file '{parsed.Id}' is not available in correlation '{corrId}'. Pass a file id from the inbound message, a tool result, or create_file.");
                    return (known.ToDictionary(), null);
                }
                return (parsed.ToDictionary(), null);
            }
            return (null, $"Rejected: field '{fieldName}' must be a valid File id or File descriptor ({parseErr}).");
        }

        if (OrgFile.IsFileType(typeName))
        {
            var (dict, err) = ResolveOne(rawVal);
            return (dict, err);
        }

        if (OrgFile.IsFileListType(typeName))
        {
            if (rawVal is string singleId)
            {
                var (dict, err) = ResolveOne(singleId);
                return err is not null ? (null, err) : (new List<object?> { dict }, null);
            }
            if (rawVal is not System.Collections.IEnumerable seq)
                return (null, $"Rejected: field '{fieldName}' ({typeName}) must be an array of file ids.");
            var list = new List<object?>();
            foreach (var item in seq)
            {
                var (dict, err) = ResolveOne(item);
                if (err is not null) return (null, err);
                list.Add(dict);
            }
            return (list, null);
        }

        return (rawVal, null);
    }
}
