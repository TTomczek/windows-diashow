namespace diashow;

public sealed class Playlist
{
    private readonly List<MediaItem> _all;
    private readonly Random _random = new();
    private List<MediaItem> _unseen = [];
    private readonly List<MediaItem> _history = [];
    private int _historyIndex = -1;
    private PlaybackOrder _order;
    private SortDirection _direction;
    private MediaFilter _mediaFilter;
    private HashSet<string>? _activePlaylistPaths;
    private PlaylistDepletionBehavior _depletionBehavior;
    private bool _playingUnlisted;
    private int _revision;

    public MediaItem? Current => _historyIndex >= 0 && _historyIndex < _history.Count ? _history[_historyIndex] : null;
    public int CurrentPosition => _historyIndex >= 0
        ? _history.Take(_historyIndex + 1).Count(IsInPositionScope)
        : 0;
    public int TotalCount => _activePlaylistPaths is null ||
        _depletionBehavior == PlaylistDepletionBehavior.ContinueWithUnlisted
        ? Filtered().Count
        : FilteredPlaylistItems().Count;
    public bool CanGoBack => _historyIndex > 0;
    public bool HasActivePlaylist => _activePlaylistPaths is not null;
    public IEnumerable<MediaItem> PreloadCandidates(int count) =>
        new[] { Current }.Concat(_unseen).Where(x => x is not null).Take(Math.Max(0, count) + 1)!;

    public IReadOnlyList<MediaItem> PreviewPreviousItems(int count) =>
        _history
            .Take(Math.Max(0, _historyIndex))
            .Reverse()
            .Where(item => IsIncluded(item.Kind))
            .Take(Math.Max(0, count))
            .ToArray();

    public IReadOnlyList<MediaItem> PreviewUpcomingItems(int count)
    {
        var amount = Math.Max(0, count);
        if (amount == 0)
            return [];

        return _history
            .Skip(Math.Max(0, _historyIndex + 1))
            .Concat(_unseen)
            .Where(item => IsIncluded(item.Kind))
            .Take(amount)
            .ToArray();
    }

    public Playlist(
        IEnumerable<MediaItem> items,
        PlaybackOrder order,
        MediaFilter mediaFilter,
        SortDirection direction = SortDirection.Ascending)
    {
        _all = items.ToList();
        _order = order;
        _direction = direction;
        _mediaFilter = mediaFilter;
        RebuildUnseen();
    }

    public Playlist(
        IEnumerable<MediaItem> items,
        PlaybackOrder order,
        bool includeVideos,
        SortDirection direction = SortDirection.Ascending)
        : this(items, order, includeVideos ? MediaFilter.Both : MediaFilter.Images, direction)
    {
    }

