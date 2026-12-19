using System.Text.Json.Serialization;
using Parley.Core.Models;

namespace Parley.Core.Serialization;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(FileThreadsDocument))]
[JsonSerializable(typeof(CommentThread))]
[JsonSerializable(typeof(IReadOnlyList<CommentThread>))]
[JsonSerializable(typeof(ThreadSummaryDto))]
[JsonSerializable(typeof(IReadOnlyList<ThreadSummaryDto>))]
[JsonSerializable(typeof(SetThreadUnreadRequest))]
[JsonSerializable(typeof(SetThreadTagsRequest))]
[JsonSerializable(typeof(SkillTargetStatusDto))]
[JsonSerializable(typeof(IReadOnlyList<SkillTargetStatusDto>))]
[JsonSerializable(typeof(SkillInstallStatusDto))]
[JsonSerializable(typeof(RuntimeLockInfo))]
[JsonSerializable(typeof(VaultRegistryDocument))]
[JsonSerializable(typeof(VaultRegistrationEntry))]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(RegisterVaultRequest))]
[JsonSerializable(typeof(CreateThreadRequest))]
[JsonSerializable(typeof(AddCommentRequest))]
[JsonSerializable(typeof(UpdateCommentRequest))]
[JsonSerializable(typeof(AddSuggestionRequest))]
[JsonSerializable(typeof(SuggestionDecisionRequest))]
[JsonSerializable(typeof(ResolveThreadRequest))]
[JsonSerializable(typeof(ReanchorThreadRequest))]
[JsonSerializable(typeof(ReconcileBufferRequest))]
[JsonSerializable(typeof(RenameFileRequest))]
[JsonSerializable(typeof(CreateBatchRequest))]
[JsonSerializable(typeof(ReviewBatchManifest))]
[JsonSerializable(typeof(DomainEventEnvelope))]
[JsonSerializable(typeof(BatchDispatchedPayload))]
[JsonSerializable(typeof(QuestionAskedPayload))]
[JsonSerializable(typeof(HelloPayload))]
[JsonSerializable(typeof(ErrorResponse))]
public partial class ParleyJsonContext : JsonSerializerContext
{
    public static ParleyJsonContext Compact { get; } = new(new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    });
}
