using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Savepoint.Core.Api;
using Savepoint.Core.Scanning;

namespace Savepoint.Agent.Services;

/// <summary>One watcher for a whole collection folder: changes are routed to the game whose
/// subfolder they're in.</summary>
public sealed record CollectionWatch(
    string CollectionId,
    string Folder,
    IReadOnlyDictionary<string, string> GameIdsByFolder,
    FileFilter Filter);

/// <summary>
/// One FileSystemWatcher per resolved save root. Changes mark the game dirty; once the
/// folder has been quiet for the configured period the game is reported as settled,
/// which triggers a checkpoint push. Overflows also mark the game dirty, and the
/// periodic rescan catches anything the watcher missed.
/// </summary>
public sealed class WatcherManager : IDisposable
{
    private readonly ILogger _log;
    private readonly object _lock = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _dirtySince = new();
    private readonly HashSet<string> _missingRoots = new(StringComparer.OrdinalIgnoreCase);

    public WatcherManager(ILogger log) => _log = log;

    /// <summary>A subfolder with no game yet appeared in a collection (argument: collection id).</summary>
    public event EventHandler<string>? NewCollectionFolder;

    public bool HasMissingRoots
    {
        get { lock (_lock) return _missingRoots.Count > 0; }
    }

    public void Rebuild(IEnumerable<(Game Game, IReadOnlyDictionary<string, ResolvedRoot> Roots)> games,
        IEnumerable<CollectionWatch>? collections = null)
    {
        lock (_lock)
        {
            DisposeWatchers();
            _missingRoots.Clear();
            foreach (var (game, roots) in games)
            {
                var excludes = new ExcludeMatcher(game.Excludes);
                foreach (var root in roots.Values)
                {
                    if (!Directory.Exists(root.Directory))
                    {
                        _missingRoots.Add(root.Directory);
                        continue;
                    }
                    try
                    {
                        var w = new FileSystemWatcher(root.Directory)
                        {
                            IncludeSubdirectories = true,
                            InternalBufferSize = 64 * 1024,
                            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                                           NotifyFilters.LastWrite | NotifyFilters.Size,
                        };
                        var gameId = game.Id;
                        var alias = root.Alias;
                        var dir = root.Directory;
                        FileSystemEventHandler onChange = (_, e) => OnChange(gameId, alias, dir, e.FullPath, excludes);
                        w.Changed += onChange;
                        w.Created += onChange;
                        w.Deleted += onChange;
                        w.Renamed += (_, e) => OnChange(gameId, alias, dir, e.FullPath, excludes);
                        w.Error += (_, e) =>
                        {
                            _log.LogWarning(e.GetException(), "Watcher error for {Dir}; will rescan", dir);
                            MarkDirty(gameId);
                        };
                        w.EnableRaisingEvents = true;
                        _watchers.Add(w);
                    }
                    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                    {
                        _log.LogWarning(ex, "Can't watch {Dir}", root.Directory);
                    }
                }
            }
            foreach (var c in collections ?? Enumerable.Empty<CollectionWatch>())
            {
                if (!Directory.Exists(c.Folder))
                {
                    _missingRoots.Add(c.Folder);
                    continue;
                }
                try
                {
                    var w = new FileSystemWatcher(c.Folder)
                    {
                        IncludeSubdirectories = true,
                        InternalBufferSize = 64 * 1024,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                                       NotifyFilters.LastWrite | NotifyFilters.Size,
                    };
                    var watch = c;
                    FileSystemEventHandler onChange = (_, e) => OnCollectionChange(watch, e.FullPath);
                    w.Changed += onChange;
                    w.Created += onChange;
                    w.Deleted += onChange;
                    w.Renamed += (_, e) => OnCollectionChange(watch, e.FullPath);
                    w.Error += (_, e) =>
                    {
                        _log.LogWarning(e.GetException(), "Watcher error for {Dir}; will rescan", watch.Folder);
                        foreach (var id in watch.GameIdsByFolder.Values) MarkDirty(id);
                    };
                    w.EnableRaisingEvents = true;
                    _watchers.Add(w);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    _log.LogWarning(ex, "Can't watch {Dir}", c.Folder);
                }
            }
            _log.LogInformation("Watching {Count} folder(s); {Missing} root folder(s) don't exist yet",
                _watchers.Count, _missingRoots.Count);
        }
    }

    private void OnChange(string gameId, string alias, string rootDir, string fullPath, ExcludeMatcher excludes)
    {
        if (fullPath.EndsWith(".savepoint-tmp", StringComparison.OrdinalIgnoreCase)) return;
        var rel = Path.GetRelativePath(rootDir, fullPath).Replace(Path.DirectorySeparatorChar, '/');
        if (excludes.IsExcluded(alias, rel)) return;
        MarkDirty(gameId);
    }

    private void OnCollectionChange(CollectionWatch c, string fullPath)
    {
        if (fullPath.EndsWith(".savepoint-tmp", StringComparison.OrdinalIgnoreCase)) return;
        var rel = Path.GetRelativePath(c.Folder, fullPath).Replace(Path.DirectorySeparatorChar, '/');
        var slash = rel.IndexOf('/');
        var folder = slash < 0 ? rel : rel[..slash];
        if (c.GameIdsByFolder.TryGetValue(folder, out var gameId))
        {
            if (slash >= 0 && c.Filter.IsSynced("folder", rel[(slash + 1)..])) MarkDirty(gameId);
        }
        else if (slash < 0 && Directory.Exists(fullPath))
        {
            NewCollectionFolder?.Invoke(this, c.CollectionId);
        }
    }

    public void MarkDirty(string gameId) => _dirtySince[gameId] = DateTimeOffset.UtcNow;

    /// <summary>Games whose folders have been quiet for at least <paramref name="quiet"/>.
    /// They are cleared from the dirty set.</summary>
    public IReadOnlyList<string> TakeSettled(TimeSpan quiet)
    {
        var settled = new List<string>();
        var cutoff = DateTimeOffset.UtcNow - quiet;
        foreach (var (gameId, last) in _dirtySince)
        {
            if (last <= cutoff && _dirtySince.TryRemove(new KeyValuePair<string, DateTimeOffset>(gameId, last)))
                settled.Add(gameId);
        }
        return settled;
    }

    private void DisposeWatchers()
    {
        foreach (var w in _watchers)
        {
            w.EnableRaisingEvents = false;
            w.Dispose();
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        lock (_lock) DisposeWatchers();
    }
}