    public void AddItems(IEnumerable<MediaItem> items)
    {
        var existing = _all.Select(static item => item.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _all.AddRange(items.Where(item => existing.Add(item.Path)));
        _revision++;
        RebuildUnseen();
    }

    public bool RemoveItems(IEnumerable<string> paths)
    {
        var removed = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (removed.Count == 0)
            return false;

        var currentPath = Current?.Path;
        var removedThroughCurrent = _historyIndex >= 0
            ? _history.Take(_historyIndex + 1).Count(item => removed.Contains(item.Path))
            : 0;
        _all.RemoveAll(item => removed.Contains(item.Path));
        _history.RemoveAll(item => removed.Contains(item.Path));
        _historyIndex = Math.Min(_historyIndex - removedThroughCurrent, _history.Count - 1);
        _revision++;
        RebuildUnseen();
        return currentPath is not null && removed.Contains(currentPath);
    }

    public void SetOptions(
        PlaybackOrder order,
        MediaFilter mediaFilter,
        SortDirection direction = SortDirection.Ascending)
    {
        _revision++;
        _order = order;
        _direction = direction;
        _mediaFilter = mediaFilter;
        RebuildUnseen();
    }

    public void SetActivePlaylist(
        IEnumerable<string>? memberPaths,
        PlaylistDepletionBehavior depletionBehavior)
    {
        _revision++;
        _activePlaylistPaths = memberPaths is null
            ? null
            : new HashSet<string>(memberPaths, StringComparer.OrdinalIgnoreCase);
        _depletionBehavior = depletionBehavior;
        _playingUnlisted = false;
        RebuildUnseen();
    }

    public async Task SetActivePlaylistAsync(
        IEnumerable<string>? memberPaths,
        PlaylistDepletionBehavior depletionBehavior,
        CancellationToken cancellationToken = default)
    {
        var pathSnapshot = memberPaths?.ToArray();
        while (true)
        {
            var rebuilt = await BuildUnseenAsync(pathSnapshot, false, cancellationToken);
            if (rebuilt.Revision != _revision)
                continue;

            _activePlaylistPaths = rebuilt.MemberPaths;
            _depletionBehavior = depletionBehavior;
            _playingUnlisted = false;
            _unseen = rebuilt.Unseen;
            _revision++;
            return;
        }
    }

    public void SetActivePlaylistMembership(string path, bool isMember)
    {
        if (_activePlaylistPaths is null)
            return;

        var changed = isMember
            ? _activePlaylistPaths.Add(path)
            : _activePlaylistPaths.Remove(path);
        if (changed)
        {
            _revision++;
            RebuildUnseen();
        }
    }

    public async Task SetActivePlaylistMembershipAsync(
        string path,
        bool isMember,
        CancellationToken cancellationToken = default)
    {
        while (_activePlaylistPaths is not null)
        {
            var originalMemberPaths = _activePlaylistPaths;
            var revision = _revision;
            var membership = originalMemberPaths.ToArray();
            var wasMember = originalMemberPaths.Contains(path);
            if (wasMember == isMember)
                return;

            var updatedMembership = isMember
                ? membership.Append(path).ToArray()
                : membership.Where(item =>
                    !string.Equals(item, path, StringComparison.OrdinalIgnoreCase)).ToArray();
            var rebuilt = await BuildUnseenAsync(
                updatedMembership, _playingUnlisted, cancellationToken);
            if (!ReferenceEquals(_activePlaylistPaths, originalMemberPaths))
                return;
            if (revision != _revision || rebuilt.Revision != revision)
                continue;

            _activePlaylistPaths = rebuilt.MemberPaths;
            _unseen = rebuilt.Unseen;
            _revision++;
            return;
        }
    }

    public void SetDepletionBehavior(PlaylistDepletionBehavior depletionBehavior)
    {
        if (_depletionBehavior == depletionBehavior)
            return;

        _revision++;
        _depletionBehavior = depletionBehavior;
        if (depletionBehavior == PlaylistDepletionBehavior.LoopFromBeginning)
            _playingUnlisted = false;
        RebuildUnseen();
    }

    public async Task SetDepletionBehaviorAsync(
        PlaylistDepletionBehavior depletionBehavior,
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var revision = _revision;
            var pathSnapshot = _activePlaylistPaths?.ToArray();
            var playingUnlisted = depletionBehavior == PlaylistDepletionBehavior.LoopFromBeginning
                ? false
                : _playingUnlisted;
            var rebuilt = await BuildUnseenAsync(pathSnapshot, playingUnlisted, cancellationToken);
            if (revision != _revision || rebuilt.Revision != revision)
                continue;

            _depletionBehavior = depletionBehavior;
            _playingUnlisted = playingUnlisted;
            _activePlaylistPaths = rebuilt.MemberPaths;
            _unseen = rebuilt.Unseen;
            _revision++;
            return;
        }
    }

    public void SetOptions(
        PlaybackOrder order,
        bool includeVideos,
        SortDirection direction = SortDirection.Ascending) =>
        SetOptions(order, includeVideos ? MediaFilter.Both : MediaFilter.Images, direction);

    public MediaItem? StartAt(string? path)
    {
        var candidate = Filtered().FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        if (candidate is null) return Next();
        _revision++;
        _history.Clear();
        _history.Add(candidate);
        _historyIndex = 0;
        RebuildUnseen();
        _unseen.RemoveAll(x => string.Equals(x.Path, candidate.Path, StringComparison.OrdinalIgnoreCase));
        return candidate;
    }

    public MediaItem? StartRandom()
    {
        var items = Filtered();
        if (items.Count == 0) return null;

        _revision++;
        var candidate = items[_random.Next(items.Count)];
        _history.Clear();
        _history.Add(candidate);
        _historyIndex = 0;
        RebuildUnseen();
        _unseen.RemoveAll(x => string.Equals(x.Path, candidate.Path, StringComparison.OrdinalIgnoreCase));
        return candidate;
    }

    public MediaItem? Next()
    {
        _revision++;
        if (_historyIndex < _history.Count - 1)
            return _history[++_historyIndex];

        if (_unseen.Count > 0)
            return ConsumeNextUnseen();

        if (_activePlaylistPaths is null)
        {
            return StartNewCycle(Filtered());
        }

        if (_depletionBehavior == PlaylistDepletionBehavior.LoopFromBeginning)
            return StartNewCycle(FilteredPlaylistItems());

        if (!_playingUnlisted)
        {
            var unlisted = GetUnseenItems(FilteredUnlistedItems());
            if (unlisted.Count > 0)
            {
                _playingUnlisted = true;
                _unseen = Order(unlisted);
                return ConsumeNextUnseen();
            }
        }

        _history.Clear();
        _historyIndex = -1;
        _playingUnlisted = false;
        var playlistItems = FilteredPlaylistItems();
        if (playlistItems.Count > 0)
        {
            _unseen = Order(playlistItems);
            return ConsumeNextUnseen();
        }

        var remainingUnlisted = FilteredUnlistedItems();
        if (remainingUnlisted.Count == 0)
            return null;

        _playingUnlisted = true;
        _unseen = Order(remainingUnlisted);
        return ConsumeNextUnseen();
    }

    public MediaItem? Previous()
    {
        if (!CanGoBack) return Current;
        _revision++;
        return _history[--_historyIndex];
    }

