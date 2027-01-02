using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using ResourceLab.VideoBenchmark;

namespace CrmCommunity.Tests;

public sealed class VideoBenchmarkCleanupTests
{
    // =========================================================================
    // Pure Unit Tests (CI-safe)
    // =========================================================================

    [Fact]
    public void IsCandidateCreatedByBenchmark_OnlyAllowsExplicitQueuedNew_REV_4E_01()
    {
        var rid = Guid.NewGuid();

        Assert.True(PhaseBCleanupService.IsCandidateCreatedByBenchmark(new PhaseBUploadedEntry(
            "vid02.mp4", "QueuedNew", true, "LAB00002", "bench-4e-1", rid, Guid.NewGuid(), Guid.NewGuid(), "Succeeded")));

        Assert.False(PhaseBCleanupService.IsCandidateCreatedByBenchmark(new PhaseBUploadedEntry(
            "vid02.mp4", "ReusedReady", false, "LAB00002", "bench-4e-1", rid, Guid.NewGuid(), null, "Ready")));

        Assert.False(PhaseBCleanupService.IsCandidateCreatedByBenchmark(new PhaseBUploadedEntry(
            "vid02.mp4", "RestoredFromPendingDeletion", false, "LAB00002", "bench-4e-1", rid, Guid.NewGuid(), null, "Ready")));

        Assert.False(PhaseBCleanupService.IsCandidateCreatedByBenchmark(new PhaseBUploadedEntry(
            "vid02.mp4", "AlreadyPending", false, "LAB00002", "bench-4e-1", rid, null, Guid.NewGuid(), "AlreadyPending")));

        Assert.False(PhaseBCleanupService.IsCandidateCreatedByBenchmark(new PhaseBUploadedEntry(
            "vid02.mp4", "QueuedNew", false, "LAB00002", "bench-4e-1", rid, Guid.NewGuid(), Guid.NewGuid(), "Succeeded")));

        Assert.False(PhaseBCleanupService.IsCandidateCreatedByBenchmark(new PhaseBUploadedEntry(
            "vid02.mp4", "QueuedNew", null, "LAB00002", "bench-4e-1", rid, Guid.NewGuid(), Guid.NewGuid(), "Succeeded")));
    }

    [Fact]
    public void ParseManifest_ReadsIsolatedScopeAndCreatedByBenchmarkFlag_REV_4E_01()
    {
        var resId = Guid.NewGuid();
        var attId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var json = $$"""
        {
          "runId": "123456",
          "ownerScope": "LAB00002",
          "contextId": "bench-4e-123456",
          "uploadedResources": [
            {
              "file": "vid02.mp4",
              "outcome": "QueuedNew",
              "createdByBenchmark": true,
              "ownerScope": "LAB00002",
              "contextId": "bench-4e-123456",
              "resourceId": "{{resId}}",
              "attachmentId": "{{attId}}",
              "jobId": "{{jobId}}",
              "status": "Reserved"
            }
          ]
        }
        """;

        var manifest = PhaseBCleanupService.ParseManifest(json);

        Assert.Equal("123456", manifest.RunId);
        Assert.Equal("LAB00002", manifest.OwnerScope);
        Assert.Equal("bench-4e-123456", manifest.ContextId);
        Assert.NotNull(manifest.UploadedResources);
        var entry = Assert.Single(manifest.UploadedResources);
        Assert.True(entry.CreatedByBenchmark);
        Assert.Equal("QueuedNew", entry.Outcome);
        Assert.Equal("LAB00002", entry.OwnerScope);
        Assert.Equal("bench-4e-123456", entry.ContextId);
        Assert.Equal(resId, entry.ResourceId);
        Assert.Equal(attId, entry.AttachmentId);
        Assert.Equal(jobId, entry.JobId);
        Assert.Equal("Reserved", entry.Status);
    }

    // =========================================================================
    // Env-Gated SQL Integration Tests
    // =========================================================================

