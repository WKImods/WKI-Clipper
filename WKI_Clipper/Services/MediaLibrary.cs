using System.IO;

namespace WKI_Clipper.Services;

internal enum MediaKind { Clip, Recording, Screenshot, Gif, Compressed }
internal enum MediaFilter { All, Clips, Recordings, Screenshots, Compressed }
internal enum MediaSort { Newest, Oldest, Largest, Smallest }

internal readonly record struct MediaIdentity(string Path, long Length, DateTime LastWriteUtc, bool LargePreview = false);
internal sealed record MediaEntry(MediaIdentity Identity, string FileName, MediaKind Kind, string? Game, string Key)
{
    internal string FilePath => Identity.Path;
    internal DateTime CreatedAt => Identity.LastWriteUtc.ToLocalTime();
    internal long SizeBytes => Identity.Length;
    internal bool IsImage => Kind is MediaKind.Screenshot or MediaKind.Gif;
    internal bool IsTrimmable => !IsImage && Path.GetExtension(FilePath).ToLowerInvariant() is ".mp4" or ".mov";
}

internal sealed record MediaVolume(string Name, long? FreeBytes);

internal sealed class MediaLibrary(IReadOnlyList<MediaEntry> entries, IReadOnlyList<MediaVolume> volumes)
{
    internal IReadOnlyList<MediaEntry> Entries { get; } = entries;
    internal IReadOnlyList<MediaVolume> Volumes { get; } = volumes;
    internal long TotalBytes { get; } = entries.Sum(entry => entry.SizeBytes);

    internal static Task<MediaLibrary> ReadAsync(string clipsPath, string shotsPath, CancellationToken token) =>
        Task.Run(() =>
        {
            var entries = new List<MediaEntry>();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Add(clipsPath, GalleryBase.Clips);
            Add(shotsPath, GalleryBase.Shots);

            var volumes = new[] { clipsPath, shotsPath }
                .Select(VolumeName).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name => new MediaVolume(name, FreeBytes(name))).ToArray();
            token.ThrowIfCancellationRequested();
            return new MediaLibrary(entries, volumes);

            void Add(string path, GalleryBase category)
            {
                foreach (var (file, game) in EnumerateMedia(path, token))
                {
                    var extension = file.Extension.ToLowerInvariant();
                    if (category == GalleryBase.Clips
                        ? extension is not (".gif" or ".mp4" or ".mkv" or ".mov") || PathRules.IsBufferSegment(file.Name)
                        : extension is not (".png" or ".jpg" or ".jpeg")) continue;

                    var kind = category == GalleryBase.Shots ? MediaKind.Screenshot
                        : GameFolderNaming.IsCompressedFolder(game) ? MediaKind.Compressed
                        : extension == ".gif" ? MediaKind.Gif
                        : file.Name.StartsWith("Rec_", StringComparison.OrdinalIgnoreCase) ? MediaKind.Recording
                        : MediaKind.Clip;
                    try
                    {
                        var identity = new MediaIdentity(file.FullName, file.Length, file.LastWriteTimeUtc);
                        if (!paths.Add(identity.Path)) continue;
                        entries.Add(new MediaEntry(identity, file.Name, kind, kind == MediaKind.Compressed ? null : game,
                            GalleryMetaKey.For(category, path, identity.Path)));
                    }
                    catch (IOException) { /* File disappeared during the scan. */ }
                    catch (UnauthorizedAccessException) { /* File is no longer readable. */ }
                }
            }
        }, token);

    // Mirror the capture layout and allow cancellation between each directory entry.
    private static IEnumerable<(FileInfo File, string? Game)> EnumerateMedia(string path, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path)) yield break;
        var root = new DirectoryInfo(path);
        foreach (var file in ReadEntries(root.EnumerateFiles, token)) yield return (file, null);
        foreach (var folder in ReadEntries(root.EnumerateDirectories, token))
            foreach (var file in ReadEntries(folder.EnumerateFiles, token)) yield return (file, folder.Name);
    }

    private static IEnumerable<T> ReadEntries<T>(Func<IEnumerable<T>> getEntries, CancellationToken token)
    {
        IEnumerator<T>? enumerator = null;
        try { enumerator = getEntries().GetEnumerator(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (enumerator is null) yield break;

        using (enumerator)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                bool moved;
                try { moved = enumerator.MoveNext(); }
                catch (IOException) { yield break; }
                catch (UnauthorizedAccessException) { yield break; }
                if (!moved) yield break;
                yield return enumerator.Current;
            }
        }
    }

    internal IReadOnlyList<MediaEntry> Query(MediaFilter filter, string? game, string search, bool favoritesOnly,
        MediaSort sort, Func<string, string> note, Func<string, bool> favorite, CancellationToken token)
    {
        var term = search.Trim();
        var matches = Entries.Where(entry =>
        {
            token.ThrowIfCancellationRequested();
            return (game is null || (game.Length == 0 ? entry.Game is null && entry.Kind != MediaKind.Compressed
                : string.Equals(game, entry.Game, StringComparison.OrdinalIgnoreCase)))
                && (filter switch
                {
                    MediaFilter.Clips => entry.Kind == MediaKind.Clip,
                    MediaFilter.Recordings => entry.Kind == MediaKind.Recording,
                    MediaFilter.Screenshots => entry.Kind == MediaKind.Screenshot,
                    MediaFilter.Compressed => entry.Kind == MediaKind.Compressed,
                    _ => true
                })
                && (!favoritesOnly || favorite(entry.Key))
                && (term.Length == 0 || entry.FileName.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || note(entry.Key).Contains(term, StringComparison.OrdinalIgnoreCase));
        });
        var ordered = sort switch
        {
            MediaSort.Oldest => matches.OrderBy(entry => entry.Identity.LastWriteUtc),
            MediaSort.Largest => matches.OrderByDescending(entry => entry.SizeBytes),
            MediaSort.Smallest => matches.OrderBy(entry => entry.SizeBytes),
            _ => matches.OrderByDescending(entry => entry.Identity.LastWriteUtc)
        };
        var results = ordered.ThenBy(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase).ToArray();
        token.ThrowIfCancellationRequested();
        return results;
    }

    private static string VolumeName(string path)
    {
        try { return Path.GetPathRoot(Path.GetFullPath(path)) ?? path; }
        catch (ArgumentException) { return path; }
        catch (NotSupportedException) { return path; }
    }

    private static long? FreeBytes(string name)
    {
        try { return new DriveInfo(name).AvailableFreeSpace; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
    }
}

/// <summary>Owned by the gallery dispatcher. Each request also scopes that page's preview work.</summary>
internal sealed class GalleryLoadSession
{
    private CancellationTokenSource? _current;

    internal CancellationToken Begin()
    {
        Cancel();
        _current = new CancellationTokenSource();
        return _current.Token;
    }

    internal bool IsCurrent(CancellationToken token) => _current is not null && _current.Token == token;

    internal void Cancel()
    {
        var previous = _current;
        _current = null;
        if (previous is not null) _ = CancelAsync(previous);
    }

    private static async Task CancelAsync(CancellationTokenSource previous)
    {
        using (previous) await previous.CancelAsync().ConfigureAwait(false);
    }
}
