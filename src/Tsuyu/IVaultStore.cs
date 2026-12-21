using System.Text.Json.Nodes;

namespace Tsuyu;

/// <summary>
/// Common storage contract for both private GitHub repositories (<see cref="GitHubVaultStore"/>)
/// and local filesystem vaults (<see cref="LocalVaultStore"/>).
/// </summary>
public interface IVaultStore : IDisposable
{
    string FullName { get; }
    string Branch { get; }
    string StorageKind { get; }

    Task<JsonObject> InitVaultAsync(bool createIfMissing = true, CancellationToken ct = default);
    Task<string?> TryGetHeadShaAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
    Task<JsonObject> PullStateAsync(CancellationToken ct = default);
    Task<JsonObject> GetConfigAsync(CancellationToken ct = default, string? gitRef = null);
    Task<CommitResult> SaveConfigAsync(JsonObject config, string message = "chore(config): update config", CancellationToken ct = default);
    Task<List<CollectionItem>> GetCollectionsAsync(CancellationToken ct = default, string? gitRef = null);
    Task<List<SmartFilter>> GetFiltersAsync(CancellationToken ct = default, string? gitRef = null);
    Task<CommitResult> SaveCollectionsAsync(List<CollectionItem> collections, string message = "chore(collections): update collections", CancellationToken ct = default);
    Task<List<BookmarkIndexEntry>> GetIndexAsync(CancellationToken ct = default, string? gitRef = null);
    Task<Bookmark?> GetBookmarkAsync(string id, CancellationToken ct = default);
    Task<string?> GetSnapshotAsync(string id, CancellationToken ct = default);
    Task<byte[]?> GetThumbnailAsync(string path, CancellationToken ct = default);
    Task<byte[]?> GetAttachmentAsync(string fileName, CancellationToken ct = default);
    Task<CommitResult> SaveAttachmentAsync(string fileName, byte[] bytes, CancellationToken ct = default);
    Task<CommitResult> SaveBookmarksAsync(
        IReadOnlyList<Bookmark> bookmarks,
        IDictionary<string, string>? snapshots = null,
        IDictionary<string, byte[]>? thumbnails = null,
        List<CollectionItem>? collections = null,
        string? message = null,
        CancellationToken ct = default);
    Task<CommitResult> DeleteBookmarkAsync(string id, bool permanent = false, CancellationToken ct = default);
    Task<JsonObject> GetStatusAsync(CancellationToken ct = default);
}
