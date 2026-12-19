using Parley.Core.Models;

namespace Parley.Core.Services;

public interface IParleyWorkspaceService : IAsyncDisposable
{
    Task<VaultRegistrationEntry> RegisterVaultAsync(RegisterVaultRequest request, CancellationToken cancellationToken = default);
    Task<VaultRegistrationEntry?> GetVaultAsync(string vaultId, CancellationToken cancellationToken = default);
    Task<VaultRegistrationEntry?> FindVaultByWorkingDirectoryAsync(string workingDirectory, CancellationToken cancellationToken = default);

    Task<FileThreadsDocument> GetFileThreadsAsync(string vaultId, string relativeFilePath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ThreadSummaryDto>> ListThreadsAsync(string vaultId, string? relativeFilePath, ThreadStatus? status, bool pendingOnly, CancellationToken cancellationToken = default);
    Task<ThreadSummaryDto?> GetThreadByIdAsync(string vaultId, string threadId, int? contextLines = null, CancellationToken cancellationToken = default);

    Task<ThreadSummaryDto> CreateThreadAsync(string vaultId, CreateThreadRequest request, CancellationToken cancellationToken = default);
    Task<ThreadSummaryDto> AddCommentAsync(string vaultId, string threadId, AddCommentRequest request, CancellationToken cancellationToken = default);
    Task<ThreadSummaryDto> UpdateCommentAsync(string vaultId, string threadId, string commentId, string body, CancellationToken cancellationToken = default);
    Task DeleteCommentAsync(string vaultId, string threadId, string commentId, CancellationToken cancellationToken = default);
    Task<ThreadSummaryDto> AddSuggestionAsync(string vaultId, string threadId, AddSuggestionRequest request, CancellationToken cancellationToken = default);
    Task<ThreadSummaryDto> DecideSuggestionAsync(string vaultId, string threadId, string suggestionId, SuggestionDecisionRequest request, CancellationToken cancellationToken = default);
    Task<ThreadSummaryDto> ResolveThreadAsync(string vaultId, string threadId, ResolveThreadRequest request, CancellationToken cancellationToken = default);
    Task<ThreadSummaryDto> ReanchorThreadAsync(string vaultId, string threadId, ReanchorThreadRequest request, CancellationToken cancellationToken = default);
    Task<bool> DeleteThreadAsync(string vaultId, string threadId, CancellationToken cancellationToken = default);
    Task<ThreadSummaryDto> SetThreadUnreadAsync(string vaultId, string threadId, bool unread, CancellationToken cancellationToken = default);
    Task<ThreadSummaryDto> SetThreadTagsAsync(string vaultId, string threadId, IReadOnlyList<string> tags, CancellationToken cancellationToken = default);
    Task<FileThreadsDocument> ReconcileBufferAsync(string vaultId, ReconcileBufferRequest request, CancellationToken cancellationToken = default);
    Task<bool> ReconcileDiskFileIfTrackedAsync(string vaultId, string relativeFilePath, CancellationToken cancellationToken = default);
    Task RenamePathAsync(string vaultId, RenameFileRequest request, CancellationToken cancellationToken = default);

    Task<ReviewBatchManifest> CreateBatchAsync(string vaultId, CreateBatchRequest request, CancellationToken cancellationToken = default);
    Task<ReviewBatchManifest?> GetBatchAsync(string vaultId, string batchId, int contextLines = 8, CancellationToken cancellationToken = default);
    Task<ThreadSummaryDto> UnsendThreadAsync(string vaultId, string threadId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ThreadSummaryDto>> RevertPendingThreadsForSessionAsync(string vaultId, string sessionId, CancellationToken cancellationToken = default);
    Task<int> RevertOrphanedPendingThreadsAsync(string vaultId, IReadOnlySet<string> liveSessionIds, CancellationToken cancellationToken = default);
    Task<int> CountPendingAgentThreadsAsync(CancellationToken cancellationToken = default);
}

public interface IDomainEventSink
{
    void Publish(string vaultId, string eventName, string? filePath = null, string? threadId = null, string? batchId = null, byte[]? payload = null);
}

public sealed class NullDomainEventSink : IDomainEventSink
{
    public static NullDomainEventSink Instance { get; } = new();
    public void Publish(string vaultId, string eventName, string? filePath = null, string? threadId = null, string? batchId = null, byte[]? payload = null) { }
}
