using Microsoft.Extensions.Options;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary><see cref="IBlobStore"/> over a folder: each blob is a file under <see cref="ObjectStoreOptions.Root"/>, its key's <c>/</c> as folders (ADR 0013).</summary>
/// <remarks>
/// <para>
/// For a small self-hosted registry that runs with Postgres and a volume and nothing else. Every API instance must see the
/// same folder, so more than one instance needs a shared volume; a single host is the expected use.
/// </para>
/// <para>
/// A put writes a hidden temporary file beside the blob and renames it over the blob, so a reader sees the old content or
/// the new, never part of either. Listing walks the folders in key order (ordinal, as S3 lists) and skips hidden names, and
/// its continuation token is the last key of the page, so a put during a listing never makes it skip or repeat a key that
/// was already there. <see cref="StoredBlob.LastModified"/> is the file's last write time, which the rename keeps.
/// </para>
/// <para>
/// Keys are refused unless every <c>/</c>-separated segment is made of ASCII letters, digits, <c>-</c>, <c>_</c> and
/// <c>.</c> and does not start with <c>.</c>: that rules out <c>..</c>, rooted paths, backslashes, names Windows cannot
/// hold and the hidden temporary names. Every key the registry makes is of that form. Only <see cref="TracedBlobStore"/>
/// calls it (<see cref="ObjectStoreRegistration.AddObjectStore"/>), so every call is a span.
/// </para>
/// </remarks>
public sealed class FileSystemBlobStore : IBlobStore
{
    /// <summary>The most blobs one <see cref="ListPageAsync"/> returns, as S3 does.</summary>
    public const int PageSize = 1000;

    private const string TempSuffix = ".tmp";

    private readonly string _root;

    public FileSystemBlobStore(IOptions<ObjectStoreOptions> options)
    {
        var root = options.Value.Root;
        if (string.IsNullOrWhiteSpace(root))
            throw new ArgumentException("ObjectStore:Root is required for the filesystem object store.", nameof(options));
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    /// <inheritdoc />
    public async Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        var folder = Path.GetDirectoryName(path)!;
        var temp = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}{TempSuffix}");

        // A delete of the folder's last blob removes the folder (DeleteAsync), and can do so while this creates the folders
        // or before it opens the temporary file; either then fails to find a folder, so create them again. Once the
        // temporary file exists the folder is not empty and no delete removes it.
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    await using var file = new FileStream(temp, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Options = FileOptions.Asynchronous,
                    });
                    await file.WriteAsync(content, cancellationToken);
                    file.Flush(flushToDisk: true);
                    break;
                }
                catch (DirectoryNotFoundException) when (attempt < 3)
                {
                }
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // Not left behind by a failed or cancelled put. The check keeps a folder that never got made from hiding the cause.
            if (File.Exists(temp))
                File.Delete(temp);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task CopyToAsync(string key, Stream destination, CancellationToken cancellationToken)
    {
        // FileShare.Delete lets a put rename over the blob, or a delete remove it, while it is being read.
        await using var file = new FileStream(PathOf(key), new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        });
        await file.CopyToAsync(destination, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>The continuation token is the page's last key; the next page starts after it.</remarks>
    public Task<BlobPage> ListPageAsync(string prefix, string? continuationToken, CancellationToken cancellationToken)
    {
        // One more than a page, to know whether another page follows.
        var found = new List<StoredBlob>(PageSize + 1);
        Walk(_root, "", prefix, continuationToken, found, cancellationToken);
        if (found.Count <= PageSize)
            return Task.FromResult(new BlobPage(found, null));

        found.RemoveAt(PageSize);
        return Task.FromResult(new BlobPage(found, found[^1].Key));
    }

    /// <inheritdoc />
    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
            return Task.CompletedTask;
        }

        // Remove the folders the delete left empty, so deleted sessions do not leave a tree of empty folders behind. A
        // folder that is not empty refuses, which ends the climb; a put that loses its folder this way creates it again.
        for (var folder = Path.GetDirectoryName(path); folder is not null && folder.Length > _root.Length; folder = Path.GetDirectoryName(folder))
        {
            try
            {
                Directory.Delete(folder);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Not empty (IOException), or held open by another process on Windows: leave it.
                break;
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>The file a key is stored in, after refusing any key that is not one the registry could have made.</summary>
    private string PathOf(string key)
    {
        var segments = key.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment[0] == '.' || !segment.All(IsKeyCharacter))
            {
                throw new ArgumentException(
                    "A blob key's segments must be ASCII letters, digits, '-', '_' and '.', not empty and not starting with '.'.",
                    nameof(key));
            }
        }

        return Path.Combine([_root, .. segments]);
    }

    private static bool IsKeyCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.';

    /// <summary>Adds the blobs under <paramref name="folder"/> to <paramref name="found"/> in key order, until it holds one more than a page.</summary>
    /// <param name="folder">The folder to walk.</param>
    /// <param name="folderKey">The key prefix of everything in it: empty for the root, else ending in <c>/</c>.</param>
    /// <param name="prefix">Only keys that start with this.</param>
    /// <param name="after">Only keys after this, or <c>null</c> for all.</param>
    /// <param name="found">The page so far.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    private static void Walk(string folder, string folderKey, string prefix, string? after, List<StoredBlob> found, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        List<(FileSystemInfo Entry, string Key)> entries;
        try
        {
            // A subfolder sorts as its name plus '/', since every key inside it carries that; then sorting a folder's
            // entries by these keys orders the whole tree as its keys sort.
            entries = new DirectoryInfo(folder).EnumerateFileSystemInfos()
                .Where(e => !e.Name.StartsWith('.'))
                .Select(e => (Entry: e, Key: folderKey + e.Name + (e is DirectoryInfo ? "/" : "")))
                .OrderBy(e => e.Key, StringComparer.Ordinal)
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            // The root before the first put, or a folder a delete just removed.
            return;
        }

        foreach (var (entry, key) in entries)
        {
            if (found.Count > PageSize)
                return;

            if (entry is DirectoryInfo)
            {
                var matchesPrefix = key.StartsWith(prefix, StringComparison.Ordinal) || prefix.StartsWith(key, StringComparison.Ordinal);
                var allBeforeToken = after is not null && !after.StartsWith(key, StringComparison.Ordinal) && string.CompareOrdinal(key, after) < 0;
                if (matchesPrefix && !allBeforeToken)
                    Walk(entry.FullName, key, prefix, after, found, cancellationToken);
            }
            else if (key.StartsWith(prefix, StringComparison.Ordinal) && (after is null || string.CompareOrdinal(key, after) > 0))
            {
                found.Add(new StoredBlob(key, new DateTimeOffset(entry.LastWriteTimeUtc, TimeSpan.Zero)));
            }
        }
    }
}
