using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace diashow.UiTests;

public sealed class MainWindowUiTests : UiTestBase
{
    private const string FirstImage = "001.png";
    private const string SecondImage = "002.png";

    public MainWindowUiTests() : base(CreateTestData, settings => settings.ImageDurationSeconds = 1)
    {
    }

    [Fact]
    public void ApplicationStartsWithExpectedWindowTitle()
    {
        Assert.Equal("Diashow", MainWindow.Title);
    }

    [Fact]
    public void Capture_protection_can_be_enabled_from_settings()
    {
        var bounds = MainWindow.BoundingRectangle;
        Mouse.MoveTo(
            bounds.X + bounds.Width / 2,
            bounds.Y + bounds.Height - 50);
        ClickButton("Settings");

        var captureProtection = MainWindow.FindFirstDescendant(
            cf => cf.ByName("Hide Diashow from screenshots and recordings"));
        Assert.NotNull(captureProtection);
        var toggle = captureProtection.Patterns.Toggle.Pattern;
        Assert.Equal(ToggleState.Off, toggle.ToggleState);

        toggle.Toggle();

        WaitUntil(() => toggle.ToggleState == ToggleState.On, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void Paused_slideshow_advances_after_reveal_and_resume()
    {
        WaitUntil(() => HasName("1 / 2"), TimeSpan.FromSeconds(10));

        MainWindow.SetForeground();
        MainWindow.Focus();
        Keyboard.Press(VirtualKeyShort.SPACE);
        WaitUntil(() => HasName("Resume"), TimeSpan.FromSeconds(5));
        Keyboard.Press(VirtualKeyShort.KEY_E);
        Thread.Sleep(1500);
        MainWindow.SetForeground();
        MainWindow.Focus();
        Keyboard.Press(VirtualKeyShort.SPACE);

        WaitUntil(() => HasName("2 / 2"), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Minimized_slideshow_does_not_advance_until_restored()
    {
        WaitUntil(() => HasName("1 / 2"), TimeSpan.FromSeconds(10));

        MainWindow.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Minimized);
        Thread.Sleep(1500);
        Assert.True(HasName("1 / 2"));

        MainWindow.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
        Assert.True(HasName("1 / 2"));
        WaitUntil(() => HasName("2 / 2"), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Playlist_can_be_created_from_the_left_overlay()
    {
        WaitUntil(() => HasName("1 / 2"), TimeSpan.FromSeconds(10));
        var bounds = MainWindow.BoundingRectangle;
        Mouse.MoveTo(
            bounds.X + bounds.Width / 2,
            bounds.Y + bounds.Height - 50);
        WaitUntil(() => HasName("Playlists"), TimeSpan.FromSeconds(2));
        ClickButton("Playlists");
        ClickButton("Create new playlist");

        var editor = MainWindow.FindAllDescendants(cf => cf.ByName("Playlist name"))
            .FirstOrDefault(element => !element.IsOffscreen && element.IsEnabled);
        Assert.NotNull(editor);
        MainWindow.SetForeground();
        MainWindow.Focus();
        editor.Focus();
        Keyboard.Type("Favorites");
        WaitUntil(() => editor.Patterns.Value.Pattern.Value == "Favorites", TimeSpan.FromSeconds(2));
        Keyboard.Press(VirtualKeyShort.RETURN);

        WaitUntil(() => HasName("Favorites"), TimeSpan.FromSeconds(5));
        Assert.True(HasName("Create new playlist"));
    }

    [Fact]
    public void S_shortcut_toggles_current_item_favorite_in_active_playlist()
    {
        WaitUntil(() => HasName("1 / 2"), TimeSpan.FromSeconds(10));
        var bounds = MainWindow.BoundingRectangle;
        Mouse.MoveTo(
            bounds.X + bounds.Width / 2,
            bounds.Y + bounds.Height - 50);
        WaitUntil(() => HasName("Playlists"), TimeSpan.FromSeconds(2));
        ClickButton("Playlists");
        ClickButton("Create new playlist");

        var editor = MainWindow.FindAllDescendants(cf => cf.ByName("Playlist name"))
            .FirstOrDefault(element => !element.IsOffscreen && element.IsEnabled);
        Assert.NotNull(editor);
        MainWindow.SetForeground();
        MainWindow.Focus();
        editor.Focus();
        Keyboard.Type("Favorites");
        Keyboard.Press(VirtualKeyShort.RETURN);
        WaitUntil(() => HasName("Favorites"), TimeSpan.FromSeconds(5));

        MainWindow.SetForeground();
        MainWindow.Focus();
        Keyboard.Type("s");
        WaitUntil(() => HasName("Remove current item from the active playlist"), TimeSpan.FromSeconds(5));

        Keyboard.Type("s");
        WaitUntil(() => HasName("Add current item to the active playlist"), TimeSpan.FromSeconds(5));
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
        }, TimeSpan.FromSeconds(2));
        (button ?? throw new InvalidOperationException($"The '{name}' button was not found."))
            .Patterns.Invoke.Pattern.Invoke();
    }

    private static (string Path, Action Cleanup) CreateTestData()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"diashow-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, FirstImage), OnePixelPng);
        File.WriteAllBytes(Path.Combine(folder, SecondImage), OnePixelPng);
        return (folder, () => Directory.Delete(folder, recursive: true));
    }

    private static readonly byte[] OnePixelPng =
        Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static void WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            Thread.Sleep(100);
        }

        Assert.True(condition(), "The expected UI state was not reached before the timeout.");
    }
}
