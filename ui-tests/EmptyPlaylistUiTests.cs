using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace diashow.UiTests;

public sealed class EmptyPlaylistUiTests : UiTestBase
{
    public EmptyPlaylistUiTests()
        : base(CreateTestData, configurePlaylistStore: SeedEmptyPlaylist)
    {
    }

    [Fact]
    public void Deselecting_empty_active_playlist_starts_folder_items()
    {
        WaitUntil(() => HasName("The active playlist has no playable items."), TimeSpan.FromSeconds(10));
        MainWindow.SetForeground();
        MainWindow.Focus();
        Keyboard.Press(VirtualKeyShort.TAB);
        ClickButton("Playlists");
        WaitUntil(
            () => MainWindow.FindAllDescendants(cf => cf.ByName("Empty playlist")).Length >= 2,
            TimeSpan.FromSeconds(5));

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var playlistNames = MainWindow.FindAllDescendants(cf => cf.ByName("Empty playlist"));
            if (playlistNames.Length < 2)
                break;

            var rowBounds = playlistNames.OrderBy(element => element.BoundingRectangle.Y)
                .Last().BoundingRectangle;
            MainWindow.SetForeground();
            MainWindow.Focus();
            Thread.Sleep(100);
            Mouse.Click(new Point(
                (int)(rowBounds.X + rowBounds.Width / 2),
                (int)(rowBounds.Y + rowBounds.Height / 2)));
            if (WaitFor(() => HasName("1 / 2"), TimeSpan.FromSeconds(2)))
                break;
        }

        WaitUntil(() => HasName("1 / 2"), TimeSpan.FromSeconds(5));
    }

    private bool HasName(string name) =>
        MainWindow.FindAllDescendants().Any(element => element.Name == name);

    private void ClickButton(string name)
    {
        AutomationElement? button = null;
        WaitUntil(() =>
        {
            button = MainWindow.FindFirstDescendant(cf => cf.ByName(name));
            return button?.IsEnabled == true;
        }, TimeSpan.FromSeconds(5));
        (button ?? throw new InvalidOperationException($"The '{name}' button was not found."))
            .Patterns.Invoke.Pattern.Invoke();
    }

    private static (string Path, Action Cleanup) CreateTestData()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"diashow-empty-playlist-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "001.png"), OnePixelPng);
        File.WriteAllBytes(Path.Combine(folder, "002.png"), OnePixelPng);
        return (folder, () =>
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        });
    }

    private static void SeedEmptyPlaylist(string folder, string databasePath) =>
        new PlaylistStore(databasePath)
            .CreatePlaylistAsync(folder, "Empty playlist")
            .GetAwaiter()
            .GetResult();

    private static readonly byte[] OnePixelPng =
        Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static void WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        Assert.True(WaitFor(condition, timeout), "The expected UI state was not reached before the timeout.");
    }

    private static bool WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;
            Thread.Sleep(100);
        }

        return condition();
    }
}
