using System.Text;
using System.Text.Json.Nodes;
using Tsuyu;
using Xunit;

namespace Tsuyu.Tests;

public sealed class LocalVaultAndSettingsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"tsuyu-local-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task LocalVaultStore_FullLifecycle_BookmarksCollectionsAttachments()
    {
        var vaultDir = Path.Combine(_tempDir, "vault");
        using var store = new LocalVaultStore(vaultDir);

        var init = await store.InitVaultAsync();
        Assert.Equal("local/vault", init["repo"]?.GetValue<string>());
        Assert.Equal("local", init["storageMode"]?.GetValue<string>());
        Assert.True(init["initialized"]?.GetValue<bool>());

        var state0 = await store.PullStateAsync();
        Assert.Equal("local", state0["storageMode"]?.GetValue<string>());
        Assert.Empty(state0["collections"]!.AsArray());
        Assert.Empty(state0["items"]!.AsArray());

        // Save collection
        var col = new CollectionItem { Id = "recetas", Title = "Recetas", Icon = "REC", Pill = "amber" };
        await store.SaveCollectionsAsync([col]);
        var cols = await store.GetCollectionsAsync();
        Assert.Single(cols);
        Assert.Equal("Recetas", cols[0].Title);

        // Save attachment
        var pngStub = Encoding.UTF8.GetBytes("PNG_DATA_TEST");
        await store.SaveAttachmentAsync("att_test_1.png", pngStub);
        var loadedAtt = await store.GetAttachmentAsync("att_test_1.png");
        Assert.Equal(pngStub, loadedAtt);

        // Save note with snapshot & thumbnail
        var note = Models.MakeBookmark("", title: "Pasta al pesto", note: "![foto](/api/attachments/att_test_1.png)", collectionId: "recetas", type: "note");
        note.SnapshotPath = $"snapshots/{note.Id}.md";
        note.ThumbnailPath = $"thumbnails/{note.Id}.png";
        await store.SaveBookmarksAsync(
            [note],
            snapshots: new Dictionary<string, string> { [note.Id] = "# Pasta al pesto\n" },
            thumbnails: new Dictionary<string, byte[]> { [note.ThumbnailPath] = pngStub });

        var loaded = await store.GetBookmarkAsync(note.Id);
        Assert.NotNull(loaded);
        Assert.Equal("Pasta al pesto", loaded!.Title);
        Assert.Equal("recetas", loaded.CollectionId);
        Assert.Equal("# Pasta al pesto\n", await store.GetSnapshotAsync(note.Id));
        Assert.Equal(pngStub, await store.GetThumbnailAsync(note.ThumbnailPath!));

        // Soft delete -> Trash
        await store.DeleteBookmarkAsync(note.Id, permanent: false);
        var trashed = await store.GetBookmarkAsync(note.Id);
        Assert.True(trashed!.Trashed);

        // Permanent delete
        await store.DeleteBookmarkAsync(note.Id, permanent: true);
        Assert.Null(await store.GetBookmarkAsync(note.Id));
        Assert.Empty(await store.GetIndexAsync());
    }

    [Fact]
    public async Task LocalVaultStore_RejectsPathTraversal()
    {
        using var store = new LocalVaultStore(Path.Combine(_tempDir, "vault2"));
        await store.InitVaultAsync();
        await Assert.ThrowsAsync<TsuyuException>(() => store.GetThumbnailAsync("../../etc/passwd"));
    }

    [Fact]
    public void RuntimeSettings_PersistsAndCreatesLocalStore()
    {
        var dataDir = Path.Combine(_tempDir, "data");
        var fresh = RuntimeSettings.LoadFromDisk(dataDir);
        Assert.False(fresh.IsConfigured);

        fresh.StorageMode = "local";
        fresh.LocalVaultPath = Path.Combine(dataDir, "vault");
        fresh.ApiKey = "secret-test-key";
        fresh.SaveToDisk(dataDir);

        var reloaded = RuntimeSettings.LoadFromDisk(dataDir);
        Assert.True(reloaded.IsConfigured);
        Assert.Equal("local", reloaded.StorageMode);
        Assert.Equal("secret-test-key", reloaded.ApiKey);

        using var store = reloaded.CreateStore();
        Assert.Equal("local", store.StorageKind);
        Assert.Equal("local/vault", store.FullName);
    }
}