    public MediaItem? JumpTo(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var historyIndex = _history.FindIndex(item =>
            IsIncluded(item.Kind) &&
            string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
        if (historyIndex >= 0)
        {
            _revision++;
            _historyIndex = historyIndex;
            return Current;
        }

        if (!_unseen.Any(item =>
                IsIncluded(item.Kind) &&
                string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)))
            return null;

        while (_unseen.Count > 0)
        {
            var next = Next();
            if (next is null)
                return null;
            if (string.Equals(next.Path, path, StringComparison.OrdinalIgnoreCase))
                return next;
        }

        return null;
    }

    private List<MediaItem> Filtered() => _all
        .Where(item => IsIncluded(item.Kind))
        .ToList();

    private List<MediaItem> FilteredPlaylistItems() => Filtered()
        .Where(item => _activePlaylistPaths!.Contains(item.Path))
        .ToList();

    private List<MediaItem> FilteredUnlistedItems() => Filtered()
        .Where(item => !_activePlaylistPaths!.Contains(item.Path))
        .ToList();

    private bool IsInPositionScope(MediaItem item) =>
        IsIncluded(item.Kind) &&
        (_activePlaylistPaths is null ||
         _depletionBehavior == PlaylistDepletionBehavior.ContinueWithUnlisted ||
         _activePlaylistPaths.Contains(item.Path));

    private bool IsIncluded(MediaKind kind) => IsIncluded(kind, _mediaFilter);

    private static bool IsIncluded(MediaKind kind, MediaFilter mediaFilter) =>
        mediaFilter switch
        {
            MediaFilter.Images => kind == MediaKind.Image,
            MediaFilter.Videos => kind == MediaKind.Video,
            _ => true
        };

    private void RebuildUnseen()
    {
        var candidates = _activePlaylistPaths is null
            ? Filtered()
            : _playingUnlisted
                ? FilteredUnlistedItems()
                : FilteredPlaylistItems();
        _unseen = Order(GetUnseenItems(candidates));
    }

    private async Task<(int Revision, HashSet<string>? MemberPaths, List<MediaItem> Unseen)>
        BuildUnseenAsync(
            string[]? memberPaths,
            bool playingUnlisted,
            CancellationToken cancellationToken)
    {
        var revision = _revision;
        var items = _all.ToArray();
        var seenPaths = _history.Take(Math.Max(0, _historyIndex + 1))
            .Select(item => item.Path)
            .ToArray();
        var order = _order;
        var direction = _direction;
        var mediaFilter = _mediaFilter;
        var randomSeed = _random.Next();
        var result = await Task.Run(() =>
        {
            var activePaths = memberPaths is null
                ? null
                : new HashSet<string>(memberPaths, StringComparer.OrdinalIgnoreCase);
            var seen = seenPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidates = items.Where(item =>
                    IsIncluded(item.Kind, mediaFilter) &&
                    (activePaths is null ||
                     (playingUnlisted
                         ? !activePaths.Contains(item.Path)
                         : activePaths.Contains(item.Path))) &&
                    !seen.Contains(item.Path));
            return (
                MemberPaths: activePaths,
                Unseen: Order(candidates, order, direction, new Random(randomSeed)));
        }, cancellationToken);
        return (revision, result.MemberPaths, result.Unseen);
    }

    private List<MediaItem> GetUnseenItems(IEnumerable<MediaItem> items)
    {
        var seen = _history.Take(Math.Max(0, _historyIndex + 1))
            .Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return items.Where(item => !seen.Contains(item.Path)).ToList();
    }

    private MediaItem? StartNewCycle(List<MediaItem> items)
    {
        if (items.Count == 0)
            return null;

        _history.Clear();
        _historyIndex = -1;
        _playingUnlisted = false;
        _unseen = Order(items);
        return ConsumeNextUnseen();
    }

    private MediaItem ConsumeNextUnseen()
    {
        var next = _unseen[0];
        _unseen.RemoveAt(0);
        _history.Add(next);
        _historyIndex++;
        return next;
    }

    private List<MediaItem> Order(IEnumerable<MediaItem> source)
        => Order(source, _order, _direction, _random);

    private static List<MediaItem> Order(
        IEnumerable<MediaItem> source,
        PlaybackOrder order,
        SortDirection direction,
        Random random)
    {
        var list = source.ToList();
        if (order == PlaybackOrder.Random)
            for (var i = list.Count - 1; i > 0; i--)
            {
                var j = random.Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
        else
        {
            list.Sort((left, right) =>
            {
                var comparison = order == PlaybackOrder.CreationDate
                    ? DateTime.Compare(GetCreationTimeUtc(left), GetCreationTimeUtc(right))
                    : StringComparer.CurrentCultureIgnoreCase.Compare(left.Path, right.Path);
                if (direction == SortDirection.Descending)
                    comparison = -comparison;
                return comparison != 0
                    ? comparison
                    : StringComparer.CurrentCultureIgnoreCase.Compare(left.Path, right.Path);
            });
        }
        return list;
    }

    private static DateTime GetCreationTimeUtc(MediaItem item) =>
        item.CreationTimeUtc ?? File.GetCreationTimeUtc(item.Path);
}
