using System.Text;

namespace diashow.Tests;

public sealed class PlaylistStoreTests
{
    [Fact]
    public async Task Store_persists_data_and_scopes_playlists_and_memberships_by_folder()
    {
        var fixture = new StoreFixture();
        try
        {
            var store = new PlaylistStore(fixture.DatabasePath);
            var firstFolder = fixture.CreateFolder("first");
            var secondFolder = fixture.CreateFolder("second");
            var playlist = await store.CreatePlaylistAsync(firstFolder, "  Travel  ");
            await store.SetMembershipAsync(firstFolder, playlist.Id, "sub/photo.jpg", true);
            await store.SetActivePlaylistAsync(firstFolder, null);

            var firstSnapshot = await store.LoadFolderAsync(firstFolder);
            var secondSnapshot = await store.LoadFolderAsync(secondFolder);
            var retainedMemberships = await store.GetMembershipsAsync(firstFolder, playlist.Id);
            var databaseHeader = await File.ReadAllBytesAsync(fixture.DatabasePath);

            Assert.Equal("Travel", firstSnapshot.Playlists.Single().Name);
            Assert.Null(firstSnapshot.ActivePlaylistId);
            Assert.Empty(firstSnapshot.ActiveRelativePaths);
            Assert.Contains("sub/photo.jpg", retainedMemberships);
            Assert.Empty(secondSnapshot.Playlists);
            Assert.Equal("SQLite format 3\0", Encoding.ASCII.GetString(databaseHeader, 0, 16));
        }
        finally
        {
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task Creating_playlist_activates_it_and_membership_is_restored()
    {
        var fixture = new StoreFixture();
        try
        {
            var folder = fixture.CreateFolder("photos");
            var store = new PlaylistStore(fixture.DatabasePath);
            var playlist = await store.CreatePlaylistAsync(folder, "Favorites");
            await store.SetMembershipAsync(folder, playlist.Id, "2026/photo.jpg", true);

            var snapshot = await new PlaylistStore(fixture.DatabasePath).LoadFolderAsync(folder);

            Assert.Equal(playlist.Id, snapshot.ActivePlaylistId);
            Assert.Contains("2026/photo.jpg", snapshot.ActiveRelativePaths);
        }
        finally
        {
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task Duplicate_names_are_trimmed_and_case_insensitive_per_folder()
    {
        var fixture = new StoreFixture();
        try
        {
            var folder = fixture.CreateFolder("photos");
            var store = new PlaylistStore(fixture.DatabasePath);
            await store.CreatePlaylistAsync(folder, "Favorites");

            var error = await Assert.ThrowsAsync<PlaylistNameException>(
                () => store.CreatePlaylistAsync(folder, " favorites "));

            Assert.Equal(PlaylistNameError.Duplicate, error.Error);
        }
        finally
        {
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task Names_reject_empty_and_more_than_100_text_elements()
    {
        var fixture = new StoreFixture();
        try
        {
            var folder = fixture.CreateFolder("photos");
            var store = new PlaylistStore(fixture.DatabasePath);

            var emptyError = await Assert.ThrowsAsync<PlaylistNameException>(
                () => store.CreatePlaylistAsync(folder, "  "));
            var lengthError = await Assert.ThrowsAsync<PlaylistNameException>(
                () => store.CreatePlaylistAsync(folder, string.Concat(Enumerable.Repeat("e\u0301", 101))));

            Assert.Equal(PlaylistNameError.Empty, emptyError.Error);
            Assert.Equal(PlaylistNameError.TooLong, lengthError.Error);
        }
        finally
        {
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task Active_playlist_cannot_be_deleted_but_other_playlists_can()
    {
        var fixture = new StoreFixture();
        try
        {
            var folder = fixture.CreateFolder("photos");
            var store = new PlaylistStore(fixture.DatabasePath);
            var active = await store.CreatePlaylistAsync(folder, "Active");
            var other = await store.CreatePlaylistAsync(folder, "Other");

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.DeletePlaylistAsync(folder, other.Id));
            await store.SetActivePlaylistAsync(folder, active.Id);
            await store.DeletePlaylistAsync(folder, other.Id);

            Assert.Single((await store.LoadFolderAsync(folder)).Playlists);
        }
        finally
        {
            fixture.Dispose();
        }
    }

    private sealed class StoreFixture : IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(), $"diashow-playlist-store-{Guid.NewGuid():N}");

        public string DatabasePath => Path.Combine(_root, "playlists.db");

        public string CreateFolder(string name)
        {
            var path = Path.Combine(_root, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
    }
}
