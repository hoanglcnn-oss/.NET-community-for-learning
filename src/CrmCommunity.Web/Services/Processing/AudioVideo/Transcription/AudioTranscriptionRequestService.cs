using System.Data;
using System.Security.Claims;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Processing.AudioVideo.Audio;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing.AudioVideo.Transcription;

public enum TranscriptionRegistrationOutcome
{
    QueuedNew,
    JobActive,
    TranscriptAvailable,
    RetryRequired,
    NotFound,
    Forbidden,
    AttachmentNotActive,
    ResourceNotAudio,
    ResourceNotReady,
    CanonicalObjectNotVerified
}

public sealed record TranscriptionRegistrationResult(
    TranscriptionRegistrationOutcome Outcome,
    Guid? ResourceId = null,
    Guid? AttachmentId = null,
    Guid? JobId = null,
    Guid? TranscriptionId = null,
    string? TranscriptionProfileId = null,
    string? TranscriptionProfileVersion = null,
    string? Detail = null);

/*
 * Đăng ký transcription job (STT) nguyên tử theo pseudocode đã chốt.
 *
 * Quyền sở hữu dữ liệu:
 * - Transcript thuộc Resource (không thuộc Attachment). Danh tính kết quả:
 *   ResourceId + TranscriptionProfileId + ProfileVersion.
 * - Nhiều Attachment của cùng Resource dùng chung transcript; mọi yêu cầu từ người dùng
 *   vẫn phải đi qua một Attachment Active và được cấp quyền theo ContextUnit.
 *
 * Hai lối vào tách biệt:
 * - RequestFromUserAsync: kiểm tra IResourceAccessPolicy (không có public entry point bỏ qua auth).
 * - RegisterAutomaticAsync (internal, trusted): pipeline gọi sau khi audio đã Ready + attachment Active.
 *
 * Transaction boundary & concurrency:
 * - Mọi thao tác đọc-kiểm tra-ghi nằm trong một transaction ReadCommitted ngắn, khóa dòng Resource
 *   bằng UPDLOCK/ROWLOCK (ResourceRegistryService.LockResourceByIdAsync) — cùng lock order với
 *   lifecycle (luôn khóa Resource trước rồi mới đọc/ghi dữ liệu con).
 * - Unique filtered index UX_ResourceJobs_ActiveTranscriptionIdentity là lớp bảo vệ thứ hai ở DB:
 *   nếu hai request vẫn đua nhau tạo job, một bên nhận lỗi 2601/2627; service rollback, đọc lại
 *   và trả job/transcript hiện có thay vì tạo trùng.
 * - Không giữ transaction trong lúc inference (inference không nằm trong slice này).
 * - STT thất bại không được đổi trạng thái Ready của audio Resource.
 */
