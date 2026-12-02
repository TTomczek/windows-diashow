using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using Forms = System.Windows.Forms;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfImage = System.Windows.Controls.Image;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfTextBox = System.Windows.Controls.TextBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;

namespace diashow;

public partial class MainWindow : Window
{
    private const int DiscoveryBatchSize = 500;
    private const double PreviewGap = 8;
    private const double PreviewItemWidth = 96;
    private const double PreviewItemHeight = 64;
    private const double PreviewSelectedWidth = 128;
    private const double PreviewSelectedHeight = 80;
    private const double VideoPreviewBucketSeconds = 1;
    private const int VideoPreviewCacheLimit = 32;
    private const uint WindowDisplayAffinityNone = 0;
    private const uint WindowDisplayAffinityExcludeFromCapture = 0x11;
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly ImagePreloader _imagePreloader = new();
    private readonly VideoFrameExtractor _videoFrameExtractor = new();
    private readonly DispatcherTimer _controlsTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _videoProgressTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _videoPreviewTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _previewRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _playlistClickTimer = new();
    private readonly UpdateManager? _updateManager;
    private readonly PlaylistStore _playlistStore = new();
    private readonly ObservableCollection<PlaylistUiEntry> _playlistEntries = [];
    private readonly ObservableCollection<PlaylistUiEntry> _chooserEntries = [];
    private Playlist? _playlist;
    private CancellationTokenSource? _playbackCancellation;
    private PlaybackAdvanceGate _playbackAdvanceGate = new();
    private CancellationTokenSource? _scanCancellation;
    private MediaFolderMonitor? _folderMonitor;
    private string? _requestedPath;
    private string? _rootFolder;
    private HashSet<string>? _activePlaylistMemberPaths;
    private Guid? _activePlaylistId;
    private Guid? _pendingPlaylistClickId;
    private Guid? _editingPlaylistId;
    private string? _editingOriginalName;
    private bool _paused;
    private bool _pausedByMinimize;
    private bool _currentVideoAudible;
    private bool _settingsUiReady;
    private bool _playlistStoreAvailable;
    private bool _editingActivePlaylistName;
    private bool _refreshingPlaylistChooser;
    private bool _committingPlaylistName;
    private string? _emptyMessageKey;
    private Point? _lastMousePosition;
    private DispatcherTimer? _gifTimer;
    private IReadOnlyList<BitmapSource>? _gifFrames;
    private IReadOnlyList<TimeSpan>? _gifDelays;
    private int _gifLoopCount;
    private int _gifCompletedLoops;
    private int _gifFrameIndex;
    private int _transitionVersion;
    private int _previewGeneration;
    private CancellationTokenSource? _previewThumbnailCancellation;
    private CancellationTokenSource? _videoPreviewCancellation;
    private CancellationTokenSource? _videoPreviewPrefetchCancellation;
    private string? _videoPreviewPath;
    private Point _videoPreviewPointer;
    private double _videoPreviewSeconds;
    private int _videoPreviewBucket = -1;
    private int _videoPreviewGeneration;
    private readonly Dictionary<int, BitmapSource> _videoPreviewFrames = [];
    private readonly List<(Animatable Target, DependencyProperty Property, AnimationClock Clock)>
        _kenBurnsAnimations = [];
    private readonly Dictionary<string, BitmapSource> _previewThumbnails =
        new(StringComparer.OrdinalIgnoreCase);

    public MainWindow(string[] args, UpdateManager? updateManager = null)
    {
        InitializeComponent();
        _updateManager = updateManager;
        PlaylistList.ItemsSource = _playlistEntries;
        PlaylistChooserItems.ItemsSource = CollectionViewSource.GetDefaultView(_chooserEntries);
        _playlistClickTimer.Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime());
        _playlistClickTimer.Tick += PlaylistClickTimer_Tick;
        SizeChanged += MainWindow_SizeChanged;
        _requestedPath = args.FirstOrDefault();
        _controlsTimer.Tick += (_, _) =>
        {
            if (VideoPreviewPopup.Visibility == Visibility.Visible &&
                (VideoProgress.IsMouseOver || VideoProgress.IsKeyboardFocusWithin))
            {
                _controlsTimer.Start();
                return;
            }

            Controls.Opacity = 0;
            Controls.IsEnabled = false;
            QueuePreviewHost.Opacity = 0;
            QueuePreviewHost.IsEnabled = false;
            Cursor = Cursors.None;
        };
        _videoProgressTimer.Tick += (_, _) => UpdateVideoProgress();
        _videoPreviewTimer.Tick += async (_, _) =>
        {
            _videoPreviewTimer.Stop();
            await GenerateVideoPreviewAsync();
        };
        _previewRefreshTimer.Tick += (_, _) =>
        {
            _previewRefreshTimer.Stop();
            UpdateQueuePreview();
        };
        VideoView.Volume = 0;
        Localization.SetLanguage(_settings.Language);
        ApplyLocalization();
        ApplySettingsToUi();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _lastMousePosition = Mouse.GetPosition(this);
        UpdatePlaylistListHeight();
        _controlsTimer.Start();
        if (_settings.StartFullscreen) SetFullscreen(true);
        var input = ResolveInput(_requestedPath);
        if (input is null)
        {
            ShowMessage("ChooseFolderMessage");
            return;
        }
        _ = LoadFolderAsync(input.Value.Folder, input.Value.StartFile);
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        if (!_settings.ExcludeFromCapture || TrySetWindowDisplayAffinity(true))
            return;

