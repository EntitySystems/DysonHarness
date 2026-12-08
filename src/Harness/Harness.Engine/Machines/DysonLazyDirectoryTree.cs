namespace DysonHarness;

/// <summary>One folder or file row of a <see cref="DysonLazyDirectoryTree"/>.</summary>
public sealed class DysonLazyDirectoryNode
{
    internal DysonLazyDirectoryNode(string name, string relativePath, bool isDirectory)
    {
        Name = name;
        RelativePath = relativePath;
        IsDirectory = isDirectory;
    }

    public string Name { get; }

    /// <summary>"" for the work root.</summary>
    public string RelativePath { get; }

    public bool IsDirectory { get; }

    public long? Size { get; internal set; }

    public DateTime? ModifiedUtc { get; internal set; }

    public bool Expanded { get; internal set; }

    /// <summary>Null until the folder was loaded once; then the listing's order (folders first as the host returns them).</summary>
    public IReadOnlyList<DysonLazyDirectoryNode>? Children { get; internal set; }

    /// <summary>The listing hit the host's entry cap.</summary>
    public bool Truncated { get; internal set; }

    /// <summary>The last load of this folder failed with this message; cleared by the next successful load.</summary>
    public string? Error { get; internal set; }
}

/// <summary>
/// Expanded and cached folders of one work directory over a <see cref="IDysonWorkDirectoryBrowser"/>. One folder per call,
/// nothing watches the host: refresh reloads a folder (children that survive keep their own cached subtree).
/// Not thread-safe; the owning component serialises calls (circuit).
/// </summary>
public sealed class DysonLazyDirectoryTree(IDysonWorkDirectoryBrowser browser, Guid workDirectoryId)
{
    private readonly Dictionary<string, DysonLazyDirectoryNode> _byPath = new(StringComparer.Ordinal)
    {
        [""] = new DysonLazyDirectoryNode("", "", isDirectory: true),
    };

    public DysonLazyDirectoryNode Root => _byPath[""];

    public Guid WorkDirectoryId { get; } = workDirectoryId;

    /// <summary>The cached node, or null when its folder was never listed.</summary>
    public DysonLazyDirectoryNode? Find(string relativePath) =>
        _byPath.TryGetValue(relativePath ?? "", out var node) ? node : null;

    /// <summary>Marks the folder expanded and loads it once; later calls reuse the cache (use <see cref="RefreshAsync"/> to reload).</summary>
    public async Task<VoidResult<string>> ExpandAsync(string relativePath, CancellationToken ct = default)
    {
        if (Find(relativePath) is not { IsDirectory: true } node)
            return VoidResult<string>.AsError("Unknown folder.");
        if (node.Children is not null)
        {
            node.Expanded = true;
            return VoidResult<string>.Success;
        }

        return await LoadAsync(node, ct).ConfigureAwait(false);
    }

    /// <summary>Hides the children; the cache stays.</summary>
    public VoidResult<string> Collapse(string relativePath)
    {
        if (Find(relativePath) is not { IsDirectory: true } node)
            return VoidResult<string>.AsError("Unknown folder.");
        node.Expanded = false;
        return VoidResult<string>.Success;
    }

    /// <summary>Reloads one folder from the host and expands it.</summary>
    public async Task<VoidResult<string>> RefreshAsync(string relativePath, CancellationToken ct = default) =>
        Find(relativePath) is { IsDirectory: true } node
            ? await LoadAsync(node, ct).ConfigureAwait(false)
            : VoidResult<string>.AsError("Unknown folder.");

    private async Task<VoidResult<string>> LoadAsync(DysonLazyDirectoryNode node, CancellationToken ct)
    {
        var listed = await browser.ListAsync(WorkDirectoryId, node.RelativePath, ct).ConfigureAwait(false);
        if (listed.IsError)
        {
            // Keep any earlier children so a failed refresh does not blank the folder.
            node.Error = listed.Error;
            node.Expanded = false;
            return VoidResult<string>.AsError(listed.Error);
        }

        var old = (node.Children ?? []).ToDictionary(c => c.RelativePath, StringComparer.Ordinal);
        var children = new List<DysonLazyDirectoryNode>(listed.Value.Entries.Count);
        foreach (var entry in listed.Value.Entries)
        {
            if (old.Remove(entry.RelativePath, out var kept) && kept.IsDirectory == entry.IsDirectory)
            {
                kept.Size = entry.Size;
                kept.ModifiedUtc = entry.ModifiedUtc;
                children.Add(kept);
                continue;
            }

            var created = new DysonLazyDirectoryNode(entry.Name, entry.RelativePath, entry.IsDirectory)
            {
                Size = entry.Size,
                ModifiedUtc = entry.ModifiedUtc,
            };
            if (old.Remove(entry.RelativePath, out var replaced))
                Forget(replaced);
            _byPath[entry.RelativePath] = created;
            children.Add(created);
        }

        foreach (var gone in old.Values)
            Forget(gone);

        node.Children = children;
        node.Truncated = listed.Value.Truncated;
        node.Error = null;
        node.Expanded = true;
        return VoidResult<string>.Success;
    }

    private void Forget(DysonLazyDirectoryNode node)
    {
        _byPath.Remove(node.RelativePath);
        if (node.Children is null)
            return;
        foreach (var child in node.Children)
            Forget(child);
    }
}
