namespace LiteCMS.Publishing.FileSystem;

/// <summary>
/// Local development publish target. Writes go to a temp file and are renamed into place,
/// so a reader never sees a half-written object or live pointer.
/// </summary>
public sealed class FileSystemPublishTarget(string rootDirectory) : IPublishTarget
{
    private readonly string _root = Path.GetFullPath(rootDirectory);

    public string Root => _root;

    private string PathFor(string key)
    {
        var full = Path.GetFullPath(Path.Combine(_root, key.TrimStart('/')));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException($"Key escapes the publish root: {key}");
        return full;
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct = default) => Task.FromResult(File.Exists(PathFor(key)));

    public async Task WriteAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken ct = default)
    {
        var path = PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllBytesAsync(tmp, content.ToArray(), ct);
        File.Move(tmp, path, overwrite: true);
    }

    public async Task<byte[]?> ReadAsync(string key, CancellationToken ct = default)
    {
        var path = PathFor(key);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, ct) : null;
    }

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        var path = PathFor(key);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }

    public Task PurgeAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.CompletedTask;
}