        _settings.ExcludeFromCapture = false;
        _settingsUiReady = false;
        ExcludeFromCaptureBox.IsChecked = false;
        _settingsUiReady = true;
        _settings.Save();
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            if (!_paused)
            {
                _pausedByMinimize = true;
                TogglePause();
            }
        }
        else if (_pausedByMinimize)
        {
            _pausedByMinimize = false;
            TogglePause();
        }
    }

    private static (string Folder, string? StartFile)? ResolveInput(string? argument)
    {
        if (!string.IsNullOrWhiteSpace(argument))
        {
            if (Directory.Exists(argument)) return (argument, null);
            if (File.Exists(argument)) return (Path.GetDirectoryName(argument)!, argument);
        }
        var settings = AppSettings.Load();
        return settings.LastFolder is string lastFolder && Directory.Exists(lastFolder)
            ? (lastFolder, null) : null;
    }

    private async Task LoadFolderAsync(string folder, string? startFile)
    {
        _scanCancellation?.Cancel();
        _playbackCancellation?.Cancel();
        var scanCancellation = new CancellationTokenSource();
        _scanCancellation = scanCancellation;
        _settings.LastFolder = folder;
        _rootFolder = folder;
        _settings.Save();
        SettingsPanel.Visibility = Visibility.Collapsed;
        PlaylistPanel.Visibility = Visibility.Collapsed;
        PlaylistPanel.IsEnabled = true;
        PlaylistChooserItems.IsEnabled = true;
        PlaylistMembershipMenu.IsOpen = false;
        _folderMonitor?.Dispose();
        _folderMonitor = new MediaFolderMonitor(folder);
        _folderMonitor.MediaAdded += FolderMonitor_MediaAdded;
        _folderMonitor.MediaRemoved += FolderMonitor_MediaRemoved;
        _imagePreloader.Clear();
        _previewThumbnails.Clear();
        _previewGeneration++;
        var playlist = new Playlist([], _settings.Order, _settings.MediaFilter, _settings.Direction);
        _playlist = playlist;
        _activePlaylistId = null;
        _activePlaylistMemberPaths = null;
        _playlistStoreAvailable = false;
        _playlistEntries.Clear();
        _editingPlaylistId = null;
        _editingOriginalName = null;
        _editingActivePlaylistName = false;
        ActivePlaylistNameEditor.Visibility = Visibility.Collapsed;
        ActivePlaylistName.Visibility = Visibility.Visible;
        ActivePlaylistNameError.Visibility = Visibility.Collapsed;
        CreatePlaylistNameBox.Visibility = Visibility.Collapsed;
        CreatePlaylistNameBox.Text = string.Empty;
        CreatePlaylistNameError.Visibility = Visibility.Collapsed;
        CreatePlaylistButton.Visibility = Visibility.Visible;
        CancelPendingPlaylistClick();
        try
        {
            var snapshot = await RunPlaylistStoreOperationAsync(
                () => _playlistStore.LoadFolderAsync(folder, scanCancellation.Token),
                scanCancellation.Token);
            if (scanCancellation.IsCancellationRequested || _playlist != playlist)
                return;

            var activeMemberPaths = snapshot.ActivePlaylistId is null
                ? null
                : await Task.Run(() => new HashSet<string>(
                    snapshot.ActiveRelativePaths.Select(path => PlaylistStore.GetAbsolutePath(folder, path)),
                    StringComparer.OrdinalIgnoreCase), scanCancellation.Token);
            if (scanCancellation.IsCancellationRequested || _playlist != playlist)
                return;

            _activePlaylistId = snapshot.ActivePlaylistId;
            _activePlaylistMemberPaths = activeMemberPaths;
            playlist.SetActivePlaylist(activeMemberPaths, _settings.PlaylistDepletionBehavior);
            _playlistStoreAvailable = true;
            UpdatePlaylistEntries(snapshot.Playlists, _activePlaylistId);
        }
        catch (OperationCanceledException) when (scanCancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception) when (IsPlaylistStoreException(exception))
        {
            if (scanCancellation.IsCancellationRequested)
                return;

            playlist.SetActivePlaylist(null, _settings.PlaylistDepletionBehavior);
            await ShowPlaylistStorageErrorAsync(exception);
        }
        UpdatePlaylistControls();
        UpdateQueuePreview();
        ImageView.Source = null;
        StopVideoProgress();
        VideoView.Stop();
        VideoView.Source = null;
        var reader = MediaDiscovery.Stream(folder, scanCancellation.Token, startFile is null);
        var pending = new List<MediaItem>();
        var started = false;

        await foreach (var item in reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (scanCancellation.IsCancellationRequested)
                return;
            pending.Add(item);
            var isRequestedItem = startFile is not null &&
                string.Equals(item.Path, startFile, StringComparison.OrdinalIgnoreCase);
            var belongsToStartupPlaylist = _activePlaylistId is null ||
                _activePlaylistMemberPaths?.Contains(item.Path) == true;
            if (!started &&
                (startFile is not null ? isRequestedItem : belongsToStartupPlaylist))
            {
                var initialItems = pending.ToArray();
                pending.Clear();
                var first = await Dispatcher.InvokeAsync(() =>
                {
                    if (_playlist != playlist || scanCancellation.IsCancellationRequested)
                        return null;

                    playlist.AddItems(initialItems);
                    UpdateItemCounter();
                    return startFile is null ? playlist.StartAt(item.Path) : playlist.StartAt(startFile);
                });
                if (first is not null)
                {
                    started = true;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        EmptyState.Visibility = Visibility.Collapsed;
                        ShowItem(first);
                    });
                }
            }
            else if (started && pending.Count >= DiscoveryBatchSize)
            {
                var batch = pending.ToArray();
                pending.Clear();
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_playlist != playlist || scanCancellation.IsCancellationRequested)
                        return;

                    playlist.AddItems(batch);
                    UpdateItemCounter();
                    RequestQueuePreviewUpdate();
                });
            }
        }

        if (scanCancellation.IsCancellationRequested)
            return;
        if (pending.Count > 0)
        {
            var batch = pending.ToArray();
            await Dispatcher.InvokeAsync(() =>
            {
                if (_playlist != playlist || scanCancellation.IsCancellationRequested)
                    return;

                playlist.AddItems(batch);
                UpdateItemCounter();
                RequestQueuePreviewUpdate();
            });
        }
        if (!started)
        {
            var first = await Dispatcher.InvokeAsync(() =>
            {
                if (_playlist != playlist || scanCancellation.IsCancellationRequested)
                    return null;

                return startFile is null && _activePlaylistId is not null
                    ? playlist.Next()
                    : startFile is null
                        ? playlist.StartRandom()
                        : playlist.StartAt(startFile);
            });
            if (first is not null)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    EmptyState.Visibility = Visibility.Collapsed;
                    ShowItem(first);
                });
            }
            else
                await Dispatcher.InvokeAsync(() => ShowMessage(
                    _activePlaylistId is not null &&
                    _settings.PlaylistDepletionBehavior == PlaylistDepletionBehavior.LoopFromBeginning
                        ? "EmptyPlaylistMessage"
                        : "NoMediaMessage"));
        }
    }

    private void UpdatePlaylistEntries(IEnumerable<PlaylistSummary> playlists, Guid? activePlaylistId)
    {
        _playlistEntries.Clear();
        foreach (var playlist in playlists.OrderBy(
                     item => item.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            _playlistEntries.Add(new PlaylistUiEntry(playlist)
            {
                IsActive = playlist.Id == activePlaylistId,
                DeleteToolTip = Localization.Get("DeletePlaylist")
            });
        }

        PlaylistList.SelectedItem = _playlistEntries.FirstOrDefault(item => item.Id == activePlaylistId);
        if (!_editingActivePlaylistName)
            ActivePlaylistName.Text = GetActivePlaylistName();
        UpdatePlaylistControls();
    }

    private string GetActivePlaylistName() =>
        _activePlaylistId is { } id
            ? _playlistEntries.FirstOrDefault(item => item.Id == id)?.Name
                ?? Localization.Get("NoPlaylistSelected")
            : Localization.Get("NoPlaylistSelected");

    private void UpdatePlaylistControls()
    {
        if (PlaylistPanel is null)
            return;

        PlaylistButton.IsEnabled = _rootFolder is not null;
        StarButton.IsEnabled = _rootFolder is not null &&
            _playlistStoreAvailable &&
            _playlist?.Current is not null;
        PlaylistStorageUnavailableText.Text = Localization.Get("PlaylistStorageUnavailable");
        PlaylistStorageUnavailableText.Visibility =
            _rootFolder is not null && !_playlistStoreAvailable
                ? Visibility.Visible
                : Visibility.Collapsed;
        CreatePlaylistButton.IsEnabled = _playlistStoreAvailable;
        PlaylistList.IsEnabled = _playlistStoreAvailable;
        if (!_editingActivePlaylistName)
            ActivePlaylistName.Text = GetActivePlaylistName();

        var isMember = _activePlaylistId is not null &&
            _playlist?.Current is { } current &&
            _activePlaylistMemberPaths?.Contains(current.Path) == true;
        SetButtonIcon(
            StarButton,
            isMember ? "\uE735" : "\uE734",
            Localization.Get(isMember
                ? "RemoveFromActivePlaylist"
                : _activePlaylistId is null
                    ? "AddToAnyPlaylist"
                    : "AddToActivePlaylist"));
        PlaylistSearchBox.ToolTip = Localization.Get("PlaylistSearch");
        AutomationProperties.SetName(PlaylistSearchBox, Localization.Get("PlaylistSearch"));
        AutomationProperties.SetName(PlaylistMembershipMenu, Localization.Get("PlaylistChooser"));
        CreatePlaylistFromChooserButton.Content = Localization.Get("CreatePlaylistFromChooser");
        PlaylistChooserEmptyText.Text = Localization.Get("NoPlaylists");
        PlaylistChooserNoMatchesText.Text = Localization.Get("NoMatchingPlaylists");
    }

    private void UpdatePlaylistListHeight() =>
        PlaylistList.MaxHeight = Math.Max(0, ActualHeight * 0.3);

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdatePlaylistListHeight();

    private async Task ShowPlaylistStorageErrorAsync(Exception exception)
    {
        var playlist = _playlist;
        _playlistStoreAvailable = false;
        _activePlaylistId = null;
        _activePlaylistMemberPaths = null;
        if (playlist is not null)
            await playlist.SetActivePlaylistAsync(null, _settings.PlaylistDepletionBehavior);
        if (_playlist != playlist)
            return;

        UpdatePlaylistSelection();
        UpdateItemCounter();
        UpdateQueuePreview();
        PreloadUpcoming();
        Debug.WriteLine($"Playlist database error: {exception}");
        ShowToast(
            Localization.Get("PlaylistStorageError"),
            $"{Localization.Get("PlaylistStorageFallback")}\n{exception.Message}");
        UpdatePlaylistControls();
    }

    private static bool IsPlaylistStoreException(Exception exception) =>
        exception is SqliteException or CryptographicException or IOException or
            UnauthorizedAccessException or InvalidOperationException or ArgumentException;

    private static string GetPlaylistNameError(PlaylistNameException exception) =>
        Localization.Get(exception.Error switch
        {
            PlaylistNameError.Empty => "PlaylistNameEmpty",
            PlaylistNameError.TooLong => "PlaylistNameTooLong",
            _ => "PlaylistNameDuplicate"
        });

    private void FolderMonitor_MediaAdded(MediaItem item) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_playlist is null || !File.Exists(item.Path))
                return;
            _playlist.AddItems([item]);
            UpdateItemCounter();
            UpdateQueuePreview();
            PreloadUpcoming();
        });

    private void FolderMonitor_MediaRemoved(string path) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_playlist is null)
                return;
            var currentRemoved = _playlist.RemoveItems([path]);
            _imagePreloader.Clear();
            UpdateItemCounter();
            UpdateQueuePreview();
            if (currentRemoved)
                GoNext();
        });

    private async void ShowItem(MediaItem item, bool preservePlaybackState = false)
    {
        var transitionVersion = ++_transitionVersion;
        _playbackCancellation?.Cancel();
        StopGif();
        _playbackCancellation = new CancellationTokenSource();
        var preservePause = preservePlaybackState && _paused;
        _playbackAdvanceGate = new PlaybackAdvanceGate(preservePause);
        _paused = preservePause;
        SetButtonIcon(PauseButton, _paused ? "\uE768" : "\uE769",
            Localization.Get(_paused ? "Resume" : "Pause"));
        _currentVideoAudible = false;
        SetButtonIcon(AudioButton, "\uE74F", Localization.Get("Unmute"));
        var relativePath = _rootFolder is null ? item.Path : Path.GetRelativePath(_rootFolder, item.Path);
        PathBanner.Text = relativePath.Replace('\\', '/').Replace("/", " / ");
        var mediaName = Localization.Get("MediaName",
            Localization.Get(item.Kind == MediaKind.Image ? "Image" : "Video"), Path.GetFileName(item.Path));
        AutomationProperties.SetName(ImageView, mediaName);
        AutomationProperties.SetName(VideoView, mediaName);
        UpdateItemCounter();
        UpdateQueuePreview();
        UpdatePlaylistControls();
        if (item.Kind == MediaKind.Image)
        {
            VideoView.Stop();
            VideoView.Visibility = Visibility.Collapsed;
            StopVideoProgress();
            try
            {
                if (string.Equals(Path.GetExtension(item.Path), ".gif", StringComparison.OrdinalIgnoreCase))
                {
                    var animation = await Task.Run(() => DecodeGif(item.Path));
                    if (_playbackCancellation.IsCancellationRequested)
                        return;
                    if (animation.Frames.Count == 0)
                        throw new NotSupportedException();
                    _gifFrames = animation.Frames;
                    _gifDelays = animation.Delays;
                    _gifLoopCount = animation.LoopCount;
                    _gifCompletedLoops = 0;
                    _gifFrameIndex = 0;
                    ShowImage(animation.Frames[0], transitionVersion);
                    StartGifTimer();
                    return;
                }

                var image = await _imagePreloader.GetAsync(item.Path, _playbackCancellation.Token);
                if (_playbackCancellation.IsCancellationRequested)
                    return;
                ShowImage(image, transitionVersion);
                _ = WaitThenNext(_playbackCancellation.Token);
                PreloadUpcoming();
            }

            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                or ArgumentException or InvalidOperationException or FileFormatException or InvalidDataException)
            {
                ShowAccessToast(item.Path, ex);
                GoNext();
            }
            catch (OperationCanceledException)
            {
            }
        }
        else
        {
            ImageView.Visibility = Visibility.Collapsed;
            ResetImageTransition();
            VideoView.Visibility = Visibility.Visible;
            StopVideoProgress();
            VideoView.Source = new Uri(item.Path);
            VideoView.Volume = 0;
            VideoView.Play();
            if (preservePause)
                VideoView.Pause();
            _videoProgressTimer.Start();
            AnimateTransition(VideoView);
            PreloadUpcoming();
        }
        if (!preservePause)
        {
            SetButtonIcon(PauseButton, "\uE769", Localization.Get("Pause"));
            _paused = false;
        }
        RequestQueuePreviewUpdate();
    }

    private sealed record GifAnimation(
        IReadOnlyList<BitmapSource> Frames,
        IReadOnlyList<TimeSpan> Delays,
        int LoopCount);

    private static GifAnimation DecodeGif(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        var sourceFrames = decoder.Frames;
        if (sourceFrames.Count == 0)
            return new GifAnimation([], [], 0);

        var width = ReadGifMetadata(sourceFrames[0], "/logscrdesc/Width");
        var height = ReadGifMetadata(sourceFrames[0], "/logscrdesc/Height");
        if (width == 0) width = sourceFrames.Max(frame => frame.PixelWidth);
        if (height == 0) height = sourceFrames.Max(frame => frame.PixelHeight);

        var canvas = new byte[width * height * 4];
        var result = new List<BitmapSource>(sourceFrames.Count);
        var delays = new List<TimeSpan>(sourceFrames.Count);
        var loopCount = ReadGifMetadata(sourceFrames[0], "/appext/data/"); 

        foreach (var frame in sourceFrames)
        {
            var left = ReadGifMetadata(frame, "/imgdesc/Left");
            var top = ReadGifMetadata(frame, "/imgdesc/Top");
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
            converted.CopyPixels(pixels, frame.PixelWidth * 4, 0);
            var before = (byte[])canvas.Clone();

            for (var y = 0; y < frame.PixelHeight; y++)
            {
                for (var x = 0; x < frame.PixelWidth; x++)
                {
                    var destinationX = left + x;
                    var destinationY = top + y;
                    if (destinationX < 0 || destinationX >= width || destinationY < 0 || destinationY >= height)
                        continue;
                    var sourceIndex = (y * frame.PixelWidth + x) * 4;
                    if (pixels[sourceIndex + 3] == 0)
                        continue;
                    var destinationIndex = (destinationY * width + destinationX) * 4;
                    Buffer.BlockCopy(pixels, sourceIndex, canvas, destinationIndex, 4);
                }
            }

            var composed = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            composed.WritePixels(new Int32Rect(0, 0, width, height), canvas, width * 4, 0);
            composed.Freeze();
            result.Add(composed);
            var delay = ReadGifMetadata(frame, "/grctlext/Delay");
            delays.Add(TimeSpan.FromMilliseconds(Math.Max(10, delay * 10)));

            switch (ReadGifMetadata(frame, "/grctlext/Disposal"))
            {
                case 2:
                    ClearRect(canvas, width, height, left, top, frame.PixelWidth, frame.PixelHeight);
                    break;
                case 3:
                    canvas = before;
                    break;
            }
        }

        return new GifAnimation(result, delays, loopCount);
    }

    private static int ReadGifMetadata(BitmapFrame frame, string query)
    {
        if (frame.Metadata is BitmapMetadata metadata &&
            metadata.ContainsQuery(query))
        {
            var value = metadata.GetQuery(query);
            return value switch
            {
                byte number => number,
                ushort number => number,
                short number => number,
                uint number => (int)number,
                _ => 0
            };
        }
        return 0;
    }

    private static void ClearRect(byte[] canvas, int width, int height, int left, int top, int rectWidth, int rectHeight)
    {
        for (var y = Math.Max(0, top); y < Math.Min(height, top + rectHeight); y++)
        {
            var start = (y * width + Math.Max(0, left)) * 4;
            var length = (Math.Min(width, left + rectWidth) - Math.Max(0, left)) * 4;
            if (length > 0)
                Array.Clear(canvas, start, length);
        }
    }

    private void StartGifTimer()
    {
        _gifTimer = new DispatcherTimer { Interval = _gifDelays?[0] ?? TimeSpan.FromMilliseconds(100) };
        _gifTimer.Tick += GifTimer_Tick;
        _gifTimer.Start();
    }

    private void GifTimer_Tick(object? sender, EventArgs e)
    {
        if (_paused || _gifFrames is null || _gifFrames.Count == 0)
            return;
        _gifFrameIndex++;
        if (_gifFrameIndex >= _gifFrames.Count)
        {
            _gifFrameIndex = 0;
            _gifCompletedLoops++;
            var requiredLoops = _gifLoopCount == 0 ? 1 : _gifLoopCount + 1;
            if (_gifCompletedLoops >= requiredLoops)
            {
                GoNext();
                return;
            }
        }
        ImageView.Source = _gifFrames[_gifFrameIndex];
        if (_gifTimer is not null)
            _gifTimer.Interval = _gifDelays?[_gifFrameIndex] ?? TimeSpan.FromMilliseconds(100);
    }

    private void StopGif()
    {
        if (_gifTimer is not null)
        {
            _gifTimer.Stop();
            _gifTimer.Tick -= GifTimer_Tick;
            _gifTimer = null;
        }
        _gifFrames = null;
        _gifDelays = null;
        _gifLoopCount = 0;
        _gifCompletedLoops = 0;
        _gifFrameIndex = 0;
    }

    private void PreloadUpcoming()
    {
        if (_settings.PreloadEnabled && _playlist is not null)
            _imagePreloader.Preload(_playlist.PreloadCandidates(_settings.PreloadCount));
    }

    private void QueuePreviewPanel_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateQueuePreview();

    private void RequestQueuePreviewUpdate()
    {
        _previewRefreshTimer.Stop();
        _previewRefreshTimer.Start();
    }

    private void Controls_SizeChanged(object sender, SizeChangedEventArgs e) =>
        QueuePreviewHost.Margin = new Thickness(0, 0, 0, e.NewSize.Height);

    private void UpdateQueuePreview()
    {
        _previewThumbnailCancellation?.Cancel();
        _previewThumbnailCancellation?.Dispose();
        _previewThumbnailCancellation = new CancellationTokenSource();
        var cancellationToken = _previewThumbnailCancellation.Token;
        QueuePreviewItems.Children.Clear();
        var generation = ++_previewGeneration;
        UpdateQueueToggleButton();
        if (!_settings.QueuePreviewVisible)
        {
            QueuePreviewPanel.Visibility = Visibility.Collapsed;
            QueueToggleButton.IsEnabled = _playlist?.TotalCount >= 2;
            QueuePreviousButton.IsEnabled = false;
            QueueNextButton.IsEnabled = false;
            return;
        }

        QueuePreviewPanel.Visibility = Visibility.Visible;
        if (_playlist?.Current is not { } current || _playlist.TotalCount < 2)
        {
            QueuePreviewPanel.Visibility = Visibility.Collapsed;
            QueueToggleButton.IsEnabled = false;
            QueuePreviousButton.IsEnabled = false;
            QueueNextButton.IsEnabled = false;
            return;
        }

        QueueToggleButton.IsEnabled = true;
        var width = QueuePreviewPanel.ActualWidth > 0
            ? QueuePreviewPanel.ActualWidth
            : (Root.ActualWidth > 0 ? Root.ActualWidth : ActualWidth);
        var available = Math.Max(0, width - 112);
        var pairsThatFit = (int)Math.Floor(
            (available - PreviewSelectedWidth) / (2 * (PreviewItemWidth + PreviewGap)));
        var previous = _playlist.PreviewPreviousItems(Math.Max(0, pairsThatFit));
        var upcoming = _playlist.PreviewUpcomingItems(Math.Max(0, pairsThatFit));

        QueueToggleButton.IsEnabled = previous.Count > 0 || upcoming.Count > 0;
        var position = _playlist.CurrentPosition;
        if (upcoming.Count > previous.Count)
            AddPreviewSpacer((upcoming.Count - previous.Count) * (PreviewItemWidth + PreviewGap));

        for (var index = previous.Count - 1; index >= 0; index--)
        {
            var item = previous[index];
            AddPreviewButton(item, selected: false, position - index - 1, generation, cancellationToken);
        }

        AddPreviewButton(current, selected: true, position, generation, cancellationToken);

        for (var index = 0; index < upcoming.Count; index++)
            AddPreviewButton(upcoming[index], selected: false, position + index + 1, generation,
                cancellationToken);

        if (previous.Count > upcoming.Count)
            AddPreviewSpacer((previous.Count - upcoming.Count) * (PreviewItemWidth + PreviewGap));

        if (QueuePreviewItems.Children[^1] is Button lastButton)
            lastButton.Margin = new Thickness(0);
        QueuePreviousButton.IsEnabled = previous.Count > 0 && _playlist.CanGoBack;
        QueueNextButton.IsEnabled = upcoming.Count > 0;
    }

    private void AddPreviewSpacer(double width) =>
        QueuePreviewItems.Children.Add(new Border { Width = width, IsHitTestVisible = false });

    private void AddPreviewButton(
        MediaItem item,
        bool selected,
        int position,
        int generation,
        CancellationToken cancellationToken)
    {
        var image = new WpfImage
        {
            Stretch = Stretch.Uniform,
            Source = null,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        var fallback = new TextBlock
        {
            Text = item.Kind == MediaKind.Video ? "\uE768" : "\uE91B",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = selected ? 25 : 20,
            Foreground = WpfBrushes.White,
            Opacity = 0.8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        var content = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x2A, 0x2A, 0x32))
        };
        content.Children.Add(image);
        content.Children.Add(fallback);
        if (item.Kind == MediaKind.Video)
            content.Children.Add(new TextBlock
            {
                Text = "\uE768",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = selected ? 25 : 20,
                Foreground = WpfBrushes.White,
                Opacity = 0.8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            });

        var baseBorderBrush = selected
            ? WpfBrushes.White
            : new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF));
        var previewBorder = new Border
        {
            Background = WpfBrushes.Black,
            BorderBrush = baseBorderBrush,
            BorderThickness = new Thickness(selected ? 2 : 1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = content
        };
        var button = new Button
        {
            Style = (Style)Root.FindResource("PreviewButton"),
            Width = selected ? PreviewSelectedWidth : PreviewItemWidth,
            Height = selected ? PreviewSelectedHeight : PreviewItemHeight,
            Margin = new Thickness(0, 0, PreviewGap, 0),
            Padding = new Thickness(0),
            Content = previewBorder,
            Background = WpfBrushes.Transparent,
            BorderBrush = WpfBrushes.Transparent,
            BorderThickness = new Thickness(0),
            Focusable = true,
            Tag = item
        };
        var filename = Path.GetFileName(item.Path);
        AutomationProperties.SetName(button, Localization.Get("QueuePosition", Math.Max(1, position), filename));
        AutomationProperties.SetHelpText(button, filename);
        button.Click += QueuePreviewItem_Click;
        button.MouseEnter += (_, _) => previewBorder.BorderBrush = WpfBrushes.White;
        button.MouseLeave += (_, _) => previewBorder.BorderBrush = baseBorderBrush;
        QueuePreviewItems.Children.Add(button);

        if (_previewThumbnails.TryGetValue(item.Path, out var thumbnail))
        {
            image.Source = thumbnail;
            fallback.Visibility = Visibility.Collapsed;
            SizePreviewBorder(previewBorder, thumbnail, selected);
        }
        else
            _ = LoadPreviewThumbnailAsync(
                item, image, fallback, previewBorder, selected, generation, cancellationToken);
    }

    private async Task LoadPreviewThumbnailAsync(
        MediaItem item,
        WpfImage target,
        TextBlock fallback,
        Border previewBorder,
        bool selected,
        int generation,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            BitmapSource? thumbnail = item.Kind == MediaKind.Video
                ? await Task.Run(() => ShellThumbnail.Load(item.Path, 256, 160), cancellationToken)
                : await _imagePreloader.GetAsync(item.Path, cancellationToken);
            if (thumbnail is null)
                return;

            _previewThumbnails[item.Path] = thumbnail;
            await Dispatcher.InvokeAsync(() =>
            {
                if (generation != _previewGeneration || cancellationToken.IsCancellationRequested)
                    return;
                target.Source = thumbnail;
                fallback.Visibility = Visibility.Collapsed;
                SizePreviewBorder(previewBorder, thumbnail, selected);
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            // A missing or unsupported preview keeps its clickable fallback.
        }
    }

    private static void SizePreviewBorder(Border border, BitmapSource thumbnail, bool selected)
    {
        var maxWidth = selected ? PreviewSelectedWidth : PreviewItemWidth;
        var maxHeight = selected ? PreviewSelectedHeight : PreviewItemHeight;
        var aspectRatio = (double)thumbnail.PixelWidth / thumbnail.PixelHeight;
        var width = maxWidth;
        var height = width / aspectRatio;
        if (height > maxHeight)
        {
            height = maxHeight;
            width = height * aspectRatio;
        }

        border.Width = Math.Max(1, width);
        border.Height = Math.Max(1, height);
    }

    private void QueuePreviewItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MediaItem item } ||
            _playlist?.JumpTo(item.Path) is not { } target)
            return;

        ShowItem(target, preservePlaybackState: true);
    }

    private void QueuePrevious_Click(object sender, RoutedEventArgs e)
    {
        if (_playlist?.CanGoBack == true)
            GoPrevious();
    }

    private void QueueNext_Click(object sender, RoutedEventArgs e)
    {
        if (_playlist?.PreviewUpcomingItems(1).Count > 0)
            GoNext();
    }

    private async Task WaitThenNext(CancellationToken token)
    {
        try
        {
            var remaining = TimeSpan.FromSeconds(Math.Max(1, _settings.ImageDurationSeconds));
            while (remaining > TimeSpan.Zero)
            {
                await _playbackAdvanceGate.WaitUntilResumedAsync(token);
                var started = Stopwatch.GetTimestamp();
                var interval = remaining > TimeSpan.FromMilliseconds(50)
                    ? TimeSpan.FromMilliseconds(50)
                    : remaining;
                await Task.Delay(interval, token);
                remaining -= Stopwatch.GetElapsedTime(started);
            }

            await _playbackAdvanceGate.WaitUntilResumedAsync(token);
            if (!token.IsCancellationRequested) Dispatcher.Invoke(GoNext);
        }
        catch (TaskCanceledException) { }
    }

    private void GoNext()
    {
        if (_playlist?.Next() is { } next)
        {
            ShowItem(next);
            return;
        }

        if (_playlist?.Current is not null)
            return;

        StopGif();
        StopVideoProgress();
        VideoView.Stop();
        VideoView.Source = null;
        ResetImageTransition();
        ImageView.Source = null;
        ImageView.Visibility = Visibility.Collapsed;
        VideoView.Visibility = Visibility.Collapsed;
        ShowMessage("NoMediaMessage");
    }

    private void GoPrevious()
    {
        if (_playlist?.Previous() is { } previous) ShowItem(previous);
    }

    private void TogglePause()
    {
        _paused = !_paused;
        if (_paused)
            _playbackAdvanceGate.Pause();
        else
            _playbackAdvanceGate.Resume();
        if (VideoView.Visibility == Visibility.Visible)
        {
            if (_paused) VideoView.Pause(); else VideoView.Play();
        }
        foreach (var animation in _kenBurnsAnimations)
        {
            if (_paused) animation.Clock.Controller?.Pause();
            else animation.Clock.Controller?.Resume();
        }
        SetButtonIcon(PauseButton, _paused ? "\uE768" : "\uE769",
            Localization.Get(_paused ? "Resume" : "Pause"));
    }

    private void ToggleMediaFilter()
    {
        _settings.MediaFilter = _settings.MediaFilter switch
        {
            MediaFilter.Images => MediaFilter.Videos,
            MediaFilter.Videos => MediaFilter.Both,
            _ => MediaFilter.Images
        };
        _settings.Save();
        UpdateVideoToggle();
        _playlist?.SetOptions(_settings.Order, _settings.MediaFilter, _settings.Direction);
        UpdateItemCounter();
        UpdatePlaylistControls();
        if (_playlist?.Current is { } current &&
            !IsIncluded(current.Kind, _settings.MediaFilter))
            GoNext();
    }

    private void SetFullscreen(bool enabled)
    {
        WindowStyle = enabled ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        WindowState = enabled ? WindowState.Maximized : WindowState.Normal;
        _settings.StartFullscreen = enabled;
        _settings.Save();
        UpdateFullscreenButton(enabled);
    }

    private void UpdateFullscreenButton(bool isFullscreen)
    {
        SetButtonIcon(FullscreenButton,
            isFullscreen ? "\uE73F" : "\uE740",
            Localization.Get(isFullscreen ? "ExitFullscreen" : "Fullscreen"));
    }

    private void AnimateTransition(UIElement element)
    {
        if (_settings.Transition != TransitionMode.Fade) return;
        element.Opacity = 0;
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1,
            TimeSpan.FromSeconds(Math.Max(0.05, _settings.FadeDurationSeconds))));
    }

    private void ShowImage(ImageSource image, int transitionVersion)
    {
        if (!IsLayeredTransition(_settings.Transition) ||
            ImageView.Visibility != Visibility.Visible ||
            ImageView.Source is null)
        {
            ResetImageTransition();
            ImageView.Source = image;
            ImageView.Visibility = Visibility.Visible;
            if (_settings.Transition == TransitionMode.KenBurns)
                AnimateKenBurns(ImageView, transitionVersion);
            else
                AnimateTransition(ImageView);
            return;
        }

        PrepareLayeredTransition();
        var width = Root.ActualWidth > 0 ? Root.ActualWidth : ActualWidth;
        var outgoingTransform = new TranslateTransform();
        var incomingTransform = new TranslateTransform(width, 0);
        ImageView.RenderTransform = outgoingTransform;
        IncomingImageView.RenderTransform = incomingTransform;
        IncomingImageView.Source = image;
        IncomingImageView.Visibility = Visibility.Visible;

        var duration = TimeSpan.FromSeconds(Math.Max(0.05, _settings.FadeDurationSeconds));
        EventHandler completed = (_, _) =>
        {
            if (transitionVersion != _transitionVersion)
                return;

            ImageView.Source = IncomingImageView.Source;
            ImageView.Visibility = Visibility.Visible;
            ResetImageTransition();
        };
        switch (_settings.Transition)
        {
            case TransitionMode.Slide:
            {
                var incomingAnimation = new DoubleAnimation(width, 0, duration);
                incomingAnimation.Completed += completed;
                incomingTransform.BeginAnimation(TranslateTransform.XProperty, incomingAnimation);
                outgoingTransform.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(0, -width, duration));
                break;
            }
            case TransitionMode.Cover:
            {
                var incomingAnimation = new DoubleAnimation(width, 0, duration);
                incomingAnimation.Completed += completed;
                incomingTransform.BeginAnimation(TranslateTransform.XProperty, incomingAnimation);
                break;
            }
            case TransitionMode.Crossfade:
            {
                ImageView.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, duration));
                var incomingAnimation = new DoubleAnimation(0, 1, duration);
                incomingAnimation.Completed += completed;
                IncomingImageView.BeginAnimation(OpacityProperty, incomingAnimation);
                break;
            }
            case TransitionMode.Zoom:
            {
                ImageView.RenderTransform = new ScaleTransform(1, 1);
                IncomingImageView.RenderTransform = new ScaleTransform(0.9, 0.9);
                ImageView.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(1, 1.1, duration));
                ImageView.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty,
                    new DoubleAnimation(1, 1.1, duration));
                var incomingScaleX = new DoubleAnimation(0.9, 1, duration);
                incomingScaleX.Completed += completed;
                IncomingImageView.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, incomingScaleX);
                IncomingImageView.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty,
                    new DoubleAnimation(0.9, 1, duration));
                ImageView.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, duration));
                IncomingImageView.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration));
                break;
            }
            case TransitionMode.BlurDissolve:
            {
                var outgoingBlur = new BlurEffect();
                var incomingBlur = new BlurEffect { Radius = 12 };
                ImageView.Effect = outgoingBlur;
                IncomingImageView.Effect = incomingBlur;
                outgoingBlur.BeginAnimation(BlurEffect.RadiusProperty, new DoubleAnimation(0, 12, duration));
                incomingBlur.BeginAnimation(BlurEffect.RadiusProperty,
                    new DoubleAnimation(12, 0, duration));
                ImageView.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, duration));
                var incomingAnimation = new DoubleAnimation(0, 1, duration);
                incomingAnimation.Completed += completed;
                IncomingImageView.BeginAnimation(OpacityProperty, incomingAnimation);
                break;
            }
        }
    }

    private void ResetImageTransition()
    {
        StopKenBurns();
        ImageView.BeginAnimation(OpacityProperty, null);
        IncomingImageView.BeginAnimation(OpacityProperty, null);
        ImageView.Opacity = 1;
        IncomingImageView.Opacity = 1;
        ImageView.Effect = null;
        IncomingImageView.Effect = null;
        ImageView.RenderTransform = Transform.Identity;
        IncomingImageView.RenderTransform = Transform.Identity;
        IncomingImageView.Source = null;
        IncomingImageView.Visibility = Visibility.Collapsed;
    }

    private void PrepareLayeredTransition()
    {
        StopKenBurns();
        ImageView.BeginAnimation(OpacityProperty, null);
        IncomingImageView.BeginAnimation(OpacityProperty, null);
        ImageView.Opacity = 1;
        IncomingImageView.Opacity = 1;
        ImageView.Effect = null;
        IncomingImageView.Effect = null;
        ImageView.RenderTransform = Transform.Identity;
        IncomingImageView.RenderTransform = Transform.Identity;
    }

    private static bool IsLayeredTransition(TransitionMode transition) =>
        transition is TransitionMode.Slide or TransitionMode.Crossfade or TransitionMode.Zoom
            or TransitionMode.Cover or TransitionMode.BlurDissolve;

    private void AnimateKenBurns(FrameworkElement element, int transitionVersion)
    {
        StopKenBurns();
        var scale = new ScaleTransform(1, 1);
        var translate = new TranslateTransform();
        var transforms = new TransformGroup();
        transforms.Children.Add(scale);
        transforms.Children.Add(translate);
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = transforms;

        var duration = TimeSpan.FromSeconds(Math.Max(1, _settings.ImageDurationSeconds));
        var direction = transitionVersion % 2 == 0 ? 1 : -1;
        AddKenBurnsAnimation(scale, ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1, 1.12, duration));
        AddKenBurnsAnimation(scale, ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1, 1.12, duration));
        AddKenBurnsAnimation(translate, TranslateTransform.XProperty,
            new DoubleAnimation(-18 * direction, 18 * direction, duration));
        AddKenBurnsAnimation(translate, TranslateTransform.YProperty,
            new DoubleAnimation(10 * direction, -10 * direction, duration));
    }

    private void AddKenBurnsAnimation(
        Animatable target,
        DependencyProperty property,
        DoubleAnimation animation)
    {
        var clock = animation.CreateClock();
        target.ApplyAnimationClock(property, clock);
        _kenBurnsAnimations.Add((target, property, clock));
        if (_paused)
            clock.Controller?.Pause();
    }

    private void StopKenBurns()
    {
        foreach (var animation in _kenBurnsAnimations)
        {
            animation.Target.ApplyAnimationClock(animation.Property, null);
            animation.Clock.Controller?.Remove();
        }
        _kenBurnsAnimations.Clear();
    }

    private void ShowMessage(string localizationKey)
    {
        _emptyMessageKey = localizationKey;
        EmptyMessage.Text = Localization.Get(localizationKey);
        EmptyState.Visibility = Visibility.Visible;
    }

    private void ApplyLocalization()
    {
        Title = Localization.Get("Title");
        ChooseFolderButton.Content = Localization.Get("ChooseFolder");
        ChooseFolderSettingsButton.Content = Localization.Get("ChooseFolder");
        CloseSettingsButton.Content = Localization.Get("Close");
        VersionLabel.Text = $"{Localization.Get("Version")}: {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}";
        SettingsButton.ToolTip = Localization.Get("Settings");
        AutomationProperties.SetName(SettingsButton, Localization.Get("Settings"));
        PlaylistButton.ToolTip = Localization.Get("PlaylistButton");
        AutomationProperties.SetName(PlaylistButton, Localization.Get("PlaylistButton"));
        SettingsTitle.Text = Localization.Get("Settings");
        ImageDurationLabel.Text = Localization.Get("ImageDuration");
        DurationBox.SetValue(AutomationProperties.NameProperty, Localization.Get("ImageDurationAutomation"));
        PlaylistDepletionLabel.Text = Localization.Get("PlaylistDepletion");
        PlaylistDepletionBox.SetValue(AutomationProperties.NameProperty, Localization.Get("PlaylistDepletion"));
        LoopPlaylistItem.Content = Localization.Get("LoopPlaylist");
        ContinueWithUnlistedItem.Content = Localization.Get("ContinueWithUnlisted");
        PlaybackOrderLabel.Text = Localization.Get("PlaybackOrder");
        OrderBox.SetValue(AutomationProperties.NameProperty, Localization.Get("PlaybackOrder"));
        FilenameOrderItem.Content = Localization.Get("FilenameOrder");
        CreationDateOrderItem.Content = Localization.Get("CreationDateOrder");
        RandomShuffleItem.Content = Localization.Get("RandomShuffle");
        SortDirectionLabel.Text = Localization.Get("SortDirection");
        DirectionBox.SetValue(AutomationProperties.NameProperty, Localization.Get("SortDirection"));
        AscendingItem.Content = Localization.Get("Ascending");
        DescendingItem.Content = Localization.Get("Descending");
        TransitionLabel.Text = Localization.Get("Transition");
        TransitionBox.SetValue(AutomationProperties.NameProperty, Localization.Get("Transition"));
        InstantSwitchItem.Content = Localization.Get("InstantSwitch");
        SimpleFadeItem.Content = Localization.Get("SimpleFade");
        SlideItem.Content = Localization.Get("Slide");
        KenBurnsItem.Content = Localization.Get("KenBurns");
        CrossfadeItem.Content = Localization.Get("Crossfade");
        ZoomItem.Content = Localization.Get("Zoom");
        CoverItem.Content = Localization.Get("Cover");
        BlurDissolveItem.Content = Localization.Get("BlurDissolve");
        FadeDurationLabel.Text = Localization.Get("FadeDuration");
        FadeBox.SetValue(AutomationProperties.NameProperty, Localization.Get("FadeDurationAutomation"));
        PreloadBox.Content = Localization.Get("Preload");
        ExcludeFromCaptureBox.Content = Localization.Get("ExcludeFromCapture");
        ExcludeFromCaptureBox.SetValue(
            AutomationProperties.NameProperty,
            Localization.Get("ExcludeFromCapture"));
        CaptureProtectionDescription.Text = Localization.Get("CaptureProtectionDescription");
        ExcludeFromCaptureBox.SetValue(
            AutomationProperties.HelpTextProperty,
            Localization.Get("CaptureProtectionDescription"));
        LanguageLabel.Text = Localization.Get("Language");
        LanguageBox.SetValue(AutomationProperties.NameProperty, Localization.Get("Language"));
        KeyboardShortcutsLabel.Text = Localization.Get("KeyboardShortcuts");
        PauseOrResumeShortcut.Text = Localization.Get("PauseOrResume");
        PreviousNextShortcut.Text = Localization.Get("PreviousNext");
        SeekShortcut.Text = Localization.Get("Seek");
        FullscreenShortcut.Text = Localization.Get("ToggleFullscreen");
        MediaShortcut.Text = Localization.Get("CycleMedia");
        MuteShortcut.Text = Localization.Get("MuteVideo");
        CloseShortcut.Text = Localization.Get("CloseSettings");
        FavoriteShortcut.Text = Localization.Get("ToggleFavoriteShortcut");
        PlaylistRenameShortcut.Text = Localization.Get("RenamePlaylistShortcut");
        RevealShortcut.Text = Localization.Get("RevealCurrent");
        QueuePreviewShortcut.Text = Localization.Get("ToggleQueuePreview");
        AccessToastDismissHint.Text = Localization.Get("PressToDismiss");
        AccessToast.SetValue(AutomationProperties.NameProperty, Localization.Get("DismissFileError"));
        VideoProgress.ToolTip = Localization.Get("VideoPosition");
        AutomationProperties.SetName(VideoPreviewPopup, Localization.Get("VideoPreview"));
        QueuePreviousButton.ToolTip = Localization.Get("PreviousPreview");
        AutomationProperties.SetName(QueuePreviousButton, Localization.Get("PreviousPreview"));
        QueueNextButton.ToolTip = Localization.Get("NextPreview");
        AutomationProperties.SetName(QueueNextButton, Localization.Get("NextPreview"));
        CreatePlaylistButton.Content = Localization.Get("CreateNewPlaylist");
        CreatePlaylistButton.SetValue(AutomationProperties.NameProperty, Localization.Get("CreateNewPlaylist"));
        CreatePlaylistNameBox.SetValue(AutomationProperties.NameProperty, Localization.Get("PlaylistName"));
        ActivePlaylistNameEditor.SetValue(AutomationProperties.NameProperty, Localization.Get("PlaylistName"));
        PlaylistSearchBox.ToolTip = Localization.Get("PlaylistSearch");
        AutomationProperties.SetName(PlaylistSearchBox, Localization.Get("PlaylistSearch"));
        AutomationProperties.SetName(PlaylistMembershipMenu, Localization.Get("PlaylistChooser"));
        CreatePlaylistFromChooserButton.Content = Localization.Get("CreatePlaylistFromChooser");
        PlaylistChooserEmptyText.Text = Localization.Get("NoPlaylists");
        PlaylistChooserNoMatchesText.Text = Localization.Get("NoMatchingPlaylists");
        PlaylistStorageUnavailableText.Text = Localization.Get("PlaylistStorageUnavailable");
        foreach (var entry in _playlistEntries)
            entry.DeleteToolTip = Localization.Get("DeletePlaylist");
        SetButtonIcon(PreviousButton, "\uE100", Localization.Get("PreviousItem"));
        SetButtonIcon(NextButton, "\uE101", Localization.Get("NextItem"));
        SetButtonIcon(RevealButton, "\uE8B7", Localization.Get("Reveal"));
        UpdateFullscreenButton(WindowStyle == WindowStyle.None);
        SetButtonIcon(AudioButton, _currentVideoAudible ? "\uE767" : "\uE74F",
            Localization.Get(_currentVideoAudible ? "Mute" : "Unmute"));
        SetButtonIcon(PauseButton, _paused ? "\uE768" : "\uE769",
            Localization.Get(_paused ? "Resume" : "Pause"));
        UpdateQueueToggleButton();
        if (_emptyMessageKey is not null)
            EmptyMessage.Text = Localization.Get(_emptyMessageKey);
        LanguageBox.SelectedIndex = Localization.Current switch
        {
            AppLanguage.German => 1,
            AppLanguage.Spanish => 2,
            _ => 0
        };
        UpdateVideoToggle();
        UpdatePlaylistControls();
    }

    private void UpdateItemCounter()
    {
        if (_playlist is null)
        {
            ItemCounter.Text = string.Empty;
            return;
        }

        ItemCounter.Text = $"{_playlist.CurrentPosition} / {_playlist.TotalCount}";
    }

    private void ApplySettingsToUi()
    {
        DurationBox.Text = _settings.ImageDurationSeconds.ToString("0.##");
        FadeBox.Text = _settings.FadeDurationSeconds.ToString("0.##");
        OrderBox.SelectedIndex = _settings.Order switch
        {
            PlaybackOrder.CreationDate => 1,
            PlaybackOrder.Random => 2,
            _ => 0
        };
        DirectionBox.SelectedIndex = _settings.Direction == SortDirection.Descending ? 1 : 0;
        PlaylistDepletionBox.SelectedIndex =
            _settings.PlaylistDepletionBehavior == PlaylistDepletionBehavior.ContinueWithUnlisted ? 1 : 0;
        TransitionBox.SelectedIndex = _settings.Transition switch
        {
            TransitionMode.Fade => 1,
            TransitionMode.Slide => 2,
            TransitionMode.KenBurns => 3,
            TransitionMode.Crossfade => 4,
            TransitionMode.Zoom => 5,
            TransitionMode.Cover => 6,
            TransitionMode.BlurDissolve => 7,
            _ => 0
        };
        PreloadBox.IsChecked = _settings.PreloadEnabled;
        ExcludeFromCaptureBox.IsChecked = _settings.ExcludeFromCapture;
        _settingsUiReady = true;
    }

    private void UpdateVideoToggle()
    {
        var (icon, tooltip) = _settings.MediaFilter switch
        {
            MediaFilter.Images => ("\uE91B", Localization.Get("ImagesOnly")),
            MediaFilter.Videos => ("\uE714", Localization.Get("VideosOnly")),
            _ => ("\uE91B\uE714", Localization.Get("ImagesAndVideos"))
        };
        VideoToggle.Content = icon;
        VideoToggle.ToolTip = tooltip;
        AutomationProperties.SetName(VideoToggle, tooltip);
        VideoToggle.FontSize = _settings.MediaFilter == MediaFilter.Both ? 11 : 17;
        VideoToggle.Opacity = 1;
        VideoToggle.Background = _settings.MediaFilter == MediaFilter.Both
            ? new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x66, 0x18, 0x18, 0x20));
    }

    private static bool IsIncluded(MediaKind kind, MediaFilter filter) =>
        filter switch
        {
            MediaFilter.Images => kind == MediaKind.Image,
            MediaFilter.Videos => kind == MediaKind.Video,
            _ => true
        };

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr windowHandle, uint affinity);

    private bool TrySetWindowDisplayAffinity(bool excludeFromCapture)
    {
        var windowHandle = new WindowInteropHelper(this).Handle;
        var affinity = excludeFromCapture
            ? WindowDisplayAffinityExcludeFromCapture
            : WindowDisplayAffinityNone;
        if (SetWindowDisplayAffinity(windowHandle, affinity))
            return true;

        var error = new Win32Exception(Marshal.GetLastWin32Error());
        Debug.WriteLine($"Could not update screen-capture protection: {error}");
        ShowToast(
            Localization.Get("CaptureProtection"),
            Localization.Get("CaptureProtectionError", error.Message));
        return false;
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        var mousePosition = e.GetPosition(this);
        if (_lastMousePosition == mousePosition)
            return;

        _lastMousePosition = mousePosition;
        ShowControls();
    }

    private void ShowControls()
    {
        Cursor = Cursors.Arrow;
        Controls.IsEnabled = true;
        Controls.Opacity = 1;
        QueuePreviewHost.IsEnabled = true;
        QueuePreviewHost.Opacity = 1;
        _controlsTimer.Stop();
        _controlsTimer.Start();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is Button)
        {
            if (e.Key == Key.Right)
            {
                GoNext();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Left)
            {
                GoPrevious();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Tab)
        {
            ShowControls();
            e.Handled = true;
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBoxBase)
            return;

        if (e.OriginalSource is Button &&
            e.Key is not (Key.Left or Key.Right or Key.Q or Key.S or Key.Escape))
            return;
        switch (e.Key)
        {
            case Key.Space: TogglePause(); break;
            case Key.Right: GoNext(); break;
            case Key.Left: GoPrevious(); break;
            case Key.F: SetFullscreen(WindowStyle != WindowStyle.None); break;
            case Key.V: ToggleMediaFilter(); break;
            case Key.M: ToggleAudio(); break;
            case Key.S: StarButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); break;
            case Key.E: RevealCurrentInExplorer(); break;
            case Key.Q: ToggleQueuePreview(); break;
            case Key.Escape:
                if (SettingsPanel.Visibility == Visibility.Visible) SettingsPanel.Visibility = Visibility.Collapsed;
                else if (PlaylistPanel.Visibility == Visibility.Visible) PlaylistPanel.Visibility = Visibility.Collapsed;
                else if (WindowStyle == WindowStyle.None) SetFullscreen(false);
                break;
        }
    }

    private void VideoView_MediaEnded(object sender, RoutedEventArgs e) => GoNext();

    private void VideoView_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (!VideoView.NaturalDuration.HasTimeSpan)
            return;

        VideoProgress.Maximum = VideoView.NaturalDuration.TimeSpan.TotalSeconds;
        VideoProgress.Value = 0;
        VideoProgress.Visibility = Visibility.Visible;
        _videoProgressTimer.Start();
    }

    private void VideoView_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        StopVideoProgress();
        if (VideoView.Source is { } source)
            ShowAccessToast(source.LocalPath, e.ErrorException);
        GoNext();
    }

    private void ShowAccessToast(string path, Exception? exception)
    {
        var errorType = exception?.GetType().Name ?? Localization.Get("UnknownError");
        var errorMessage = exception is null || string.IsNullOrWhiteSpace(exception.Message)
            ? string.Empty
            : $"{exception.Message}\n";
        ShowToast(Localization.Get("FileError", errorType), $"{errorMessage}{Path.GetFileName(path)}\n{path}");
    }

    private void ShowToast(string type, string message)
    {
        AccessToastType.Text = type;
        AccessToastMessage.Text = message;
        AccessToast.Visibility = Visibility.Visible;
    }

    private void AccessToast_Click(object sender, RoutedEventArgs e)
    {
        AccessToast.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void VideoProgress_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VideoProgress.Visibility != Visibility.Visible ||
            VideoView.Visibility != Visibility.Visible ||
            VideoView.Source is null ||
            !VideoView.NaturalDuration.HasTimeSpan)
            return;

        VideoView.Position = TimeSpan.FromSeconds(e.NewValue);
    }

    private void VideoProgress_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is Thumb ||
            VideoProgress.Visibility != Visibility.Visible ||
            VideoView.Visibility != Visibility.Visible ||
            !VideoView.NaturalDuration.HasTimeSpan ||
            VideoProgress.ActualWidth <= 0)
            return;

        var position = e.GetPosition(VideoProgress);
        var ratio = Math.Clamp(position.X / VideoProgress.ActualWidth, 0, 1);
        VideoProgress.Value = VideoProgress.Minimum +
            ratio * (VideoProgress.Maximum - VideoProgress.Minimum);
        e.Handled = true;
    }

    private void VideoProgress_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right) ||
            !VideoView.NaturalDuration.HasTimeSpan)
            return;

        var offset = e.Key == Key.Right ? 10 : -10;
        VideoProgress.Value = Math.Clamp(VideoProgress.Value + offset, 0, VideoProgress.Maximum);
        RequestVideoPreview(VideoProgress.ActualWidth * GetVideoProgressRatio());
        e.Handled = true;
    }

    private void VideoProgress_MouseMove(object sender, MouseEventArgs e)
    {
        if (!VideoProgress.IsMouseOver)
            return;

        var position = e.GetPosition(VideoProgress);
        RequestVideoPreview(position.X);
        ShowControls();
    }

    private void VideoProgress_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!VideoProgress.IsKeyboardFocusWithin)
            HideVideoPreview();
    }

    private void VideoProgress_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        RequestVideoPreview(VideoProgress.ActualWidth * GetVideoProgressRatio());
    }

    private void VideoProgress_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!VideoProgress.IsMouseOver)
            HideVideoPreview();
    }

    private double GetVideoProgressRatio() =>
        VideoProgress.Maximum <= VideoProgress.Minimum
            ? 0
            : Math.Clamp((VideoProgress.Value - VideoProgress.Minimum) /
                (VideoProgress.Maximum - VideoProgress.Minimum), 0, 1);

    private void RequestVideoPreview(double pointerX)
    {
        if (VideoProgress.Visibility != Visibility.Visible ||
            VideoView.Visibility != Visibility.Visible ||
            VideoView.Source is not { } source ||
            !VideoView.NaturalDuration.HasTimeSpan ||
            VideoProgress.ActualWidth <= 0)
        {
            HideVideoPreview();
            return;
        }

        var nextPointer = Math.Clamp(pointerX, 0, VideoProgress.ActualWidth);
        var nextSeconds = Math.Clamp(
            VideoProgress.Minimum +
            nextPointer / VideoProgress.ActualWidth *
            (VideoProgress.Maximum - VideoProgress.Minimum),
            0, VideoProgress.Maximum);

        var path = source.LocalPath;
        var bucket = VideoPreviewMath.GetBucket(
            nextSeconds, VideoPreviewBucketSeconds, VideoView.NaturalDuration.TimeSpan);
        if (VideoPreviewPopup.Visibility == Visibility.Visible &&
            string.Equals(_videoPreviewPath, path, StringComparison.OrdinalIgnoreCase) &&
            Math.Abs(nextPointer - _videoPreviewPointer.X) < 0.5 &&
            Math.Abs(nextSeconds - _videoPreviewSeconds) < 0.01)
            return;

        _videoPreviewPointer = new Point(nextPointer, 0);
        _videoPreviewSeconds = nextSeconds;
        if (!string.Equals(_videoPreviewPath, path, StringComparison.OrdinalIgnoreCase))
        {
            _videoPreviewPrefetchCancellation?.Cancel();
            _videoPreviewPrefetchCancellation?.Dispose();
            _videoPreviewPrefetchCancellation = null;
            _videoPreviewPath = path;
            _videoPreviewBucket = -1;
            _videoPreviewFrames.Clear();
            VideoPreviewImage.Source = null;
            VideoPreviewImage.Visibility = Visibility.Collapsed;
        }

        VideoPreviewTimestamp.Text = VideoPreviewMath.FormatTimestamp(
            _videoPreviewSeconds, VideoView.NaturalDuration.TimeSpan);
        VideoPreviewStatus.Text = Localization.Get("VideoPreviewLoading");
        VideoPreviewPopup.Visibility = Visibility.Visible;
        PositionVideoPreview();
        if (_videoPreviewBucket == bucket)
        {
            if (_videoPreviewFrames.TryGetValue(bucket, out var cachedFrame))
            {
                VideoPreviewImage.Source = cachedFrame;
                VideoPreviewImage.Visibility = Visibility.Visible;
                VideoPreviewStatus.Text = string.Empty;
            }
            PositionVideoPreview();
            return;
        }

        _videoPreviewPrefetchCancellation?.Cancel();
        _videoPreviewBucket = bucket;
        _videoPreviewTimer.Stop();
        _videoPreviewTimer.Start();
    }

    private void PositionVideoPreview()
    {
        if (VideoPreviewPopup.Visibility != Visibility.Visible)
            return;

        VideoPreviewPopup.UpdateLayout();
        var sliderOrigin = VideoProgress.TranslatePoint(new Point(0, 0), VideoPreviewOverlay);
        var width = VideoPreviewPopup.ActualWidth;
        var x = sliderOrigin.X + _videoPreviewPointer.X - width / 2;
        var maxX = Math.Max(0, VideoPreviewOverlay.ActualWidth - width);
        Canvas.SetLeft(VideoPreviewPopup, Math.Clamp(x, 0, maxX));

        var y = sliderOrigin.Y - VideoPreviewPopup.ActualHeight - 8;
        if (y < 0)
            y = sliderOrigin.Y + VideoProgress.ActualHeight + 8;
        Canvas.SetTop(VideoPreviewPopup, y);
    }

    private async Task GenerateVideoPreviewAsync()
    {
        if (_videoPreviewPath is null)
            return;

        var path = _videoPreviewPath;
        var bucket = _videoPreviewBucket;
        var seconds = bucket * VideoPreviewBucketSeconds;
        var generation = ++_videoPreviewGeneration;
        _videoPreviewCancellation?.Cancel();
        _videoPreviewCancellation?.Dispose();
        _videoPreviewCancellation = new CancellationTokenSource();
        var token = _videoPreviewCancellation.Token;

        try
        {
            var frame = await Task.Run(
                () => _videoFrameExtractor.Extract(path, seconds, token), token);
            if (frame is null || generation != _videoPreviewGeneration)
            {
                if (generation == _videoPreviewGeneration)
                    VideoPreviewStatus.Text = Localization.Get("VideoPreviewUnavailable");
                return;
            }

            VideoPreviewImage.Source = frame;
            VideoPreviewImage.Visibility = Visibility.Visible;
            VideoPreviewStatus.Text = string.Empty;
            PositionVideoPreview();
            CacheVideoPreviewFrame(bucket, frame);
            StartVideoPreviewPrefetch(path, bucket, VideoView.NaturalDuration.TimeSpan);
        }

        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            if (generation == _videoPreviewGeneration)
                VideoPreviewStatus.Text = Localization.Get("VideoPreviewUnavailable");
        }
    }

    private void CacheVideoPreviewFrame(int bucket, BitmapSource frame)
    {
        _videoPreviewFrames[bucket] = frame;
        while (_videoPreviewFrames.Count > VideoPreviewCacheLimit)
            _videoPreviewFrames.Remove(_videoPreviewFrames.Keys.First());
    }

    private void StartVideoPreviewPrefetch(string path, int centerBucket, TimeSpan duration)
    {
        _videoPreviewPrefetchCancellation?.Cancel();
        _videoPreviewPrefetchCancellation?.Dispose();
        _videoPreviewPrefetchCancellation = new CancellationTokenSource();
        _ = PrefetchVideoPreviewAsync(
            path, centerBucket, duration, _videoPreviewPrefetchCancellation.Token);
    }

    private async Task PrefetchVideoPreviewAsync(
        string path, int centerBucket, TimeSpan duration, CancellationToken token)
    {
        var maxBucket = (int)Math.Ceiling(duration.TotalSeconds / VideoPreviewBucketSeconds);
        foreach (var bucket in Enumerable.Range(-2, 5)
                     .Select(offset => centerBucket + offset)
                     .Where(candidate => candidate >= 0 && candidate <= maxBucket)
                     .Distinct())
        {
            if (token.IsCancellationRequested || _videoPreviewFrames.ContainsKey(bucket))
                continue;

            var frame = await Task.Run(
                () => _videoFrameExtractor.Extract(
                    path, bucket * VideoPreviewBucketSeconds, token), token);
            if (frame is null || token.IsCancellationRequested ||
                !string.Equals(_videoPreviewPath, path, StringComparison.OrdinalIgnoreCase))
                continue;

            CacheVideoPreviewFrame(bucket, frame);
        }
    }

    private void HideVideoPreview()
    {
        _videoPreviewTimer.Stop();
        _videoPreviewCancellation?.Cancel();
        _videoPreviewPrefetchCancellation?.Cancel();
        VideoPreviewPopup.Visibility = Visibility.Collapsed;
    }

    private void UpdateVideoProgress()
    {
        if (VideoView.Visibility != Visibility.Visible ||
            !VideoView.NaturalDuration.HasTimeSpan)
            return;

        if (VideoProgress.Visibility != Visibility.Visible)
        {
            VideoProgress.Maximum = VideoView.NaturalDuration.TimeSpan.TotalSeconds;
            VideoProgress.Value = Math.Clamp(VideoView.Position.TotalSeconds, 0, VideoProgress.Maximum);
            VideoProgress.Visibility = Visibility.Visible;
        }

        if (VideoProgress.IsMouseCaptureWithin || VideoProgress.IsKeyboardFocusWithin)
            return;

        VideoProgress.Value = Math.Clamp(VideoView.Position.TotalSeconds, 0, VideoProgress.Maximum);
    }

    private void StopVideoProgress()
    {
        _videoProgressTimer.Stop();
        HideVideoPreview();
        VideoProgress.Visibility = Visibility.Collapsed;
        VideoProgress.Value = 0;
        VideoProgress.Maximum = 1;
    }

    private void Pause_Click(object sender, RoutedEventArgs e) => TogglePause();
    private void Next_Click(object sender, RoutedEventArgs e) => GoNext();
    private void Previous_Click(object sender, RoutedEventArgs e) => GoPrevious();
    private void VideoToggle_Click(object sender, RoutedEventArgs e) => ToggleMediaFilter();
    private void Fullscreen_Click(object sender, RoutedEventArgs e) => SetFullscreen(WindowStyle != WindowStyle.None);

    private void RevealInExplorer_Click(object sender, RoutedEventArgs e) => RevealCurrentInExplorer();

    private void RevealCurrentInExplorer()
    {
        if (_playlist?.Current is not { } current)
            return;

        ExplorerIntegration.Reveal(current.Path);
    }

    private void Audio_Click(object sender, RoutedEventArgs e) => ToggleAudio();

    private void ToggleAudio()
    {
        if (VideoView.Visibility != Visibility.Visible) return;
        _currentVideoAudible = !_currentVideoAudible;
        VideoView.Volume = _currentVideoAudible ? 1 : 0;
        SetButtonIcon(AudioButton, _currentVideoAudible ? "\uE767" : "\uE74F",
            Localization.Get(_currentVideoAudible ? "Mute" : "Unmute"));
    }

    private void Settings_Click(object sender, RoutedEventArgs e) =>
        ToggleSettingsPanel();

    private void ToggleSettingsPanel()
    {
        var open = SettingsPanel.Visibility != Visibility.Visible;
        SettingsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
            PlaylistPanel.Visibility = Visibility.Collapsed;
    }

    private void PlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rootFolder is null)
            return;

        var open = PlaylistPanel.Visibility != Visibility.Visible;
        PlaylistPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
            SettingsPanel.Visibility = Visibility.Collapsed;
    }

    private void PlaylistClickTimer_Tick(object? sender, EventArgs e)
    {
        _playlistClickTimer.Stop();
        if (_pendingPlaylistClickId is not { } playlistId)
            return;

        _pendingPlaylistClickId = null;
        _ = SelectPlaylistAsync(playlistId == _activePlaylistId ? null : playlistId);
    }

    private void CancelPendingPlaylistClick()
    {
        _playlistClickTimer.Stop();
        _pendingPlaylistClickId = null;
    }

    private void PlaylistList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        if (FindVisualAncestor<Button>(source) is not null)
        {
            CancelPendingPlaylistClick();
            return;
        }

        var item = FindVisualAncestor<ListBoxItem>(source);
        if (item?.DataContext is not PlaylistUiEntry entry)
            return;

        if (e.ClickCount > 1)
        {
            CancelPendingPlaylistClick();
            PlaylistList.SelectedItem = _playlistEntries.FirstOrDefault(
                playlist => playlist.Id == _activePlaylistId);
            BeginPlaylistRename(entry, editActiveHeader: false);
            e.Handled = true;
            return;
        }

        CancelPendingPlaylistClick();
        _pendingPlaylistClickId = entry.Id;
        _playlistClickTimer.Start();
    }

    private void PlaylistList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is WpfTextBox)
            return;

        if (e.Key == Key.F2 && PlaylistList.SelectedItem is PlaylistUiEntry renameEntry)
        {
            BeginPlaylistRename(renameEntry, editActiveHeader: false);
            e.Handled = true;
        }
        else if ((e.Key is Key.Enter or Key.Return) &&
                 PlaylistList.SelectedItem is PlaylistUiEntry selectEntry)
        {
            CancelPendingPlaylistClick();
            _ = SelectPlaylistAsync(selectEntry.Id == _activePlaylistId ? null : selectEntry.Id);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && PlaylistList.SelectedItem is PlaylistUiEntry deleteEntry)
        {
            if (deleteEntry.Id != _activePlaylistId)
                _ = DeletePlaylistAsync(deleteEntry);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            PlaylistPanel.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
    }

    private void ActivePlaylistName_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || _activePlaylistId is not { } activeId)
            return;

        var entry = _playlistEntries.FirstOrDefault(playlist => playlist.Id == activeId);
        if (entry is null)
            return;

        BeginPlaylistRename(entry, editActiveHeader: true);
        e.Handled = true;
    }

    private async Task SelectPlaylistAsync(Guid? playlistId)
    {
        if (_committingPlaylistName || !_playlistStoreAvailable || _rootFolder is null)
            return;

        var folder = _rootFolder;
        var currentPlaylist = _playlist;
        PlaylistPanel.IsEnabled = false;
        try
        {
            var memberPaths = await RunPlaylistStoreOperationAsync(async () =>
            {
                HashSet<string>? paths = null;
                if (playlistId is { } id)
                {
                    var relativePaths = await _playlistStore.GetMembershipsAsync(folder, id);
                    paths = new HashSet<string>(
                        relativePaths.Select(path => PlaylistStore.GetAbsolutePath(folder, path)),
                        StringComparer.OrdinalIgnoreCase);
                }

                await _playlistStore.SetActivePlaylistAsync(folder, playlistId);
                return paths;
            });
            if (_rootFolder != folder || _playlist != currentPlaylist)
                return;

            if (currentPlaylist is not null)
                await currentPlaylist.SetActivePlaylistAsync(
                    memberPaths, _settings.PlaylistDepletionBehavior);
            if (_rootFolder != folder || _playlist != currentPlaylist)
                return;

            var shouldStartPlayback = playlistId is null && currentPlaylist?.Current is null;
            var firstItem = shouldStartPlayback ? currentPlaylist?.Next() : null;
            _activePlaylistId = playlistId;
            _activePlaylistMemberPaths = memberPaths;
            UpdatePlaylistSelection();
            if (shouldStartPlayback)
            {
                if (firstItem is null)
                    ShowMessage("NoMediaMessage");
                else
                {
                    EmptyState.Visibility = Visibility.Collapsed;
                    ShowItem(firstItem);
                }
            }
            UpdateItemCounter();
            UpdateQueuePreview();
            UpdatePlaylistControls();
            PreloadUpcoming();
            PlaylistPanel.Visibility = Visibility.Collapsed;
        }
        catch (Exception exception) when (IsPlaylistStoreException(exception))
        {
            if (_rootFolder == folder && _playlist == currentPlaylist)
                await ShowPlaylistStorageErrorAsync(exception);
        }
        finally
        {
            if (_playlist == currentPlaylist)
                PlaylistPanel.IsEnabled = true;
        }
    }

    private static Task<T> RunPlaylistStoreOperationAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken = default) =>
        Task.Run(operation, cancellationToken);

    private static Task RunPlaylistStoreOperationAsync(
        Func<Task> operation,
        CancellationToken cancellationToken = default) =>
        Task.Run(operation, cancellationToken);

    private void UpdatePlaylistSelection()
    {
        foreach (var entry in _playlistEntries)
            entry.IsActive = entry.Id == _activePlaylistId;
        PlaylistList.SelectedItem = _playlistEntries.FirstOrDefault(
            entry => entry.Id == _activePlaylistId);
        ActivePlaylistName.Text = GetActivePlaylistName();
    }

    private static T? FindVisualAncestor<T>(DependencyObject? element)
        where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T ancestor)
                return ancestor;
            element = VisualTreeHelper.GetParent(element);
        }
        return null;
    }

    private static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
                return match;
            if (FindVisualChild<T>(child) is { } descendant)
                return descendant;
        }
        return null;
    }

    private void CreatePlaylistButton_Click(object sender, RoutedEventArgs e) =>
        BeginCreatePlaylist();

    private void CreatePlaylistFromChooser_Click(object sender, RoutedEventArgs e)
    {
        PlaylistMembershipMenu.IsOpen = false;
        SettingsPanel.Visibility = Visibility.Collapsed;
        PlaylistPanel.Visibility = Visibility.Visible;
        BeginCreatePlaylist();
    }

    private void BeginCreatePlaylist()
    {
        if (_committingPlaylistName || !_playlistStoreAvailable || _rootFolder is null)
            return;

        CancelPendingPlaylistClick();
        CancelPlaylistNameEdit();
        _editingPlaylistId = null;
        _editingActivePlaylistName = false;
        _editingOriginalName = null;
        ActivePlaylistNameError.Visibility = Visibility.Collapsed;
        CreatePlaylistNameError.Visibility = Visibility.Collapsed;
        CreatePlaylistButton.Visibility = Visibility.Collapsed;
        CreatePlaylistNameBox.Text = string.Empty;
        CreatePlaylistNameBox.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(() =>
        {
            CreatePlaylistNameBox.Focus();
            Keyboard.Focus(CreatePlaylistNameBox);
        }, DispatcherPriority.Input);
    }

    private void BeginPlaylistRename(PlaylistUiEntry entry, bool editActiveHeader)
    {
        if (_committingPlaylistName || !_playlistStoreAvailable)
            return;

        CancelPendingPlaylistClick();
        CancelPlaylistNameEdit();
        _editingPlaylistId = entry.Id;
        _editingOriginalName = entry.Name;
        _editingActivePlaylistName = editActiveHeader;
        entry.ValidationError = string.Empty;
        entry.IsEditing = !editActiveHeader;
        ActivePlaylistNameError.Visibility = Visibility.Collapsed;
        if (editActiveHeader)
        {
            ActivePlaylistName.Visibility = Visibility.Collapsed;
            ActivePlaylistNameEditor.Text = entry.Name;
            ActivePlaylistNameEditor.Visibility = Visibility.Visible;
            Dispatcher.BeginInvoke(() =>
            {
                ActivePlaylistNameEditor.Focus();
                ActivePlaylistNameEditor.SelectAll();
            }, DispatcherPriority.Input);
        }
        else
        {
            PlaylistList.SelectedItem = _playlistEntries.FirstOrDefault(
                playlist => playlist.Id == _activePlaylistId);
            Dispatcher.BeginInvoke(() =>
            {
                if (PlaylistList.ItemContainerGenerator.ContainerFromItem(entry) is not ListBoxItem container)
                    return;
                var editor = FindVisualChild<WpfTextBox>(container);
                editor?.Focus();
                editor?.SelectAll();
            }, DispatcherPriority.Input);
        }
    }

    private void PlaylistNameEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not WpfTextBox editor)
            return;

        if (e.Key is Key.Enter or Key.Return)
        {
            e.Handled = true;
            _ = CommitPlaylistNameAsync(editor);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelPlaylistNameEdit();
        }
    }

    private void PlaylistNameEditor_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_committingPlaylistName)
            CancelPlaylistNameEdit();
    }

    private async Task CommitPlaylistNameAsync(WpfTextBox editor)
    {
        if (_committingPlaylistName || !_playlistStoreAvailable || _rootFolder is null)
            return;

        var folder = _rootFolder;
        var currentPlaylist = _playlist;
        var name = editor.Text;
        _committingPlaylistName = true;
        try
        {
            if (ReferenceEquals(editor, CreatePlaylistNameBox))
            {
                var created = await RunPlaylistStoreOperationAsync(
                    () => _playlistStore.CreatePlaylistAsync(folder, name));
                if (_rootFolder != folder || _playlist != currentPlaylist)
                    return;

                var memberPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (currentPlaylist is not null)
                    await currentPlaylist.SetActivePlaylistAsync(
                        memberPaths, _settings.PlaylistDepletionBehavior);
                if (_rootFolder != folder || _playlist != currentPlaylist)
                    return;

                _activePlaylistId = created.Id;
                _activePlaylistMemberPaths = memberPaths;
                var summaries = _playlistEntries
                    .Select(entry => new PlaylistSummary(entry.Id, entry.Name))
                    .Append(created)
                    .ToArray();
                UpdatePlaylistEntries(summaries, _activePlaylistId);
                CreatePlaylistNameBox.Visibility = Visibility.Collapsed;
                CreatePlaylistNameError.Visibility = Visibility.Collapsed;
                CreatePlaylistButton.Visibility = Visibility.Visible;
                CreatePlaylistNameBox.Text = string.Empty;
                UpdateItemCounter();
                UpdateQueuePreview();
                PreloadUpcoming();
                return;
            }

            if (_editingPlaylistId is not { } playlistId)
                return;

            var renamed = await RunPlaylistStoreOperationAsync(
                () => _playlistStore.RenamePlaylistAsync(folder, playlistId, name));
            if (_rootFolder != folder || _playlist != currentPlaylist)
                return;
            _editingPlaylistId = null;
            _editingOriginalName = null;
            _editingActivePlaylistName = false;
            ActivePlaylistNameEditor.Visibility = Visibility.Collapsed;
            ActivePlaylistName.Visibility = Visibility.Visible;
            ActivePlaylistNameError.Visibility = Visibility.Collapsed;
            var entryToRename = _playlistEntries.FirstOrDefault(entry => entry.Id == playlistId);
            if (entryToRename is not null)
            {
                entryToRename.Name = renamed.Name;
                entryToRename.ValidationError = string.Empty;
                entryToRename.IsEditing = false;
            }

            var summariesAfterRename = _playlistEntries
                .Select(entry => new PlaylistSummary(entry.Id, entry.Name))
                .ToArray();
            UpdatePlaylistEntries(summariesAfterRename, _activePlaylistId);
        }
        catch (PlaylistNameException exception)
        {
            if (_rootFolder != folder || _playlist != currentPlaylist)
                return;

            var message = GetPlaylistNameError(exception);
            if (ReferenceEquals(editor, CreatePlaylistNameBox))
            {
                CreatePlaylistNameError.Text = message;
                CreatePlaylistNameError.Visibility = Visibility.Visible;
            }
            else if (_editingActivePlaylistName)
            {
                ActivePlaylistNameError.Text = message;
                ActivePlaylistNameError.Visibility = Visibility.Visible;
            }
            else if (_editingPlaylistId is { } id &&
                     _playlistEntries.FirstOrDefault(entry => entry.Id == id) is { } entry)
            {
                entry.ValidationError = message;
            }
        }
        catch (Exception exception) when (IsPlaylistStoreException(exception))
        {
            if (_rootFolder == folder && _playlist == currentPlaylist)
                await ShowPlaylistStorageErrorAsync(exception);
        }
        finally
        {
            _committingPlaylistName = false;
        }
    }

    private void CancelPlaylistNameEdit()
    {
        if (_committingPlaylistName)
            return;

        if (CreatePlaylistNameBox.Visibility == Visibility.Visible)
        {
            CreatePlaylistNameBox.Visibility = Visibility.Collapsed;
            CreatePlaylistNameBox.Text = string.Empty;
            CreatePlaylistNameError.Visibility = Visibility.Collapsed;
            CreatePlaylistButton.Visibility = Visibility.Visible;
        }

        if (_editingPlaylistId is { } id &&
            _playlistEntries.FirstOrDefault(entry => entry.Id == id) is { } entry)
        {
            entry.Name = _editingOriginalName ?? entry.Name;
            entry.ValidationError = string.Empty;
            entry.IsEditing = false;
        }

        _editingPlaylistId = null;
        _editingOriginalName = null;
        _editingActivePlaylistName = false;
        ActivePlaylistNameEditor.Visibility = Visibility.Collapsed;
        ActivePlaylistNameError.Visibility = Visibility.Collapsed;
        ActivePlaylistName.Visibility = Visibility.Visible;
        ActivePlaylistName.Text = GetActivePlaylistName();
    }

    private async Task DeletePlaylistAsync(PlaylistUiEntry entry)
    {
        if (_committingPlaylistName || !_playlistStoreAvailable ||
            _rootFolder is null || entry.Id == _activePlaylistId)
            return;

        if (!ConfirmPlaylistDeletion(entry.Name))
            return;

        var folder = _rootFolder;
        var currentPlaylist = _playlist;
        try
        {
            await RunPlaylistStoreOperationAsync(
                () => _playlistStore.DeletePlaylistAsync(folder, entry.Id));
            if (_rootFolder != folder || _playlist != currentPlaylist ||
                entry.Id == _activePlaylistId)
                return;

            _playlistEntries.Remove(entry);
            UpdatePlaylistControls();
        }
        catch (Exception exception) when (IsPlaylistStoreException(exception))
        {
            if (_rootFolder == folder && _playlist == currentPlaylist)
                await ShowPlaylistStorageErrorAsync(exception);
        }
    }

    private bool ConfirmPlaylistDeletion(string name)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = Localization.Get("DeletePlaylist"),
            Width = 420,
            Height = 170,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        var content = new StackPanel { Margin = new Thickness(18) };
        content.Children.Add(new TextBlock
        {
            Text = Localization.Get("DeletePlaylistConfirmation", name),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 18)
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var confirmButton = new Button
        {
            Content = Localization.Get("Yes"),
            MinWidth = 80,
            Margin = new Thickness(0, 0, 8, 0)
        };
        confirmButton.Click += (_, _) => dialog.DialogResult = true;
        var cancelButton = new Button
        {
            Content = Localization.Get("No"),
            IsDefault = true,
            IsCancel = true,
            MinWidth = 80
        };
        buttons.Children.Add(confirmButton);
        buttons.Children.Add(cancelButton);
        content.Children.Add(buttons);
        dialog.Content = content;
        return dialog.ShowDialog() == true;
    }

    private void DeletePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PlaylistUiEntry entry })
            _ = DeletePlaylistAsync(entry);
    }

    private async void StarButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activePlaylistId is not { } playlistId ||
            _rootFolder is null ||
            _playlist?.Current is not { } current ||
            !_playlistStoreAvailable)
            return;

        var isMember = _activePlaylistMemberPaths?.Contains(current.Path) == true;
        var newMembership = !isMember;
        var folder = _rootFolder;
        var currentPlaylist = _playlist;
        var currentPath = current.Path;
        StarButton.IsEnabled = false;
        try
        {
            var relativePath = PlaylistStore.GetRelativePath(folder, currentPath);
            await RunPlaylistStoreOperationAsync(
                () => _playlistStore.SetMembershipAsync(
                    folder, playlistId, relativePath, newMembership));
            if (_rootFolder != folder || _playlist != currentPlaylist ||
                _playlist?.Current?.Path != currentPath || _activePlaylistId != playlistId)
                return;

            if (newMembership)
                _activePlaylistMemberPaths?.Add(currentPath);
            else
                _activePlaylistMemberPaths?.Remove(currentPath);
            if (currentPlaylist is not null)
                await currentPlaylist.SetActivePlaylistMembershipAsync(currentPath, newMembership);
                if (_rootFolder != folder || _playlist != currentPlaylist ||
                    _playlist?.Current?.Path != currentPath || _activePlaylistId != playlistId)
                    return;

                UpdatePlaylistControls();
            UpdateItemCounter();
            UpdateQueuePreview();
            PreloadUpcoming();
        }
        catch (Exception exception) when (IsPlaylistStoreException(exception))
        {
            if (_rootFolder == folder && _playlist == currentPlaylist)
                await ShowPlaylistStorageErrorAsync(exception);
        }
        finally
        {
            UpdatePlaylistControls();
        }
    }

    private async void StarButton_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
        if (!_playlistStoreAvailable ||
            _rootFolder is null ||
            _playlist?.Current is not { } current)
            return;

        var folder = _rootFolder;
        var currentPlaylist = _playlist;
        var currentPath = current.Path;
        try
        {
            var relativePath = PlaylistStore.GetRelativePath(folder, currentPath);
            var memberships = await RunPlaylistStoreOperationAsync(
                () => _playlistStore.GetMembershipsForItemAsync(folder, relativePath));
            if (_rootFolder != folder || _playlist != currentPlaylist ||
                _playlist?.Current?.Path != currentPath)
                return;

            _refreshingPlaylistChooser = true;
            _chooserEntries.Clear();
            foreach (var entry in _playlistEntries)
            {
                _chooserEntries.Add(new PlaylistUiEntry(
                    new PlaylistSummary(entry.Id, entry.Name))
                {
                    IsMember = memberships.Contains(entry.Id)
                });
            }
            PlaylistSearchBox.Text = string.Empty;
            _refreshingPlaylistChooser = false;
            FilterPlaylistChooser();
            PlaylistMembershipMenu.PlacementTarget = StarButton;
            PlaylistMembershipMenu.IsOpen = true;
        }
        catch (Exception exception) when (IsPlaylistStoreException(exception))
        {
            _refreshingPlaylistChooser = false;
            if (_rootFolder == folder && _playlist == currentPlaylist)
                await ShowPlaylistStorageErrorAsync(exception);
        }
    }

    private void PlaylistSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_refreshingPlaylistChooser)
            FilterPlaylistChooser();
    }

    private void FilterPlaylistChooser()
    {
        var view = CollectionViewSource.GetDefaultView(_chooserEntries);
        var search = PlaylistSearchBox.Text.Trim();
        view.Filter = item => item is PlaylistUiEntry entry &&
            (search.Length == 0 ||
             entry.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase));
        view.Refresh();
        PlaylistChooserEmptyText.Visibility = _chooserEntries.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        PlaylistChooserNoMatchesText.Visibility = _chooserEntries.Count > 0 && view.IsEmpty
            ? Visibility.Visible
            : Visibility.Collapsed;
        PlaylistChooserItems.Visibility = _chooserEntries.Count == 0
            ? Visibility.Collapsed
            : Visibility.Visible;
        CreatePlaylistFromChooserButton.Visibility = _chooserEntries.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void PlaylistChooserItem_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshingPlaylistChooser ||
            sender is not CheckBox { DataContext: PlaylistUiEntry entry } ||
            _rootFolder is null ||
            _playlist?.Current is not { } current)
            return;

        var newMembership = entry.IsMember;
        var currentPlaylist = _playlist;
        var folder = _rootFolder;
        var currentPath = current.Path;
        PlaylistChooserItems.IsEnabled = false;
        try
        {
            var relativePath = PlaylistStore.GetRelativePath(folder, currentPath);
            await RunPlaylistStoreOperationAsync(
                () => _playlistStore.SetMembershipAsync(folder, entry.Id, relativePath, newMembership));
            if (_rootFolder != folder || _playlist != currentPlaylist ||
                _playlist?.Current?.Path != currentPath)
                return;

            if (_activePlaylistId == entry.Id)
            {
                if (newMembership)
                    _activePlaylistMemberPaths?.Add(currentPath);
                else
                    _activePlaylistMemberPaths?.Remove(currentPath);
                if (currentPlaylist is not null)
                    await currentPlaylist.SetActivePlaylistMembershipAsync(currentPath, newMembership);
                if (_rootFolder != folder || _playlist != currentPlaylist ||
                    _playlist?.Current?.Path != currentPath || _activePlaylistId != entry.Id)
                    return;

                UpdateItemCounter();
                UpdateQueuePreview();
                PreloadUpcoming();
                UpdatePlaylistControls();
            }
        }
        catch (Exception exception) when (IsPlaylistStoreException(exception))
        {
            if (_rootFolder == folder && _playlist == currentPlaylist &&
                _playlist?.Current?.Path == currentPath)
            {
                entry.IsMember = !newMembership;
                await ShowPlaylistStorageErrorAsync(exception);
            }
        }
        finally
        {
            if (_rootFolder == folder && _playlist == currentPlaylist)
                PlaylistChooserItems.IsEnabled = true;
        }
    }

    private void QueueToggle_Click(object sender, RoutedEventArgs e) => ToggleQueuePreview();

    private void ToggleQueuePreview()
    {
        _settings.QueuePreviewVisible = !_settings.QueuePreviewVisible;
        _settings.Save();
        ApplyLocalization();
        UpdateQueuePreview();
        if (_settings.QueuePreviewVisible)
            ShowControls();
    }

    private void UpdateQueueToggleButton()
    {
        var isVisible = _settings.QueuePreviewVisible;
        SetButtonIcon(
            QueueToggleButton,
            isVisible ? "\uE70D" : "\uE70E",
            Localization.Get(isVisible ? "HideQueuePreview" : "ShowQueuePreview"));
    }

    private static void SetButtonIcon(Button button, string glyph, string tooltip)
    {
        button.Content = glyph;
        button.FontFamily = new FontFamily("Segoe MDL2 Assets");
        button.ToolTip = tooltip;
        AutomationProperties.SetName(button, tooltip);
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        SaveSettingsFromUi();
        SettingsPanel.Visibility = Visibility.Collapsed;
    }

    private void SettingsControl_Changed(object sender, RoutedEventArgs e)
    {
        if (!_settingsUiReady)
            return;

        if (ReferenceEquals(sender, ExcludeFromCaptureBox))
        {
            var excludeFromCapture = ExcludeFromCaptureBox.IsChecked == true;
            if (!TrySetWindowDisplayAffinity(excludeFromCapture))
            {
                _settingsUiReady = false;
                ExcludeFromCaptureBox.IsChecked = _settings.ExcludeFromCapture;
                _settingsUiReady = true;
                return;
            }

            _settings.ExcludeFromCapture = excludeFromCapture;
        }
        SaveSettingsFromUi();
    }

    private void SettingsControl_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_settingsUiReady)
            SaveSettingsFromUi();
    }

    private void LanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsUiReady ||
            LanguageBox.SelectedItem is not ComboBoxItem { Tag: string languageCode } ||
            Localization.Parse(languageCode) is not { } language)
            return;

        _settings.Language = Localization.Code(language);
        Localization.SetLanguage(_settings.Language);
        _settings.Save();
        ApplyLocalization();
    }

    private void SaveSettingsFromUi()
    {
        if (double.TryParse(DurationBox.Text, out var duration))
            _settings.ImageDurationSeconds = Math.Clamp(duration, 1, 3600);
        if (double.TryParse(FadeBox.Text, out var fade))
            _settings.FadeDurationSeconds = Math.Clamp(fade, 0.05, 10);
        _settings.Order = OrderBox.SelectedIndex switch
        {
            1 => PlaybackOrder.CreationDate,
            2 => PlaybackOrder.Random,
            _ => PlaybackOrder.Filename
        };
        _settings.Direction = DirectionBox.SelectedIndex == 1
            ? SortDirection.Descending
            : SortDirection.Ascending;
        _settings.PlaylistDepletionBehavior = PlaylistDepletionBox.SelectedIndex == 1
            ? PlaylistDepletionBehavior.ContinueWithUnlisted
            : PlaylistDepletionBehavior.LoopFromBeginning;
        _settings.Transition = TransitionBox.SelectedIndex switch
        {
            1 => TransitionMode.Fade,
            2 => TransitionMode.Slide,
            3 => TransitionMode.KenBurns,
            4 => TransitionMode.Crossfade,
            5 => TransitionMode.Zoom,
            6 => TransitionMode.Cover,
            7 => TransitionMode.BlurDissolve,
            _ => TransitionMode.Instant
        };
        _settings.PreloadEnabled = PreloadBox.IsChecked == true;
        _settings.ExcludeFromCapture = ExcludeFromCaptureBox.IsChecked == true;
        _settings.Save();
        _playlist?.SetOptions(_settings.Order, _settings.MediaFilter, _settings.Direction);
        _ = ApplyPlaylistDepletionBehaviorAsync();
        UpdateItemCounter();
        UpdateQueuePreview();
    }

    private async Task ApplyPlaylistDepletionBehaviorAsync()
    {
        var playlist = _playlist;
        if (playlist is null)
            return;

        await playlist.SetDepletionBehaviorAsync(_settings.PlaylistDepletionBehavior);
        if (_playlist != playlist)
            return;

        UpdateItemCounter();
        UpdateQueuePreview();
        PreloadUpcoming();
    }

    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = Localization.Get("ChooseFolderDescription"),
            SelectedPath = _settings.LastFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };
        if (dialog.ShowDialog() == Forms.DialogResult.OK)
        {
            SettingsPanel.Visibility = Visibility.Collapsed;
            _ = LoadFolderAsync(dialog.SelectedPath, null);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _updateManager?.PrepareForExit();
        _playbackCancellation?.Cancel();
        _scanCancellation?.Cancel();
        _previewRefreshTimer.Stop();
        _videoPreviewTimer.Stop();
        _previewThumbnailCancellation?.Cancel();
        _videoPreviewCancellation?.Cancel();
        _videoPreviewPrefetchCancellation?.Cancel();
        _folderMonitor?.Dispose();
        _folderMonitor = null;
        StopGif();
        StopVideoProgress();
        VideoView.Stop();
        _imagePreloader.Dispose();
        _videoFrameExtractor.Dispose();
        _previewThumbnailCancellation?.Dispose();
        _previewThumbnailCancellation = null;
        _videoPreviewCancellation?.Dispose();
        _videoPreviewCancellation = null;
        _videoPreviewPrefetchCancellation?.Dispose();
        _videoPreviewPrefetchCancellation = null;
        _settings.Save();
    }
}
