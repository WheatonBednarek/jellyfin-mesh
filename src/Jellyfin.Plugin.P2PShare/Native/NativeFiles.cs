using System.Text.Json;
using Jellyfin.Plugin.P2PShare.Manifest;

namespace Jellyfin.Plugin.P2PShare.Native;

// All path components come from local constants, numbers or hashes. Keep paths stable
// across title, art, encoding and plot changes so Jellyfin keeps its local watch state.
internal sealed class NativeFiles(string root)
{
    internal const string Movies = "movies";
    internal const string Shows = "shows";
    private const string Signature = "<!-- P2PShare -->";
    private readonly HashSet<string> _desired = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    internal int MovieCount { get; private set; }
    internal int EpisodeCount { get; private set; }
    internal HashSet<string> PosterPaths { get; } = new(StringComparer.Ordinal);
    internal bool Changed => ChangedPaths.Count != 0;
    internal HashSet<string> ChangedPaths { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> RefreshArtwork { get; } = new(StringComparer.Ordinal);

    internal void Add(StoredManifestItem row)
    {
        if (!NativeCatalog.CanIndex(row) || !_seen.Add(row.CacheKey))
        {
            return;
        }

        var item = row.Item;
        var peer = NativeCatalog.Hash(row.PeerServerId);
        var id = NativeCatalog.Hash(peer + row.PeerItemId);
        var marker = NativeCatalog.Marker + peer + " " + row.CacheKey + " ";
        string stem;
        if (row.Kind == "Movie")
        {
            stem = Path.Combine(root, Movies, id, id);
            Put(stem + ".nfo", Signature + NativeNfo.Movie(item));
            MovieCount++;
        }
        else
        {
            var show = Path.Combine(root, Shows, NativeCatalog.Hash(peer + (item.SeriesId ?? item.SeriesName)));
            var season = Path.Combine(show, FormattableString.Invariant($"Season {item.ParentIndexNumber:00}"));
            Parent(show, "tvshow.nfo", () => NativeNfo.Series(item), item.SeriesMetadata, item.SeriesImageTag);
            Parent(season, "season.nfo", () => NativeNfo.Season(item), item.SeasonMetadata, item.SeasonImageTag);
            stem = Path.Combine(season, FormattableString.Invariant($"S{item.ParentIndexNumber:00}E{item.IndexNumber:00} - {id}"));
            Put(stem + ".nfo", Signature + NativeNfo.Episode(item));
            EpisodeCount++;
        }

        if (!string.IsNullOrEmpty(item.ImageTags?.GetValueOrDefault("Primary") ?? item.PrimaryImageTag))
            PosterPaths.Add(stem + ".strm");
        Put(stem + ".strm", marker + NativeCatalog.Hash(JsonSerializer.Serialize(item)) + " "
            + NativeCatalog.Hash(JsonSerializer.Serialize(new { item.ImageTags, item.PrimaryImageTag })));

        void Parent(string directory, string file, Func<string> metadata, ManifestParent? parent, string? primary)
        {
            var path = Path.Combine(directory, file);
            if (!_desired.Contains(path))
            {
                Put(path, Signature + metadata());
                Put(Path.Combine(directory, NativeCatalog.ParentMarker), marker + "parent " + NativeCatalog.Hash(JsonSerializer.Serialize(new { parent?.ImageTags, primary })));
            }
        }
    }

    private void Put(string path, string value)
    {
        _desired.Add(path);
        var directory = Path.GetDirectoryName(path)!;
        for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
        {
            if (new DirectoryInfo(current).LinkTarget is not null)
            {
                throw new IOException("A shared library directory is a symbolic link.");
            }

            if (current == root)
            {
                break;
            }
        }

        Directory.CreateDirectory(directory);
        if (new FileInfo(path).LinkTarget is not null)
        {
            throw new IOException("A shared library file is a symbolic link.");
        }

        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path);
            if (value == existing)
            {
                return;
            }

            if (Path.GetExtension(path) != ".nfo" && existing.Split(' ')[^1] != value.Split(' ')[^1])
            {
                RefreshArtwork.Add(path);
            }

            if (!Ours(path, existing))
            {
                throw new IOException("Refusing to overwrite an unmanaged file in a shared library.");
            }
        }

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, value);
            File.Move(temp, path, overwrite: true);
            ChangedPaths.Add(path);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    // Only prune after the entire new plan was written. Never recursively delete a folder.
    internal void Prune()
    {
        if (!Directory.Exists(root) || new DirectoryInfo(root).LinkTarget is not null)
        {
            return;
        }

        foreach (var name in new[] { Movies, Shows })
        {
            var folder = Path.Combine(root, name);
            if (Directory.Exists(folder) && new DirectoryInfo(folder).LinkTarget is null)
            {
                // Folder.IsLibraryFolderAccessible treats an empty root as a disconnected
                // disk and retains every old entry. Keep it accessible even at zero titles.
                var sentinel = Path.Combine(folder, ".p2pshare-root");
                if (!File.Exists(sentinel))
                {
                    Put(sentinel, NativeCatalog.Marker + "root");
                }

                Visit(folder, 0);
            }
        }

        void Visit(string directory, int depth)
        {
            if (new DirectoryInfo(directory).LinkTarget is not null)
            {
                return;
            }

            if (depth < 2)
            {
                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    Visit(child, depth + 1);
                }
            }

            foreach (var path in Directory.EnumerateFiles(directory))
            {
                if (_desired.Contains(path) || new FileInfo(path).LinkTarget is not null
                    || (Path.GetExtension(path) is not (".strm" or ".nfo") && Path.GetFileName(path) != NativeCatalog.ParentMarker))
                {
                    continue;
                }

                using (var reader = File.OpenText(path))
                {
                    if (!Ours(path, reader.ReadLine() ?? string.Empty))
                    {
                        continue;
                    }
                }

                File.Delete(path);
                ChangedPaths.Add(path);
            }

            if (depth > 0 && !Directory.EnumerateFileSystemEntries(directory).Any()
                && (Guid.TryParseExact(Path.GetFileName(directory), "N", out _)
                    || Path.GetFileName(directory).StartsWith("Season ", StringComparison.Ordinal)))
            {
                Directory.Delete(directory);
            }
        }
    }

    private static bool Ours(string path, string text)
        => text.StartsWith(Path.GetExtension(path) == ".nfo" ? Signature : NativeCatalog.Marker, StringComparison.Ordinal);
}
