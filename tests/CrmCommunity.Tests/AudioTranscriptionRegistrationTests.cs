using System.Security.Claims;
using System.Security.Cryptography;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Lifecycle;
using CrmCommunity.Web.Services.Processing.AudioVideo.Audio;
using CrmCommunity.Web.Services.Processing.AudioVideo.Transcription;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CrmCommunity.Tests;

public sealed class AudioTranscriptionRegistrationTests
{
    private const string OwnerScope = "LAB00001";
    private static readonly string CanonicalKeyName = FfmpegAudioProcessor.OutputFileName;

    [Fact]
    public void AudioTranscriptionOptions_DefaultsToSmallMultilingualProfileIdentity_WithoutModelPath()
    {
        var options = new AudioTranscriptionOptions();

        Assert.Equal("audio-whisper-small", AudioTranscriptionOptions.DefaultProfileId);
        Assert.Equal("1", AudioTranscriptionOptions.DefaultProfileVersion);
        Assert.Equal(AudioTranscriptionOptions.DefaultProfileId, options.ProfileId);
        Assert.Equal(AudioTranscriptionOptions.DefaultProfileVersion, options.ProfileVersion);
        Assert.True(options.ProfileId.Length <= 64);
        Assert.True(options.ProfileVersion.Length <= 32);
        Assert.Null(typeof(AudioTranscriptionOptions).GetProperty("ModelPath"));
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task UploadAudio_PublishedNew_Reused_And_Restored_RegisterExactlyOneActiveJob()
    {
        var conn = GetIsolatedConnectionString();
        var dbOptions = CreateDbOptions(conn);
        var workspaceRoot = Path.Combine(Path.GetTempPath(), "stt-07c1-upload-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var setup = new ResourceLabDbContext(dbOptions))
            {
                await setup.Database.MigrateAsync();
            }

            var workspace = new LocalWorkspaceManager(workspaceRoot);
            var workspaceOptions = new WorkspaceOptions();
            var audioOptions = new AudioProcessingOptions();
            var scanner = CreateCleanScanner();
            var processor = CreateFakeProcessor();
            var storage = CreateFakeStorage();

            await using var db = new ResourceLabDbContext(dbOptions);
            var registry = new ResourceRegistryService(db, TimeProvider.System);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
            var transcription = new AudioTranscriptionRequestService(
                db, registry, new PoCResourceAccessPolicy(), Options.Create(new AudioTranscriptionOptions()), TimeProvider.System);
            var pipeline = CreatePipeline(db, workspace, workspaceOptions, audioOptions, scanner, processor, storage, transcription);

            // 1. Upload audio mới -> PublishedNew -> tự động tạo đúng một STT job Queued.
            var payload1 = NewWebmPayload(1);
            var first = await pipeline.UploadAsync(new AudioUploadRequest(
                new MemoryStream(payload1), "first.webm", "mxh", OwnerScope, "ctx-pub", OwnerScope));
            Assert.Equal(AudioUploadOutcome.PublishedNew, first.Outcome);
            Assert.NotNull(first.ResourceId);
            Assert.NotNull(first.AttachmentId);

            var firstJob = Assert.Single(await db.ResourceJobs.AsNoTracking()
                .Where(j => j.ResourceId == first.ResourceId)
                .ToListAsync());
            Assert.Equal(AudioTranscriptionRequestService.JobType, firstJob.JobType);
            Assert.Equal(ResourceJobStatus.Queued, firstJob.Status);
            Assert.Equal(first.AttachmentId, firstJob.AttachmentId);
            Assert.Equal(AudioTranscriptionOptions.DefaultProfileId, firstJob.TranscriptionProfileId);
            Assert.Equal(AudioTranscriptionOptions.DefaultProfileVersion, firstJob.TranscriptionProfileVersion);
            Assert.Null(firstJob.CreatedByUserId);
            Assert.Equal(OwnerScope, firstJob.ContextUnit);
            Assert.Equal(ResourceStatus.Ready,
                (await db.Resources.AsNoTracking().SingleAsync(r => r.Id == first.ResourceId)).Status);

            // 2. Upload trùng (ReusedReady) khi job đang Active -> không tạo job trùng.
            var reused = await pipeline.UploadAsync(new AudioUploadRequest(
                new MemoryStream(payload1), "reused.webm", "mxh", OwnerScope, "ctx-reuse", OwnerScope));
            Assert.Equal(AudioUploadOutcome.ReusedReady, reused.Outcome);
            Assert.Equal(first.ResourceId, reused.ResourceId);
            Assert.NotEqual(first.AttachmentId, reused.AttachmentId);
            Assert.Equal(1, await db.ResourceJobs.CountAsync(j => j.ResourceId == first.ResourceId));

            // 3. Giả lập transcript đã tồn tại -> upload trùng không tạo thêm job; transcript dùng chung theo Resource.
            await using (var seedResultDb = new ResourceLabDbContext(dbOptions))
            {
                var now = DateTimeOffset.UtcNow;
                seedResultDb.AudioTranscriptions.Add(new AudioTranscription
                {
                    Id = Guid.NewGuid(),
                    ResourceId = first.ResourceId!.Value,
                    TranscriptionProfileId = AudioTranscriptionOptions.DefaultProfileId,
                    TranscriptionProfileVersion = AudioTranscriptionOptions.DefaultProfileVersion,
                    TranscriptText = "xin chao",
                    SegmentsJson = "[{\"start\":0,\"end\":1,\"text\":\"xin chao\"}]",
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
                await seedResultDb.SaveChangesAsync();
            }

            var reusedWithTranscript = await pipeline.UploadAsync(new AudioUploadRequest(
                new MemoryStream(payload1), "reused2.webm", "mxh", OwnerScope, "ctx-reuse2", OwnerScope));
            Assert.Equal(AudioUploadOutcome.ReusedReady, reusedWithTranscript.Outcome);
            Assert.Equal(1, await db.ResourceJobs.CountAsync(j => j.ResourceId == first.ResourceId));
            Assert.Equal(1, await db.AudioTranscriptions.CountAsync(t => t.ResourceId == first.ResourceId));

            // 4. Nhánh ReusedReady từ resource đã Ready nhưng chưa từng có job -> tự động đăng ký job.
            var payload2 = NewWebmPayload(2);
            var seededReuse = await SeedReadyAudioAsync(dbOptions, OwnerScope, Sha256Hex(payload2));
            Assert.Equal(0, await db.ResourceJobs.CountAsync(j => j.ResourceId == seededReuse.ResourceId));

            var reusedNoJob = await pipeline.UploadAsync(new AudioUploadRequest(
                new MemoryStream(payload2), "reuse-branch.webm", "mxh", OwnerScope, "ctx-reuse-branch", OwnerScope));
            Assert.Equal(AudioUploadOutcome.ReusedReady, reusedNoJob.Outcome);
            Assert.Equal(seededReuse.ResourceId, reusedNoJob.ResourceId);
            Assert.Equal(1, await db.ResourceJobs.CountAsync(j => j.ResourceId == seededReuse.ResourceId));

            // 5. Nhánh RestoredFromPendingDeletion -> tự động đăng ký job.
            var payload3 = NewWebmPayload(3);
            var seededRestore = await SeedReadyAudioAsync(dbOptions, OwnerScope, Sha256Hex(payload3));
            await using (var markPendingDb = new ResourceLabDbContext(dbOptions))
            {
                var resource = await markPendingDb.Resources.SingleAsync(r => r.Id == seededRestore.ResourceId);
                resource.Status = ResourceStatus.PendingDeletion;
                resource.PendingDeletionSinceUtc = DateTimeOffset.UtcNow;
                await markPendingDb.SaveChangesAsync();
            }

            var restored = await pipeline.UploadAsync(new AudioUploadRequest(
                new MemoryStream(payload3), "restore-branch.webm", "mxh", OwnerScope, "ctx-restore-branch", OwnerScope));
            Assert.Equal(AudioUploadOutcome.RestoredFromPendingDeletion, restored.Outcome);
            Assert.Equal(seededRestore.ResourceId, restored.ResourceId);
            Assert.Equal(1, await db.ResourceJobs.CountAsync(j => j.ResourceId == seededRestore.ResourceId));

            // 6. Video job hiện có (transcription identity null) không bị ảnh hưởng bởi unique index STT.
            await using (var videoDb = new ResourceLabDbContext(dbOptions))
            {
                var now = DateTimeOffset.UtcNow;
                for (var i = 0; i < 2; i++)
                {
                    videoDb.ResourceJobs.Add(new ResourceJob
                    {
                        Id = Guid.NewGuid(),
                        ResourceId = first.ResourceId,
                        JobType = "video-hls-transcode",
                        Status = ResourceJobStatus.Queued,
                        CreatedAtUtc = now,
                        UpdatedAtUtc = now
                    });
                }

                await videoDb.SaveChangesAsync();
                Assert.Equal(2, await videoDb.ResourceJobs.CountAsync(j =>
                    j.ResourceId == first.ResourceId && j.JobType == "video-hls-transcode"));
            }
        }
        finally
        {
            await CleanupAsync(dbOptions, workspaceRoot);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task Registration_RejectsInvalidState_Unauthorized_And_SoftDeletedAttachment()
    {
        var conn = GetIsolatedConnectionString();
        var dbOptions = CreateDbOptions(conn);
        try
        {
            await using (var setup = new ResourceLabDbContext(dbOptions))
            {
                await setup.Database.MigrateAsync();
            }

            var seeded = await SeedReadyAudioAsync(dbOptions, OwnerScope);

            // Thêm Attachment Active thứ hai để khi soft-delete attachment đầu, Resource vẫn Ready.
            Guid secondAttachmentId;
            await using (var addAttachmentDb = new ResourceLabDbContext(dbOptions))
            {
                var now = DateTimeOffset.UtcNow;
                secondAttachmentId = Guid.NewGuid();
                addAttachmentDb.Attachments.Add(new ResourceAttachment
                {
                    Id = secondAttachmentId,
                    ContextId = "ctx-b",
                    ContextUnit = OwnerScope,
                    ResourceId = seeded.ResourceId,
                    FileName = "audio-b.webm",
                    Status = ResourceAttachmentStatus.Active,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
                await addAttachmentDb.SaveChangesAsync();
            }

            await using var db = new ResourceLabDbContext(dbOptions);
            var service = CreateService(db);

            // 5. Người dùng không có quyền truy cập bị từ chối; chưa có job nào được tạo.
            var outsider = User("outsider@demo.local");
            var forbidden = await service.RequestFromUserAsync(seeded.AttachmentId, outsider);
            Assert.Equal(TranscriptionRegistrationOutcome.Forbidden, forbidden.Outcome);
            var anonymous = await service.RequestFromUserAsync(seeded.AttachmentId, new ClaimsPrincipal(new ClaimsIdentity()));
            Assert.Equal(TranscriptionRegistrationOutcome.Forbidden, anonymous.Outcome);
            Assert.Equal(0, await db.ResourceJobs.CountAsync(j => j.ResourceId == seeded.ResourceId));

            // 6. Retry chỉ khi có yêu cầu rõ ràng + 8. Attachment SoftDeleted không dùng để đăng ký job mới.
            var owner = User("owner@demo.local");
            var queued = await service.RequestFromUserAsync(seeded.AttachmentId, owner);
            Assert.Equal(TranscriptionRegistrationOutcome.QueuedNew, queued.Outcome);
            await using (var failJobDb = new ResourceLabDbContext(dbOptions))
            {
                await failJobDb.ResourceJobs
                    .Where(j => j.Id == queued.JobId)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, ResourceJobStatus.Failed));
            }

            await using (var lifecycleDb = new ResourceLabDbContext(dbOptions))
            {
                var lifecycle = new ResourceLifecycleService(
                    lifecycleDb,
                    new ResourceRegistryService(lifecycleDb, TimeProvider.System),
                    Options.Create(new LifecycleOptions()),
                    TimeProvider.System);
                var softDeleted = await lifecycle.SoftDeleteAttachmentAsync(seeded.AttachmentId);
                Assert.Equal(AttachmentMutationOutcome.SoftDeleted, softDeleted.Outcome);
                Assert.Equal(ResourceStatus.Ready, softDeleted.ResourceStatus);
            }

            var softDeletedRetry = await service.RequestFromUserAsync(seeded.AttachmentId, owner, retry: true);
            Assert.Equal(TranscriptionRegistrationOutcome.AttachmentNotActive, softDeletedRetry.Outcome);
            Assert.Equal(1, await db.ResourceJobs.CountAsync(j => j.ResourceId == seeded.ResourceId));

            var activeAttachmentRetry = await service.RequestFromUserAsync(secondAttachmentId, owner, retry: true);
            Assert.Equal(TranscriptionRegistrationOutcome.QueuedNew, activeAttachmentRetry.Outcome);
            Assert.Equal(2, await db.ResourceJobs.CountAsync(j => j.ResourceId == seeded.ResourceId));
            Assert.Equal(1, await db.ResourceJobs.CountAsync(j =>
                j.ResourceId == seeded.ResourceId &&
                (j.Status == ResourceJobStatus.Queued || j.Status == ResourceJobStatus.Running)));

            // 4. Audio chưa Ready hoặc canonical chưa Verified bị từ chối.
            var pending = await SeedDirectCanonicalAudioAsync(dbOptions, ResourceStatus.Pending, ResourceObjectType.Audios, ResourceObjectStatus.Verified);
            var pendingResult = await service.RequestFromUserAsync(pending.AttachmentId, owner);
            Assert.Equal(TranscriptionRegistrationOutcome.ResourceNotReady, pendingResult.Outcome);

            var unverified = await SeedDirectCanonicalAudioAsync(dbOptions, ResourceStatus.Ready, ResourceObjectType.Audios, ResourceObjectStatus.Stored);
            var unverifiedResult = await service.RequestFromUserAsync(unverified.AttachmentId, owner);
            Assert.Equal(TranscriptionRegistrationOutcome.CanonicalObjectNotVerified, unverifiedResult.Outcome);

            var notAudio = await SeedDirectCanonicalAudioAsync(dbOptions, ResourceStatus.Ready, ResourceObjectType.Videos, ResourceObjectStatus.Verified);
            var notAudioResult = await service.RequestFromUserAsync(notAudio.AttachmentId, owner);
            Assert.Equal(TranscriptionRegistrationOutcome.ResourceNotAudio, notAudioResult.Outcome);
        }
        finally
        {
            await CleanupAsync(dbOptions, workspaceRoot: null);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task FailedJob_RequiresExplicitRetry_ConcurrentRequests_AndUniqueIndexGuard()
    {
        var conn = GetIsolatedConnectionString();
        var dbOptions = CreateDbOptions(conn);
        try
        {
            await using (var setup = new ResourceLabDbContext(dbOptions))
            {
                await setup.Database.MigrateAsync();
            }

            var seeded = await SeedReadyAudioAsync(dbOptions, OwnerScope);
            var owner = User("owner@demo.local");

            Guid firstJobId;
            await using (var db = new ResourceLabDbContext(dbOptions))
            {
                var service = CreateService(db);
                Assert.Equal(TranscriptionRegistrationOutcome.QueuedNew, (await service.RegisterAutomaticAsync(seeded.AttachmentId)).Outcome);
                var firstActive = await service.RequestFromUserAsync(seeded.AttachmentId, owner, retry: true);
                Assert.Equal(TranscriptionRegistrationOutcome.JobActive, firstActive.Outcome);
                Assert.NotNull(firstActive.JobId);
                firstJobId = firstActive.JobId!.Value;

                // Job Failed -> automatic hoặc user không retry đều không tạo job mới.
                await db.ResourceJobs
                    .Where(j => j.Id == firstJobId)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, ResourceJobStatus.Failed));
            }

            await using (var db = new ResourceLabDbContext(dbOptions))
            {
                var service = CreateService(db);
                var automaticAfterFailure = await service.RegisterAutomaticAsync(seeded.AttachmentId);
                Assert.Equal(TranscriptionRegistrationOutcome.RetryRequired, automaticAfterFailure.Outcome);
                Assert.Equal(firstJobId, automaticAfterFailure.JobId);

                var noRetry = await service.RequestFromUserAsync(seeded.AttachmentId, owner, retry: false);
                Assert.Equal(TranscriptionRegistrationOutcome.RetryRequired, noRetry.Outcome);
                Assert.Equal(1, await db.ResourceJobs.CountAsync(j => j.ResourceId == seeded.ResourceId));

                var retry = await service.RequestFromUserAsync(seeded.AttachmentId, owner, retry: true);
                Assert.Equal(TranscriptionRegistrationOutcome.QueuedNew, retry.Outcome);
                Assert.NotNull(retry.JobId);
                Assert.NotEqual(firstJobId, retry.JobId);
                Assert.Equal(2, await db.ResourceJobs.CountAsync(j => j.ResourceId == seeded.ResourceId));
                Assert.Equal(1, await db.ResourceJobs.CountAsync(j =>
                    j.ResourceId == seeded.ResourceId && j.Status == ResourceJobStatus.Queued));

                await db.ResourceJobs
                    .Where(j => j.Id == retry.JobId)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, ResourceJobStatus.Failed));
            }

            // 3. Hai request đồng thời trên hai DbContext/connection khác nhau -> chỉ một job được tạo.
            using var barrier = new Barrier(2);
            async Task<TranscriptionRegistrationResult> ConcurrentRequestAsync()
            {
                await using var db = new ResourceLabDbContext(dbOptions);
                var service = CreateService(db);
                barrier.SignalAndWait();
                return await service.RequestFromUserAsync(seeded.AttachmentId, owner, retry: true);
            }

            var concurrentResults = await Task.WhenAll(Task.Run(ConcurrentRequestAsync), Task.Run(ConcurrentRequestAsync));
            Assert.Equal(1, concurrentResults.Count(r => r.Outcome == TranscriptionRegistrationOutcome.QueuedNew));
            Assert.Equal(1, concurrentResults.Count(r => r.Outcome == TranscriptionRegistrationOutcome.JobActive));
            Assert.Equal(concurrentResults[0].JobId, concurrentResults[1].JobId);
            Assert.Equal(3, await CountJobsAsync(dbOptions, seeded.ResourceId));
            Assert.Equal(1, await CountActiveJobsAsync(dbOptions, seeded.ResourceId));

            // Unique filtered index thực sự chặn job active trùng trên SQL Server (2601/2627).
            var uniqueViolation = await Assert.ThrowsAsync<DbUpdateException>(async () =>
            {
                await using var duplicateDb = new ResourceLabDbContext(dbOptions);
                var now = DateTimeOffset.UtcNow;
                duplicateDb.ResourceJobs.Add(new ResourceJob
                {
                    Id = Guid.NewGuid(),
                    ResourceId = seeded.ResourceId,
                    JobType = AudioTranscriptionRequestService.JobType,
                    Status = ResourceJobStatus.Queued,
                    TranscriptionProfileId = AudioTranscriptionOptions.DefaultProfileId,
                    TranscriptionProfileVersion = AudioTranscriptionOptions.DefaultProfileVersion,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
                await duplicateDb.SaveChangesAsync();
            });
            var sqlException = Assert.IsType<SqlException>(uniqueViolation.InnerException);
            Assert.Contains(sqlException.Number, new[] { 2601, 2627 });
        }
        finally
        {
            await CleanupAsync(dbOptions, workspaceRoot: null);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task ProfileChangeCreatesNewIdentity_TranscriptUniqueConstraint_AndSharedAcrossAttachments()
    {
        var conn = GetIsolatedConnectionString();
        var dbOptions = CreateDbOptions(conn);
        try
        {
            await using (var setup = new ResourceLabDbContext(dbOptions))
            {
                await setup.Database.MigrateAsync();
            }

            var seeded = await SeedReadyAudioAsync(dbOptions, OwnerScope);
            Guid secondAttachmentId;
            await using (var addAttachmentDb = new ResourceLabDbContext(dbOptions))
            {
                var now = DateTimeOffset.UtcNow;
                secondAttachmentId = Guid.NewGuid();
                addAttachmentDb.Attachments.Add(new ResourceAttachment
                {
                    Id = secondAttachmentId,
                    ContextId = "ctx-second",
                    ContextUnit = OwnerScope,
                    ResourceId = seeded.ResourceId,
                    FileName = "second.webm",
                    Status = ResourceAttachmentStatus.Active,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
                await addAttachmentDb.SaveChangesAsync();
            }

            var owner = User("owner@demo.local");
            Guid transcriptId;
            Guid jobProfileA;
            await using (var db = new ResourceLabDbContext(dbOptions))
            {
                var service = CreateService(db);
                var firstJob = await service.RegisterAutomaticAsync(seeded.AttachmentId);
                Assert.Equal(TranscriptionRegistrationOutcome.QueuedNew, firstJob.Outcome);
                jobProfileA = firstJob.JobId!.Value;

                await using var transcriptDb = new ResourceLabDbContext(dbOptions);
                transcriptId = Guid.NewGuid();
                var now = DateTimeOffset.UtcNow;
                transcriptDb.AudioTranscriptions.Add(new AudioTranscription
                {
                    Id = transcriptId,
                    ResourceId = seeded.ResourceId,
                    TranscriptionProfileId = AudioTranscriptionOptions.DefaultProfileId,
                    TranscriptionProfileVersion = AudioTranscriptionOptions.DefaultProfileVersion,
                    TranscriptText = "xin chao",
                    SegmentsJson = "[]",
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
                await transcriptDb.SaveChangesAsync();
            }

            // Nhiều Attachment cùng Resource dùng chung transcript; transcript ưu tiên hơn job.
            await using (var db = new ResourceLabDbContext(dbOptions))
            {
                var service = CreateService(db);
                var shared = await service.RequestFromUserAsync(secondAttachmentId, owner, retry: true);
                Assert.Equal(TranscriptionRegistrationOutcome.TranscriptAvailable, shared.Outcome);
                Assert.Equal(transcriptId, shared.TranscriptionId);
                Assert.Equal(1, await db.ResourceJobs.CountAsync(j => j.ResourceId == seeded.ResourceId));
            }

            // Unique constraint chống lưu trùng transcript cùng identity.
            var duplicateTranscript = await Assert.ThrowsAsync<DbUpdateException>(async () =>
            {
                await using var duplicateDb = new ResourceLabDbContext(dbOptions);
                var now = DateTimeOffset.UtcNow;
                duplicateDb.AudioTranscriptions.Add(new AudioTranscription
                {
                    Id = Guid.NewGuid(),
                    ResourceId = seeded.ResourceId,
                    TranscriptionProfileId = AudioTranscriptionOptions.DefaultProfileId,
                    TranscriptionProfileVersion = AudioTranscriptionOptions.DefaultProfileVersion,
                    TranscriptText = "duplicate",
                    SegmentsJson = "[]",
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
                await duplicateDb.SaveChangesAsync();
            });
            Assert.Contains(Assert.IsType<SqlException>(duplicateTranscript.InnerException).Number, new[] { 2601, 2627 });

            // 9. Thay đổi profile version hoặc profile id tạo transcription identity khác.
            await using (var db = new ResourceLabDbContext(dbOptions))
            {
                var version2Service = CreateService(db, new AudioTranscriptionOptions
                {
                    ProfileId = AudioTranscriptionOptions.DefaultProfileId,
                    ProfileVersion = "2"
                });
                var version2 = await version2Service.RequestFromUserAsync(seeded.AttachmentId, owner);
                Assert.Equal(TranscriptionRegistrationOutcome.QueuedNew, version2.Outcome);
                Assert.Equal("2", version2.TranscriptionProfileVersion);
                Assert.NotEqual(jobProfileA, version2.JobId);
            }

            await using (var db = new ResourceLabDbContext(dbOptions))
            {
                var otherProfileService = CreateService(db, new AudioTranscriptionOptions
                {
                    ProfileId = "audio-whisper-medium",
                    ProfileVersion = "1"
                });
                var otherProfile = await otherProfileService.RequestFromUserAsync(seeded.AttachmentId, owner);
                Assert.Equal(TranscriptionRegistrationOutcome.QueuedNew, otherProfile.Outcome);
                Assert.Equal("audio-whisper-medium", otherProfile.TranscriptionProfileId);
                Assert.Equal(3, await db.ResourceJobs.CountAsync(j => j.ResourceId == seeded.ResourceId));
                var identities = await db.ResourceJobs
                    .Where(j => j.ResourceId == seeded.ResourceId)
                    .Select(j => new { j.TranscriptionProfileId, j.TranscriptionProfileVersion })
                    .AsNoTracking()
                    .ToListAsync();
                Assert.Equal(3, identities.Distinct().Count());

                var transcriptStillForProfileA = await CreateService(db)
                    .RequestFromUserAsync(secondAttachmentId, owner);
                Assert.Equal(TranscriptionRegistrationOutcome.TranscriptAvailable, transcriptStillForProfileA.Outcome);
                Assert.Equal(transcriptId, transcriptStillForProfileA.TranscriptionId);
            }
        }
        finally
        {
            await CleanupAsync(dbOptions, workspaceRoot: null);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task AutomaticRegistrationFailure_LeavesAudioReady_AndAllowsManualRecovery()
    {
        var conn = GetIsolatedConnectionString();
        var dbOptions = CreateDbOptions(conn);
        var workspaceRoot = Path.Combine(Path.GetTempPath(), "stt-07c1-failure-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var setup = new ResourceLabDbContext(dbOptions))
            {
                await setup.Database.MigrateAsync();
            }

            var workspace = new LocalWorkspaceManager(workspaceRoot);
            var workspaceOptions = new WorkspaceOptions();
            var audioOptions = new AudioProcessingOptions();
            var scanner = CreateCleanScanner();
            var processor = CreateFakeProcessor();
            var storage = CreateFakeStorage();

            await using (var db = new ResourceLabDbContext(dbOptions))
            {
                var registry = new ResourceRegistryService(db, TimeProvider.System);
                var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
                // ProfileId rỗng khiến automatic registration throw; lỗi này phải bị cô lập khỏi upload.
                var brokenTranscription = new AudioTranscriptionRequestService(
                    db,
                    registry,
                    new PoCResourceAccessPolicy(),
                    Options.Create(new AudioTranscriptionOptions { ProfileId = string.Empty }),
                    TimeProvider.System);
                var pipeline = CreatePipeline(db, workspace, workspaceOptions, audioOptions, scanner, processor, storage, brokenTranscription);

                var uploaded = await pipeline.UploadAsync(new AudioUploadRequest(
                    new MemoryStream(NewWebmPayload(9)), "failure.webm", "mxh", OwnerScope, "ctx-failure", OwnerScope));

                Assert.Equal(AudioUploadOutcome.PublishedNew, uploaded.Outcome);
                Assert.NotNull(uploaded.ResourceId);
                Assert.NotNull(uploaded.AttachmentId);
                var resource = await db.Resources.AsNoTracking().SingleAsync(r => r.Id == uploaded.ResourceId);
                Assert.Equal(ResourceStatus.Ready, resource.Status);
                Assert.Equal(0, await db.ResourceJobs.CountAsync(j => j.ResourceId == uploaded.ResourceId));

                // Audio vẫn Ready; yêu cầu thủ công với cấu hình hợp lệ khôi phục việc đăng ký job.
                await using var recoveryDb = new ResourceLabDbContext(dbOptions);
                var recovered = await CreateService(recoveryDb)
                    .RequestFromUserAsync(uploaded.AttachmentId!.Value, User("owner@demo.local"));
                Assert.Equal(TranscriptionRegistrationOutcome.QueuedNew, recovered.Outcome);
                Assert.Equal(1, await recoveryDb.ResourceJobs.CountAsync(j => j.ResourceId == uploaded.ResourceId));
                Assert.Equal(ResourceStatus.Ready,
                    (await recoveryDb.Resources.AsNoTracking().SingleAsync(r => r.Id == uploaded.ResourceId)).Status);
            }
        }
        finally
        {
            await CleanupAsync(dbOptions, workspaceRoot);
        }
    }

    private static AudioTranscriptionRequestService CreateService(
        ResourceLabDbContext db,
        AudioTranscriptionOptions? options = null) =>
        new(
            db,
            new ResourceRegistryService(db, TimeProvider.System),
            new PoCResourceAccessPolicy(),
            Options.Create(options ?? new AudioTranscriptionOptions()),
            TimeProvider.System);

    private static AudioUploadPipelineService CreatePipeline(
        ResourceLabDbContext db,
        LocalWorkspaceManager workspace,
        WorkspaceOptions workspaceOptions,
        AudioProcessingOptions audioOptions,
        IMalwareScanner scanner,
        IAudioProcessor processor,
        IObjectStorageAdapter storage,
        AudioTranscriptionRequestService transcription) =>
        new(
            new UploadIngestService(workspace, new FileSignatureInspector(), scanner, Options.Create(workspaceOptions)),
            workspace,
            new ResourceRegistryService(db, TimeProvider.System),
            new ResourceObjectRegistryService(db, TimeProvider.System),
            processor,
            new ObjectKeyBuilder(new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true)),
            storage,
            Options.Create(audioOptions),
            Options.Create(workspaceOptions),
            transcription,
            NullLogger<AudioUploadPipelineService>.Instance);

    private static IMalwareScanner CreateCleanScanner()
    {
        var scanner = Substitute.For<IMalwareScanner>();
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new MalwareScanResult(MalwareScanVerdict.Clean)));
        return scanner;
    }

    private static IAudioProcessor CreateFakeProcessor()
    {
        var processor = Substitute.For<IAudioProcessor>();
        var inspection = new AudioInspectionResult(
            true, AudioInspectionFailureReason.None, null, 16, "matroska,webm",
            AudioInputFamily.WebmOpus, "opus", 0, 1, 1, 48000, 2.0, true, 48, 64000, false);
        processor.InspectAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new AudioPreparedInspection(
                inspection, call.ArgAt<string>(1), call.ArgAt<long>(2), DateTimeOffset.UtcNow.AddMinutes(1))));
        processor.ProcessAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<AudioPreparedInspection>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var output = Path.Combine(call.ArgAt<string>(1), CanonicalKeyName);
                await File.WriteAllBytesAsync(output, "canonical-audio"u8.ToArray());
                return new AudioProcessingResult(
                    true, null, null, AudioProcessingOptions.DefaultProfileId,
                    AudioProcessingOptions.DefaultProfileVersion, inspection, AudioProcessingStrategy.Transcode,
                    output, "webm", "opus", 1, 48000, 2.0, 15, 1,
                    new AudioWaveform(2.0, [0.1f, 0.5f]));
            });
        return processor;
    }

    private static IObjectStorageAdapter CreateFakeStorage()
    {
        var storage = Substitute.For<IObjectStorageAdapter>();
        storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ObjectPutResult("key", "etag")));
        storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<ObjectHeadResult?>(
                new ObjectHeadResult(call.ArgAt<string>(0), "canonical-audio"u8.Length, "audio/webm", "etag")));
        return storage;
    }

    private static byte[] NewWebmPayload(int seed)
    {
        var bytes = new byte[16];
        bytes[0] = 0x1A;
        bytes[1] = 0x45;
        bytes[2] = 0xDF;
        bytes[3] = 0xA3;
        for (var i = 4; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(seed + i);
        }

        return bytes;
    }

    private static async Task<(Guid ResourceId, Guid AttachmentId)> SeedReadyAudioAsync(
        DbContextOptions<ResourceLabDbContext> options,
        string scope,
        string? sourceHash = null)
    {
        await using var db = new ResourceLabDbContext(options);
        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var reserve = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", scope, ResourceObjectType.Audios, sourceHash ?? NewSha256Hex(), 1024,
            AudioProcessingOptions.DefaultProfileId, AudioProcessingOptions.DefaultProfileVersion,
            "ctx-seed", scope, "audio.webm"));
        var key = $"poc_lab/mxh/{scope}/audios/{reserve.ResourceId:N}/audio.webm";
        await registryObjectRegistry.RecordExpectedObjectsAsync(reserve.ResourceId, [
            new ExpectedResourceObject(key, "canonical", "audio/webm", true)
        ]);
        await registryObjectRegistry.MarkObjectStoredAsync(reserve.ResourceId, key, 100, NewSha256Hex());
        await registryObjectRegistry.MarkAudioObjectVerifiedAsync(
            reserve.ResourceId, key, 2.0, new AudioObjectMetadata("opus", 1, 48000, [0.5f]));
        var attachmentId = await registry.MarkReadyAsync(
            reserve.ResourceId, "ctx-seed", scope, "audio.webm", expectedRequiredCount: 1);
        return (reserve.ResourceId, attachmentId);
    }

    private static async Task<(Guid ResourceId, Guid AttachmentId)> SeedDirectCanonicalAudioAsync(
        DbContextOptions<ResourceLabDbContext> options,
        ResourceStatus resourceStatus,
        ResourceObjectType resourceType,
        ResourceObjectStatus objectStatus)
    {
        await using var db = new ResourceLabDbContext(options);
        var now = DateTimeOffset.UtcNow;
        var resource = new Resource
        {
            Id = Guid.NewGuid(),
            OwnerModule = "mxh",
            OwnerScope = OwnerScope,
            ResourceType = resourceType,
            SourceHash = NewSha256Hex(),
            SourceSizeBytes = 1024,
            ProfileId = AudioProcessingOptions.DefaultProfileId,
            ProfileVersion = AudioProcessingOptions.DefaultProfileVersion,
            Status = resourceStatus,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        var attachment = new ResourceAttachment
        {
            Id = Guid.NewGuid(),
            ContextId = "ctx-direct",
            ContextUnit = OwnerScope,
            ResourceId = resource.Id,
            FileName = "direct.webm",
            Status = ResourceAttachmentStatus.Active,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        var obj = new ResourceObject
        {
            Id = Guid.NewGuid(),
            ResourceId = resource.Id,
            ObjectKey = $"poc_lab/mxh/{OwnerScope}/audios/{resource.Id:N}/audio.webm",
            Role = "canonical",
            SizeBytes = 100,
            ContentType = "audio/webm",
            IsRequired = true,
            Status = objectStatus,
            DurationSeconds = 2.0,
            AudioMetadataJson = AudioObjectMetadata.Serialize(new AudioObjectMetadata("opus", 1, 48000, [0.5f])),
            CreatedAtUtc = now
        };
        db.Resources.Add(resource);
        db.Attachments.Add(attachment);
        db.ResourceObjects.Add(obj);
        await db.SaveChangesAsync();
        return (resource.Id, attachment.Id);
    }

    private static async Task<int> CountJobsAsync(DbContextOptions<ResourceLabDbContext> options, Guid resourceId)
    {
        await using var db = new ResourceLabDbContext(options);
        return await db.ResourceJobs.CountAsync(j => j.ResourceId == resourceId);
    }

    private static async Task<int> CountActiveJobsAsync(DbContextOptions<ResourceLabDbContext> options, Guid resourceId)
    {
        await using var db = new ResourceLabDbContext(options);
        return await db.ResourceJobs.CountAsync(j =>
            j.ResourceId == resourceId &&
            (j.Status == ResourceJobStatus.Queued || j.Status == ResourceJobStatus.Running));
    }

    private static ClaimsPrincipal User(string email) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, email)], "TestAuth"));

    private static string NewSha256Hex() =>
        Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));

    private static string Sha256Hex(byte[] payload) =>
        Convert.ToHexStringLower(SHA256.HashData(payload));

    private static string GetIsolatedConnectionString()
    {
        var source = Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
            ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";
        var builder = new SqlConnectionStringBuilder(source)
        {
            InitialCatalog = $"ResourceLabDb_AudioStt07C1_{Guid.NewGuid():N}"
        };
        return builder.ConnectionString;
    }

    private static DbContextOptions<ResourceLabDbContext> CreateDbOptions(string connectionString) =>
        new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;

    private static async Task CleanupAsync(DbContextOptions<ResourceLabDbContext> options, string? workspaceRoot)
    {
        await using var cleanup = new ResourceLabDbContext(options);
        await cleanup.Database.EnsureDeletedAsync();
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            Directory.Delete(workspaceRoot, recursive: true);
        }
    }
}