    [EnvFact("RUN_SQL_TESTS")]
    public async Task CleanupAsync_ExistingDemoResourcesSurvive_WhenReusedOrUnrelated_WhileOwnedBenchmarkResourceIsCleaned_REV_4E_01()
    {
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var benchContextId = $"bench-4e-{suffix}";
        var now = DateTimeOffset.UtcNow;

        // A: Pre-existing demo resource in LAB00001 that gets reused (ReusedReady) by benchmark
        var resAId = Guid.NewGuid();
        var demoAttAId = Guid.NewGuid();
        var benchAttAId = Guid.NewGuid();
        var jobAId = Guid.NewGuid();
        var keyA1 = $"poc_lab/test_{suffix}/a/master.m3u8";
        var keyA2 = $"poc_lab/test_{suffix}/a/poster.webp";

        // B: Pre-existing unrelated demo resource in LAB00001 (not in manifest at all)
        var resBId = Guid.NewGuid();
        var demoAttBId = Guid.NewGuid();
        var keyB1 = $"poc_lab/test_{suffix}/b/master.m3u8";

        // C: Newly created benchmark resource in isolated LAB00002
        var resCId = Guid.NewGuid();
        var benchAttCId = Guid.NewGuid();
        var jobCId = Guid.NewGuid();
        var keyC1 = $"poc_lab/test_{suffix}/c/master.m3u8";
        var keyC2 = $"poc_lab/test_{suffix}/c/poster.webp";

        var seededResourceIds = new[] { resAId, resBId, resCId };

        try
        {
            db.Resources.AddRange(
                CreateVideoResource(resAId, $"mxh_{suffix}", "LAB00001", $"hasha_{suffix}", ResourceStatus.Ready, now),
                CreateVideoResource(resBId, $"mxh_{suffix}", "LAB00001", $"hashb_{suffix}", ResourceStatus.Ready, now),
                CreateVideoResource(resCId, $"mxh_{suffix}", "LAB00002", $"hashc_{suffix}", ResourceStatus.Ready, now));

            db.ResourceObjects.AddRange(
                CreateVerifiedObject(resAId, keyA1, "video_master", "application/vnd.apple.mpegurl", now),
                CreateVerifiedObject(resAId, keyA2, "video_poster", "image/webp", now),
                CreateVerifiedObject(resBId, keyB1, "video_master", "application/vnd.apple.mpegurl", now),
                CreateVerifiedObject(resCId, keyC1, "video_master", "application/vnd.apple.mpegurl", now),
                CreateVerifiedObject(resCId, keyC2, "video_poster", "image/webp", now));

            db.ResourceJobs.AddRange(
                new ResourceJob
                {
                    Id = jobAId,
                    ResourceId = resAId,
                    JobType = "video-hls-transcode",
                    Status = ResourceJobStatus.Succeeded,
                    ContextId = "demo-post-01",
                    ContextUnit = "LAB00001",
                    FileName = "demo-a.mp4",
                    AttachmentId = demoAttAId,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new ResourceJob
                {
                    Id = jobCId,
                    ResourceId = resCId,
                    JobType = "video-hls-transcode",
                    Status = ResourceJobStatus.Succeeded,
                    ContextId = benchContextId,
                    ContextUnit = "LAB00002",
                    FileName = "vid02.mp4",
                    AttachmentId = benchAttCId,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });

            db.Attachments.AddRange(
                new ResourceAttachment
                {
                    Id = demoAttAId,
                    ResourceId = resAId,
                    ContextId = "demo-post-01",
                    ContextUnit = "LAB00001",
                    FileName = "demo-a.mp4",
                    Status = ResourceAttachmentStatus.Active,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new ResourceAttachment
                {
                    Id = benchAttAId,
                    ResourceId = resAId,
                    ContextId = benchContextId,
                    ContextUnit = "LAB00001",
                    FileName = "vid01.mp4",
                    Status = ResourceAttachmentStatus.Active,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new ResourceAttachment
                {
                    Id = demoAttBId,
                    ResourceId = resBId,
                    ContextId = "demo-post-01",
                    ContextUnit = "LAB00001",
                    FileName = "demo-b.mp4",
                    Status = ResourceAttachmentStatus.Active,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new ResourceAttachment
                {
                    Id = benchAttCId,
                    ResourceId = resCId,
                    ContextId = benchContextId,
                    ContextUnit = "LAB00002",
                    FileName = "vid02.mp4",
                    Status = ResourceAttachmentStatus.Active,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });

            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var storage = Substitute.For<IObjectStorageAdapter>();
            storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns((ObjectHeadResult?)null);

            var manifest = new PhaseBManifest(
                suffix,
                "LAB00002",
                benchContextId,
                [
                    new PhaseBUploadedEntry("vid01.mp4", "ReusedReady", false, "LAB00001", benchContextId, resAId, benchAttAId, null, "Ready"),
                    new PhaseBUploadedEntry("vid02.mp4", "QueuedNew", true, "LAB00002", benchContextId, resCId, benchAttCId, jobCId, "Succeeded")
                ]);

            var result = await PhaseBCleanupService.CleanupAsync(db, storage, manifest);

            Assert.Empty(result.Errors);
            Assert.Contains(resAId, result.SkippedReusedResourceIds);
            Assert.Contains(benchAttAId, result.DeletedBenchmarkAttachmentIds);
            Assert.Contains(resCId, result.DeletedResourceIds);
            Assert.Equal(2, result.DeletedS3ObjectCount);

            // S3: only C's keys deleted; A and B never touched
            await storage.Received(1).DeleteObjectAsync(keyC1, Arg.Any<CancellationToken>());
            await storage.Received(1).DeleteObjectAsync(keyC2, Arg.Any<CancellationToken>());
            await storage.DidNotReceive().DeleteObjectAsync(keyA1, Arg.Any<CancellationToken>());
            await storage.DidNotReceive().DeleteObjectAsync(keyA2, Arg.Any<CancellationToken>());
            await storage.DidNotReceive().DeleteObjectAsync(keyB1, Arg.Any<CancellationToken>());

            // SQL: A and B survive with their demo attachments, jobs, and objects intact; benchAttAId removed
            Assert.True(await db.Resources.AnyAsync(r => r.Id == resAId));
            Assert.Equal(2, await db.ResourceObjects.CountAsync(o => o.ResourceId == resAId));
            Assert.True(await db.ResourceJobs.AnyAsync(j => j.Id == jobAId));
            Assert.True(await db.Attachments.AnyAsync(a => a.Id == demoAttAId));
            Assert.False(await db.Attachments.AnyAsync(a => a.Id == benchAttAId));

            Assert.True(await db.Resources.AnyAsync(r => r.Id == resBId));
            Assert.Equal(1, await db.ResourceObjects.CountAsync(o => o.ResourceId == resBId));
            Assert.True(await db.Attachments.AnyAsync(a => a.Id == demoAttBId));

            // SQL: C is completely deleted
            Assert.False(await db.Resources.AnyAsync(r => r.Id == resCId));
            Assert.Empty(await db.ResourceObjects.Where(o => o.ResourceId == resCId).ToListAsync());
            Assert.Empty(await db.ResourceJobs.Where(j => j.ResourceId == resCId).ToListAsync());
            Assert.Empty(await db.Attachments.Where(a => a.ResourceId == resCId).ToListAsync());
        }
        finally
        {
            await CleanupSqlResourcesAsync(db, seededResourceIds);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task CleanupAsync_DoesNotDeleteResource_WhenUnrelatedAttachmentExistsOrOwnershipMismatches_REV_4E_01()
    {
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var benchContextId = $"bench-4e-{suffix}";
        var now = DateTimeOffset.UtcNow;

        // D: Created in LAB00002, but also has an unrelated attachment (demo-shared-01)
        var resDId = Guid.NewGuid();
        var benchAttDId = Guid.NewGuid();
        var unrelatedAttDId = Guid.NewGuid();
        var jobDId = Guid.NewGuid();
        var keyD1 = $"poc_lab/test_{suffix}/d/master.m3u8";

        // E: Pre-existing demo resource in LAB00001 with demo-post-02, referenced by spoofed manifest claiming LAB00002 + QueuedNew
        var resEId = Guid.NewGuid();
        var demoAttEId = Guid.NewGuid();
        var jobEId = Guid.NewGuid();
        var keyE1 = $"poc_lab/test_{suffix}/e/master.m3u8";

        // F: Reserved-before-polling failed benchmark resource (Pending, 0 attachments, 1 object)
        var resFId = Guid.NewGuid();
        var jobFId = Guid.NewGuid();
        var keyF1 = $"poc_lab/test_{suffix}/f/partial.ts";

        var seededResourceIds = new[] { resDId, resEId, resFId };

        try
        {
            db.Resources.AddRange(
                CreateVideoResource(resDId, $"mxh_{suffix}", "LAB00002", $"hashd_{suffix}", ResourceStatus.Ready, now),
                CreateVideoResource(resEId, $"mxh_{suffix}", "LAB00001", $"hashe_{suffix}", ResourceStatus.Ready, now),
                CreateVideoResource(resFId, $"mxh_{suffix}", "LAB00002", $"hashf_{suffix}", ResourceStatus.Pending, now));

            db.ResourceObjects.AddRange(
                CreateVerifiedObject(resDId, keyD1, "video_master", "application/vnd.apple.mpegurl", now),
                CreateVerifiedObject(resEId, keyE1, "video_master", "application/vnd.apple.mpegurl", now),
                CreateVerifiedObject(resFId, keyF1, "video_segment", "video/mp2t", now));

            db.ResourceJobs.AddRange(
                new ResourceJob
                {
                    Id = jobDId,
                    ResourceId = resDId,
                    JobType = "video-hls-transcode",
                    Status = ResourceJobStatus.Succeeded,
                    ContextId = benchContextId,
                    ContextUnit = "LAB00002",
                    FileName = "vid02.mp4",
                    AttachmentId = benchAttDId,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new ResourceJob
                {
                    Id = jobEId,
                    ResourceId = resEId,
                    JobType = "video-hls-transcode",
                    Status = ResourceJobStatus.Succeeded,
                    ContextId = "demo-post-02",
                    ContextUnit = "LAB00001",
                    FileName = "demo-e.mp4",
                    AttachmentId = demoAttEId,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new ResourceJob
                {
                    Id = jobFId,
                    ResourceId = resFId,
                    JobType = "video-hls-transcode",
                    Status = ResourceJobStatus.Failed,
                    ContextId = benchContextId,
                    ContextUnit = "LAB00002",
                    FileName = "vid06.mp4",
                    AttachmentId = null,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });

            db.Attachments.AddRange(
                new ResourceAttachment
                {
                    Id = benchAttDId,
                    ResourceId = resDId,
                    ContextId = benchContextId,
                    ContextUnit = "LAB00002",
                    FileName = "vid02.mp4",
                    Status = ResourceAttachmentStatus.Active,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new ResourceAttachment
                {
                    Id = unrelatedAttDId,
                    ResourceId = resDId,
                    ContextId = "demo-shared-01",
                    ContextUnit = "LAB00002",
                    FileName = "shared.mp4",
                    Status = ResourceAttachmentStatus.Active,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new ResourceAttachment
                {
                    Id = demoAttEId,
                    ResourceId = resEId,
                    ContextId = "demo-post-02",
                    ContextUnit = "LAB00001",
                    FileName = "demo-e.mp4",
                    Status = ResourceAttachmentStatus.Active,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });

            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var storage = Substitute.For<IObjectStorageAdapter>();
            storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns((ObjectHeadResult?)null);

            var manifest = new PhaseBManifest(
                suffix,
                "LAB00002",
                benchContextId,
                [
                    new PhaseBUploadedEntry("vid02.mp4", "QueuedNew", true, "LAB00002", benchContextId, resDId, benchAttDId, jobDId, "Succeeded"),
                    new PhaseBUploadedEntry("demo-e.mp4", "QueuedNew", true, "LAB00002", benchContextId, resEId, demoAttEId, jobEId, "Succeeded"),
                    new PhaseBUploadedEntry("vid06.mp4", "QueuedNew", true, "LAB00002", benchContextId, resFId, null, jobFId, "Reserved")
                ]);

            var result = await PhaseBCleanupService.CleanupAsync(db, storage, manifest);

            Assert.Empty(result.Errors);
            Assert.Contains(resDId, result.SkippedUnrelatedAttachmentsResourceIds);
            Assert.Contains(benchAttDId, result.DeletedBenchmarkAttachmentIds);
            Assert.Contains(resEId, result.SkippedOwnershipMismatchResourceIds);
            Assert.Contains(resFId, result.DeletedResourceIds);
            Assert.Equal(1, result.DeletedS3ObjectCount);

            // S3: D and E untouched; only F deleted
            await storage.DidNotReceive().DeleteObjectAsync(keyD1, Arg.Any<CancellationToken>());
            await storage.DidNotReceive().DeleteObjectAsync(keyE1, Arg.Any<CancellationToken>());
            await storage.Received(1).DeleteObjectAsync(keyF1, Arg.Any<CancellationToken>());

            // SQL: D survives with unrelated attachment; benchmark attachment cleaned
            Assert.True(await db.Resources.AnyAsync(r => r.Id == resDId));
            Assert.True(await db.Attachments.AnyAsync(a => a.Id == unrelatedAttDId));
            Assert.False(await db.Attachments.AnyAsync(a => a.Id == benchAttDId));

            // SQL: E survives completely
            Assert.True(await db.Resources.AnyAsync(r => r.Id == resEId));
            Assert.True(await db.Attachments.AnyAsync(a => a.Id == demoAttEId));
            Assert.True(await db.ResourceJobs.AnyAsync(j => j.Id == jobEId));

            // SQL: F is completely deleted
            Assert.False(await db.Resources.AnyAsync(r => r.Id == resFId));
            Assert.Empty(await db.ResourceObjects.Where(o => o.ResourceId == resFId).ToListAsync());
            Assert.Empty(await db.ResourceJobs.Where(j => j.ResourceId == resFId).ToListAsync());
        }
        finally
        {
            await CleanupSqlResourcesAsync(db, seededResourceIds);
        }
    }

    private static Resource CreateVideoResource(
        Guid id,
        string ownerModule,
        string ownerScope,
        string sourceHash,
        ResourceStatus status,
        DateTimeOffset now) => new()
    {
        Id = id,
        OwnerModule = ownerModule,
        OwnerScope = ownerScope,
        ResourceType = ResourceObjectType.Videos,
        SourceHash = sourceHash,
        SourceSizeBytes = 1024,
        ProfileId = "video-hls-h264",
        ProfileVersion = "1",
        Status = status,
        CreatedAtUtc = now,
        UpdatedAtUtc = now
    };

    private static ResourceObject CreateVerifiedObject(
        Guid resourceId,
        string objectKey,
        string role,
        string contentType,
        DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        ResourceId = resourceId,
        ObjectKey = objectKey,
        Role = role,
        SizeBytes = 128,
        ContentType = contentType,
        IsRequired = true,
        Status = ResourceObjectStatus.Verified,
        CreatedAtUtc = now
    };

    private static ResourceLabDbContext CreateSqlDbContext()
    {
        var conn = Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
            ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(conn, sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        return new ResourceLabDbContext(options);
    }

    private static async Task CleanupSqlResourcesAsync(ResourceLabDbContext db, IReadOnlyCollection<Guid> resourceIds)
    {
        if (resourceIds.Count == 0)
        {
            return;
        }

        await db.Attachments.Where(a => resourceIds.Contains(a.ResourceId)).ExecuteDeleteAsync();
        await db.ResourceJobs.Where(j => j.ResourceId.HasValue && resourceIds.Contains(j.ResourceId.Value)).ExecuteDeleteAsync();
        await db.ResourceObjects.Where(o => resourceIds.Contains(o.ResourceId)).ExecuteDeleteAsync();
        await db.Resources.Where(r => resourceIds.Contains(r.Id)).ExecuteDeleteAsync();
    }
}