public sealed class AudioTranscriptionRequestService(
    ResourceLabDbContext db,
    ResourceRegistryService registry,
    IResourceAccessPolicy accessPolicy,
    IOptions<AudioTranscriptionOptions> options,
    TimeProvider timeProvider)
{
    public const string JobType = "audio-transcription";
    private const string CanonicalRole = "canonical";

    private readonly AudioTranscriptionOptions _options = options.Value;

    // Lối vào công khai cho yêu cầu transcription/retry thủ công từ người dùng.
    // Bắt buộc kiểm tra quyền theo Attachment.ContextUnit trước khi đụng tới trạng thái Resource.
    public async Task<TranscriptionRegistrationResult> RequestFromUserAsync(
        Guid attachmentId,
        ClaimsPrincipal user,
        bool retry = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        var existingAttachment = await db.Attachments
            .AsNoTracking()
            .Where(a => a.Id == attachmentId)
            .Select(a => new { a.ContextUnit })
            .FirstOrDefaultAsync(ct);
        if (existingAttachment is null)
        {
            return new TranscriptionRegistrationResult(TranscriptionRegistrationOutcome.NotFound);
        }

        if (!accessPolicy.CanAccessUnit(user, existingAttachment.ContextUnit))
        {
            return new TranscriptionRegistrationResult(
                TranscriptionRegistrationOutcome.Forbidden,
                Detail: "User cannot access the attachment context unit.");
        }

        return await RegisterCoreAsync(attachmentId, user, retry, ct);
    }

    // Lối vào nội bộ tin cậy (pipeline gọi sau khi audio Ready + Attachment Active đã commit).
    // Internal để không mở public API có thể bỏ qua authorization.
    internal Task<TranscriptionRegistrationResult> RegisterAutomaticAsync(
        Guid attachmentId,
        CancellationToken ct = default) =>
        RegisterCoreAsync(attachmentId, user: null, retry: false, ct);

    /*
     * PSEUDOCODE (nghiệp vụ đã chốt):
     *   1. Xác định Attachment và Resource tương ứng.
     *   2. Kiểm tra hợp lệ: Attachment Active; Resource loại Audio, đang Ready;
     *      canonical object đã Verified. Với yêu cầu người dùng: kiểm tra quyền truy cập.
     *   3. Xác định TranscriptionProfileId + ProfileVersion đang cấu hình.
     *   4. Trong cơ chế đăng ký nguyên tử (transaction + row lock Resource):
     *        - Nếu transcript phù hợp đã tồn tại: trả kết quả hiện tại.
     *        - Nếu job phù hợp Queued/Running: trả job hiện tại.
     *        - Nếu job trước đó Failed: chỉ tạo job mới khi retry == true.
     *        - Chưa từng có transcript/job: tạo ResourceJob Queued với transcription identity.
     *   5. Commit và trả kết quả; không đổi trạng thái Ready của audio.
     */
    private async Task<TranscriptionRegistrationResult> RegisterCoreAsync(
        Guid attachmentId,
        ClaimsPrincipal? user,
        bool retry,
        CancellationToken ct)
    {
        var initial = await db.Attachments
            .AsNoTracking()
            .Where(a => a.Id == attachmentId)
            .Select(a => new { a.ResourceId })
            .FirstOrDefaultAsync(ct);
        if (initial is null)
        {
            return new TranscriptionRegistrationResult(TranscriptionRegistrationOutcome.NotFound);
        }

        var (profileId, profileVersion) = ResolveProfile();
        var resourceId = initial.ResourceId;
        var createdByUserId = user is null ? null : ResolveUserIdentity(user);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

            // Khóa dòng Resource theo đúng thứ tự lock của lifecycle/registry.
            var resource = await registry.LockResourceByIdAsync(resourceId, ct);
            if (resource is null)
            {
                await tx.RollbackAsync(ct);
                return new TranscriptionRegistrationResult(
                    TranscriptionRegistrationOutcome.NotFound,
                    ResourceId: resourceId,
                    AttachmentId: attachmentId);
            }

            var attachment = await db.Attachments
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == attachmentId, ct);
            if (attachment is null || attachment.ResourceId != resourceId)
            {
                await tx.RollbackAsync(ct);
                return new TranscriptionRegistrationResult(TranscriptionRegistrationOutcome.NotFound);
            }

            // Kiểm tra lại quyền trên dữ liệu đọc mới dưới lock (không tin bản đọc trước transaction).
            if (user is not null && !accessPolicy.CanAccessUnit(user, attachment.ContextUnit))
            {
                await tx.RollbackAsync(ct);
                return new TranscriptionRegistrationResult(
                    TranscriptionRegistrationOutcome.Forbidden,
                    ResourceId: resourceId,
                    AttachmentId: attachment.Id,
                    Detail: "User cannot access the attachment context unit.");
            }

            if (attachment.Status != ResourceAttachmentStatus.Active)
            {
                await tx.RollbackAsync(ct);
                return new TranscriptionRegistrationResult(
                    TranscriptionRegistrationOutcome.AttachmentNotActive,
                    ResourceId: resourceId,
                    AttachmentId: attachment.Id,
                    TranscriptionProfileId: profileId,
                    TranscriptionProfileVersion: profileVersion,
                    Detail: $"Attachment is '{attachment.Status}'.");
            }

            if (resource.ResourceType != ResourceObjectType.Audios)
            {
                await tx.RollbackAsync(ct);
                return new TranscriptionRegistrationResult(
                    TranscriptionRegistrationOutcome.ResourceNotAudio,
                    ResourceId: resourceId,
                    AttachmentId: attachment.Id,
                    TranscriptionProfileId: profileId,
                    TranscriptionProfileVersion: profileVersion);
            }

            if (resource.Status != ResourceStatus.Ready)
            {
                await tx.RollbackAsync(ct);
                return new TranscriptionRegistrationResult(
                    TranscriptionRegistrationOutcome.ResourceNotReady,
                    ResourceId: resourceId,
                    AttachmentId: attachment.Id,
                    TranscriptionProfileId: profileId,
                    TranscriptionProfileVersion: profileVersion,
                    Detail: $"Resource is '{resource.Status}'.");
            }

            var canonical = await db.ResourceObjects
                .AsNoTracking()
                .Where(o => o.ResourceId == resourceId &&
                            o.Role == CanonicalRole &&
                            o.Status == ResourceObjectStatus.Verified)
                .ToListAsync(ct);
            var verifiedCanonical = canonical.FirstOrDefault(IsUsableCanonicalAudio);
            if (verifiedCanonical is null)
            {
                await tx.RollbackAsync(ct);
                return new TranscriptionRegistrationResult(
                    TranscriptionRegistrationOutcome.CanonicalObjectNotVerified,
                    ResourceId: resourceId,
                    AttachmentId: attachment.Id,
                    TranscriptionProfileId: profileId,
                    TranscriptionProfileVersion: profileVersion);
            }

            var transcript = await db.AudioTranscriptions
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.ResourceId == resourceId &&
                                          t.TranscriptionProfileId == profileId &&
                                          t.TranscriptionProfileVersion == profileVersion, ct);
            if (transcript is not null)
            {
                await tx.RollbackAsync(ct);
                return new TranscriptionRegistrationResult(
                    TranscriptionRegistrationOutcome.TranscriptAvailable,
                    ResourceId: resourceId,
                    AttachmentId: attachment.Id,
                    TranscriptionId: transcript.Id,
                    TranscriptionProfileId: profileId,
                    TranscriptionProfileVersion: profileVersion);
            }

            var activeJob = await db.ResourceJobs
                .AsNoTracking()
                .Where(j => j.ResourceId == resourceId &&
                            j.JobType == JobType &&
                            j.TranscriptionProfileId == profileId &&
                            j.TranscriptionProfileVersion == profileVersion &&
                            (j.Status == ResourceJobStatus.Queued || j.Status == ResourceJobStatus.Running))
                .OrderByDescending(j => j.CreatedAtUtc)
                .FirstOrDefaultAsync(ct);
            if (activeJob is not null)
            {
                await tx.RollbackAsync(ct);
                return new TranscriptionRegistrationResult(
                    TranscriptionRegistrationOutcome.JobActive,
                    ResourceId: resourceId,
                    AttachmentId: attachment.Id,
                    JobId: activeJob.Id,
                    TranscriptionProfileId: profileId,
                    TranscriptionProfileVersion: profileVersion);
            }

            // Không còn job active; nếu có job terminal (Failed — hoặc Succeeded nhưng thiếu
            // transcript do trạng thái bất thường) thì cần yêu cầu retry rõ ràng.
            var latestTerminalJob = await db.ResourceJobs
                .AsNoTracking()
                .Where(j => j.ResourceId == resourceId &&
                            j.JobType == JobType &&
                            j.TranscriptionProfileId == profileId &&
                            j.TranscriptionProfileVersion == profileVersion)
                .OrderByDescending(j => j.CreatedAtUtc)
                .FirstOrDefaultAsync(ct);
            if (latestTerminalJob is not null && !retry)
            {
                await tx.RollbackAsync(ct);
                return new TranscriptionRegistrationResult(
                    TranscriptionRegistrationOutcome.RetryRequired,
                    ResourceId: resourceId,
                    AttachmentId: attachment.Id,
                    JobId: latestTerminalJob.Id,
                    TranscriptionProfileId: profileId,
                    TranscriptionProfileVersion: profileVersion,
                    Detail: $"Previous {JobType} job is '{latestTerminalJob.Status}'; explicit retry is required.");
            }

            var now = timeProvider.GetUtcNow();
            var newJob = new ResourceJob
            {
                Id = Guid.NewGuid(),
                ResourceId = resourceId,
                JobType = JobType,
                Status = ResourceJobStatus.Queued,
                AttemptCount = 0,
                ContextId = attachment.ContextId,
                ContextUnit = attachment.ContextUnit,
                FileName = attachment.FileName,
                AttachmentId = attachment.Id,
                CreatedByUserId = createdByUserId,
                TranscriptionProfileId = profileId,
                TranscriptionProfileVersion = profileVersion,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            db.ResourceJobs.Add(newJob);

            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return new TranscriptionRegistrationResult(
                    TranscriptionRegistrationOutcome.QueuedNew,
                    ResourceId: resourceId,
                    AttachmentId: attachment.Id,
                    JobId: newJob.Id,
                    TranscriptionProfileId: profileId,
                    TranscriptionProfileVersion: profileVersion);
            }
            catch (DbUpdateException ex) when (IsSqlUniqueViolation(ex))
            {
                // Lớp bảo vệ DB: một request khác đã thắng race và tạo job active/transcript.
                // Rollback, xóa tracked state và lặp lại để quan sát dữ liệu winner.
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
            }
            catch
            {
                // Transaction sẽ rollback khi dispose; gỡ job vừa Add để không rò rỉ tracked state.
                db.Entry(newJob).State = EntityState.Detached;
                throw;
            }
        }

        throw new InvalidOperationException(
            "Unable to register audio transcription job after concurrent state transition.");
    }

    private (string ProfileId, string ProfileVersion) ResolveProfile()
    {
        var profileId = _options.ProfileId?.Trim();
        var profileVersion = _options.ProfileVersion?.Trim();
        if (string.IsNullOrWhiteSpace(profileId) || profileId.Length > 64 ||
            string.IsNullOrWhiteSpace(profileVersion) || profileVersion.Length > 32)
        {
            throw new InvalidOperationException(
                "AudioTranscription ProfileId/ProfileVersion is missing or exceeds allowed length (64/32).");
        }

        return (profileId, profileVersion);
    }

    private static bool IsUsableCanonicalAudio(ResourceObject candidate) =>
        candidate.DurationSeconds.HasValue &&
        double.IsFinite(candidate.DurationSeconds.Value) &&
        candidate.DurationSeconds.Value > 0 &&
        AudioObjectMetadata.TryParse(candidate.AudioMetadataJson, out _, out _);

    private static string? ResolveUserIdentity(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? user.Identity?.Name
        ?? user.FindFirstValue(ClaimTypes.Email);

    private static bool IsSqlUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqlException sqlEx && (sqlEx.Number == 2601 || sqlEx.Number == 2627);
}
