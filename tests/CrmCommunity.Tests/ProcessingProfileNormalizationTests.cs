using System.Security.Claims;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NSubstitute;

namespace CrmCommunity.Tests;

public sealed class ProcessingProfileNormalizationTests
{
    private const string PreviousMigration = "20261218044116_AddResourceLifecycleMetadata";

    [Fact]
    public void ProcessingProfileIds_AreCanonical_AndResolversRejectLegacyIds()
    {
        Assert.Equal("image-webp", ImageProcessingOptions.FixedProfileId);
        Assert.Equal("image-adaptive", ImageProcessingOptions.AdaptiveProfileId);
        Assert.Equal("1", ImageProcessingOptions.DefaultProfileVersion);

        Assert.Equal("doc-pdf-preserve", DocumentProcessingOptions.PreserveProfileId);
        Assert.Equal("doc-pdf-lossless", DocumentProcessingOptions.LosslessProfileId);
        Assert.Equal("doc-pdf-balanced", DocumentProcessingOptions.BalancedProfileId);
        Assert.Equal("1", DocumentProcessingOptions.DefaultProfileVersion);

        Assert.Equal("video-hls-h264", VideoProcessingOptions.DefaultProfileId);
        Assert.Equal("1", VideoProcessingOptions.DefaultProfileVersion);

        Assert.Equal("audio-webm-opus-mono", AudioProcessingOptions.DefaultProfileId);
        Assert.Equal("1", AudioProcessingOptions.DefaultProfileVersion);

        Assert.Equal(ImageProcessingStrategy.Fixed, ImageProcessingOptions.ResolveStrategy("image-webp"));
        Assert.Equal(ImageProcessingStrategy.Adaptive, ImageProcessingOptions.ResolveStrategy("image-adaptive"));
        Assert.Throws<ArgumentException>(() => ImageProcessingOptions.ResolveStrategy("image-webp-v1"));
        Assert.Throws<ArgumentException>(() => ImageProcessingOptions.ResolveStrategy("image-adaptive-v1"));

        Assert.Equal(DocumentProcessingPolicy.Preserve, DocumentProcessingOptions.ResolvePolicy("doc-pdf-preserve"));
        Assert.Equal(DocumentProcessingPolicy.Lossless, DocumentProcessingOptions.ResolvePolicy("doc-pdf-lossless"));
        Assert.Equal(DocumentProcessingPolicy.Balanced, DocumentProcessingOptions.ResolvePolicy("doc-pdf-balanced"));
        Assert.Throws<ArgumentException>(() => DocumentProcessingOptions.ResolvePolicy("doc-pdf-preserve-v1"));
        Assert.Throws<ArgumentException>(() => DocumentProcessingOptions.ResolvePolicy("doc-pdf-lossless-v1"));
        Assert.Throws<ArgumentException>(() => DocumentProcessingOptions.ResolvePolicy("doc-pdf-balanced-v1"));
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task Migration_NormalizesAllSixLegacyIdsAcrossAllStatuses_AndPreservesRelatedData()
    {
        await using var isolated = await IsolatedResourceLabDatabase.CreateAsync();
        var now = new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);

        var planned = new (Resource Resource, string ExpectedProfileId)[]
        {
            (NewResource("image-webp-v1", ResourceStatus.Pending, 'a', now), "image-webp"),
            (NewResource("image-adaptive-v1", ResourceStatus.Ready, 'b', now), "image-adaptive"),
            (NewResource("doc-pdf-preserve-v1", ResourceStatus.Failed, 'c', now), "doc-pdf-preserve"),
            (NewResource("doc-pdf-lossless-v1", ResourceStatus.PendingDeletion, 'd', now), "doc-pdf-lossless"),
            (NewResource("doc-pdf-balanced-v1", ResourceStatus.Deleting, 'e', now), "doc-pdf-balanced"),
            (NewResource("video-hls-h264-v1", ResourceStatus.Deleted, 'f', now), "video-hls-h264"),
            (NewResource("video-hls-h264-v1", ResourceStatus.Unavailable, 'g', now), "video-hls-h264"),
            (NewResource("image-webp", ResourceStatus.Ready, 'h', now), "image-webp"),
            (NewResource("audio-webm-opus-mono", ResourceStatus.Pending, 'i', now), "audio-webm-opus-mono"),
            (NewResource("custom-profile", ResourceStatus.Ready, 'j', now), "custom-profile")
        };

        var rich = planned[3].Resource;
        rich.PendingDeletionSinceUtc = now.AddHours(-2);
        rich.IsOnHold = true;
        rich.HoldUntilUtc = now.AddDays(1);
        rich.HoldReason = "owner-review";
        rich.DeleteClaimedAtUtc = now.AddMinutes(-10);
        rich.DeleteAttemptCount = 3;
        rich.LastDeleteError = "simulated transient failure";
        rich.UnavailableReason = "preserved-unavailable-reason";

        var attachment = new ResourceAttachment
        {
            Id = Guid.NewGuid(),
            ContextId = "ctx-preserve",
            ContextUnit = "LAB00001",
            ResourceId = rich.Id,
            FileName = "preserve.pdf",
            Status = ResourceAttachmentStatus.Active,
            RetainUntilUtc = now.AddDays(7),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        var resourceObject = new ResourceObject
        {
            Id = Guid.NewGuid(),
            ResourceId = rich.Id,
            ObjectKey = $"poc_lab/mxh/LAB00001/documents/{rich.Id:N}/original.pdf",
            Role = "original",
            SizeBytes = 4096,
            ContentType = "application/pdf",
            IsRequired = true,
            Status = ResourceObjectStatus.Verified,
            OutputHash = new string('9', 64),
            CreatedAtUtc = now
        };
        var job = new ResourceJob
        {
            Id = Guid.NewGuid(),
            ResourceId = rich.Id,
            JobType = "document-process",
            Status = ResourceJobStatus.Succeeded,
            WorkspacePath = "workspaces/job-preserve",
            AttemptCount = 2,
            ContextId = "ctx-preserve",
            ContextUnit = "LAB00001",
            FileName = "preserve.pdf",
            AttachmentId = attachment.Id,
            CreatedByUserId = "owner@demo.local",
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        (bool IsUnique, string? Filter) indexBefore;
        await using (var setupDb = isolated.CreateContext())
        {
            await MigrateToAsync(setupDb, PreviousMigration);
            setupDb.Resources.AddRange(planned.Select(x => x.Resource));
            setupDb.Attachments.Add(attachment);
            setupDb.ResourceObjects.Add(resourceObject);
            setupDb.ResourceJobs.Add(job);
            await setupDb.SaveChangesAsync();
            indexBefore = await ReadActiveIdentityIndexAsync(setupDb);
        }

        await using (var migrateDb = isolated.CreateContext())
        {
            await migrateDb.Database.MigrateAsync();
        }

        await using (var verifyDb = isolated.CreateContext())
        {
            var rows = await verifyDb.Resources.AsNoTracking().ToListAsync();
            Assert.Equal(planned.Length, rows.Count);

            foreach (var (expected, expectedProfileId) in planned)
            {
                var actual = Assert.Single(rows, r => r.Id == expected.Id);
                Assert.Equal(expectedProfileId, actual.ProfileId);
                Assert.Equal("1", actual.ProfileVersion);
                Assert.Equal(expected.SourceHash, actual.SourceHash);
                Assert.Equal(expected.Status, actual.Status);
            }

            Assert.DoesNotContain(rows, r => r.ProfileId is
                "image-webp-v1" or
                "image-adaptive-v1" or
                "doc-pdf-preserve-v1" or
                "doc-pdf-lossless-v1" or
                "doc-pdf-balanced-v1" or
                "video-hls-h264-v1");

            var richAfter = Assert.Single(rows, r => r.Id == rich.Id);
            Assert.Equal(rich.PendingDeletionSinceUtc, richAfter.PendingDeletionSinceUtc);
            Assert.Equal(rich.IsOnHold, richAfter.IsOnHold);
            Assert.Equal(rich.HoldUntilUtc, richAfter.HoldUntilUtc);
            Assert.Equal(rich.HoldReason, richAfter.HoldReason);
            Assert.Equal(rich.DeleteClaimedAtUtc, richAfter.DeleteClaimedAtUtc);
            Assert.Equal(rich.DeleteAttemptCount, richAfter.DeleteAttemptCount);
            Assert.Equal(rich.LastDeleteError, richAfter.LastDeleteError);
            Assert.Equal(rich.UnavailableReason, richAfter.UnavailableReason);
            Assert.Null(richAfter.DeletedAtUtc);

            var attachmentAfter = Assert.Single(await verifyDb.Attachments.AsNoTracking().Where(a => a.Id == attachment.Id).ToListAsync());
            Assert.Equal(rich.Id, attachmentAfter.ResourceId);
            Assert.Equal(attachment.FileName, attachmentAfter.FileName);
            Assert.Equal(attachment.Status, attachmentAfter.Status);
            Assert.Equal(attachment.RetainUntilUtc, attachmentAfter.RetainUntilUtc);

            var objectAfter = Assert.Single(await verifyDb.ResourceObjects.AsNoTracking().Where(o => o.Id == resourceObject.Id).ToListAsync());
            Assert.Equal(rich.Id, objectAfter.ResourceId);
            Assert.Equal(resourceObject.ObjectKey, objectAfter.ObjectKey);
            Assert.Equal(resourceObject.OutputHash, objectAfter.OutputHash);
            Assert.Equal(resourceObject.Status, objectAfter.Status);

            var jobAfter = Assert.Single(await verifyDb.ResourceJobs.AsNoTracking().Where(j => j.Id == job.Id).ToListAsync());
            Assert.Equal(rich.Id, jobAfter.ResourceId);
            Assert.Equal(job.JobType, jobAfter.JobType);
            Assert.Equal(job.Status, jobAfter.Status);
            Assert.Equal(job.ContextId, jobAfter.ContextId);
            Assert.Equal(job.AttachmentId, jobAfter.AttachmentId);
            Assert.Equal(job.CreatedByUserId, jobAfter.CreatedByUserId);

            var indexAfter = await ReadActiveIdentityIndexAsync(verifyDb);
            Assert.True(indexAfter.IsUnique);
            Assert.Equal(indexBefore.Filter, indexAfter.Filter);

            var applied = await verifyDb.Database
                .SqlQueryRaw<int>(
                    "SELECT COUNT(*) AS [Value] FROM [resourcelab].[__EFMigrationsHistory] WHERE [MigrationId] = '20261228031351_NormalizeProcessingProfileIds'")
                .SingleAsync();
            Assert.Equal(1, applied);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task Migration_AbortsOnActiveIdentityCollision_WithoutUpdatingAnyRows()
    {
        await using var isolated = await IsolatedResourceLabDatabase.CreateAsync();
        var now = new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
        var conflictingHash = new string('f', 64);
        var validHash = new string('e', 64);

        var legacyConflict = NewResource("image-webp-v1", ResourceStatus.Ready, conflictingHash, now);
        var canonicalConflict = NewResource("image-webp", ResourceStatus.PendingDeletion, conflictingHash, now);
        var unrelatedLegacy = NewResource("doc-pdf-lossless-v1", ResourceStatus.Ready, validHash, now);

        await using (var setupDb = isolated.CreateContext())
        {
            await MigrateToAsync(setupDb, PreviousMigration);
            setupDb.Resources.AddRange(legacyConflict, canonicalConflict, unrelatedLegacy);
            await setupDb.SaveChangesAsync();
        }

        await using (var migrateDb = isolated.CreateContext())
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => migrateDb.Database.MigrateAsync());
            var sqlEx = FindSqlException(ex);
            Assert.NotNull(sqlEx);
            Assert.Equal(51000, sqlEx.Number);
            Assert.Contains("UX_Resources_ActiveIdentity", sqlEx.Message);
        }

        await using (var verifyDb = isolated.CreateContext())
        {
            var rows = await verifyDb.Resources.AsNoTracking().ToListAsync();
            var afterLegacy = Assert.Single(rows, r => r.Id == legacyConflict.Id);
            var afterCanonical = Assert.Single(rows, r => r.Id == canonicalConflict.Id);
            var afterUnrelated = Assert.Single(rows, r => r.Id == unrelatedLegacy.Id);

            Assert.Equal("image-webp-v1", afterLegacy.ProfileId);
            Assert.Equal("image-webp", afterCanonical.ProfileId);
            Assert.Equal("doc-pdf-lossless-v1", afterUnrelated.ProfileId);

            var applied = await verifyDb.Database
                .SqlQueryRaw<int>(
                    "SELECT COUNT(*) AS [Value] FROM [resourcelab].[__EFMigrationsHistory] WHERE [MigrationId] = '20261228031351_NormalizeProcessingProfileIds'")
                .SingleAsync();
            Assert.Equal(0, applied);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task Registry_NormalizedIdentity_IsScopedAndKeepsProfileVersionsSeparate()
    {
        await using var isolated = await IsolatedResourceLabDatabase.CreateAsync();
        await using var db = isolated.CreateContext();
        await db.Database.MigrateAsync();

        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var hash = new string('2', 64);
        var scope = "NORM-" + Guid.NewGuid().ToString("N")[..8];
        var request = new ReserveResourceRequest(
            "mxh", scope, ResourceObjectType.Images, hash, 2048,
            ImageProcessingOptions.FixedProfileId, "1", "ctx-1", scope, "first.webp");

        var first = await registry.ReserveOrReuseAsync(request);
        Assert.Equal(ReservationOutcome.ReservedNew, first.Outcome);
        Assert.Equal(ResourceStatus.Pending, first.ResourceStatus);

        var sameIdentity = await registry.ReserveOrReuseAsync(request with { ContextId = "ctx-2", FileName = "renamed.webp" });
        Assert.Equal(ReservationOutcome.AlreadyPending, sameIdentity.Outcome);
        Assert.Equal(first.ResourceId, sameIdentity.ResourceId);

        var versionTwo = await registry.ReserveOrReuseAsync(request with
        {
            ProfileVersion = "2",
            ContextId = "ctx-v2",
            FileName = "v2.webp"
        });
        Assert.Equal(ReservationOutcome.ReservedNew, versionTwo.Outcome);
        Assert.NotEqual(first.ResourceId, versionTwo.ResourceId);

        var otherScope = await registry.ReserveOrReuseAsync(request with
        {
            OwnerScope = scope + "-B",
            ContextId = "ctx-b",
            FileName = "scope-b.webp"
        });
        Assert.Equal(ReservationOutcome.ReservedNew, otherScope.Outcome);
        Assert.NotEqual(first.ResourceId, otherScope.ResourceId);

        var adaptive = await registry.ReserveOrReuseAsync(request with
        {
            ProfileId = ImageProcessingOptions.AdaptiveProfileId,
            ContextId = "ctx-adaptive",
            FileName = "adaptive.png"
        });
        Assert.Equal(ReservationOutcome.ReservedNew, adaptive.Outcome);
        Assert.NotEqual(first.ResourceId, adaptive.ResourceId);

        var rows = await db.Resources.AsNoTracking().Where(r => r.SourceHash == hash).ToListAsync();
        Assert.Equal(4, rows.Count);
        Assert.Contains(rows, r => r.Id == first.ResourceId && r.ProfileId == "image-webp" && r.ProfileVersion == "1");
        Assert.Contains(rows, r => r.Id == versionTwo.ResourceId && r.ProfileId == "image-webp" && r.ProfileVersion == "2");
        Assert.Contains(rows, r => r.Id == otherScope.ResourceId && r.OwnerScope == scope + "-B" && r.ProfileVersion == "1");
        Assert.Contains(rows, r => r.Id == adaptive.ResourceId && r.ProfileId == "image-adaptive" && r.ProfileVersion == "1");
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task ImageDelivery_ResolvesCanonicalAndLegacyFixedRoleFallbacks()
    {
        await using var isolated = await IsolatedResourceLabDatabase.CreateAsync();
        await using var db = isolated.CreateContext();
        await db.Database.MigrateAsync();

        var now = new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
        var scope = "DELIV-" + Guid.NewGuid().ToString("N")[..8];
        var canonicalFixed = CreateLegacyShapeFixedResource(db, "image-webp", scope, 'c', now);
        var legacyFixed = CreateLegacyShapeFixedResource(db, "image-webp-v1", scope, 'l', now);
        await db.SaveChangesAsync();

        var requestedKeys = new List<string>();
        var storage = Substitute.For<IObjectStorageAdapter>();
        storage.OpenReadAsync(Arg.Any<string>(), null, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requestedKeys.Add(call.ArgAt<string>(0));
                return Task.FromResult<ObjectReadResult?>(
                    new ObjectReadResult(new MemoryStream("webp-bytes"u8.ToArray()), 10, "image/webp", "\"etag\"", 200));
            });

        var delivery = new ImageDeliveryService(db, storage, new PoCResourceAccessPolicy());
        var member = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "member@demo.local")], "Test"));
        var outsider = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "outsider@demo.local")], "Test"));

        foreach (var (attachmentId, expectedKey) in new[]
        {
            (canonicalFixed.AttachmentId, canonicalFixed.FeedKey),
            (legacyFixed.AttachmentId, legacyFixed.FeedKey)
        })
        {
            requestedKeys.Clear();
            var result = await delivery.OpenVariantAsync(attachmentId, "feed", member);
            Assert.Equal(DeliveryStatus.Ok, result.Status);
            Assert.NotNull(result.Value);
            result.Value!.Dispose();
            Assert.Equal(expectedKey, Assert.Single(requestedKeys));

            var forbidden = await delivery.OpenVariantAsync(attachmentId, "feed", outsider);
            Assert.Equal(DeliveryStatus.Forbidden, forbidden.Status);
        }
    }

    private sealed record SeededAttachment(Guid AttachmentId, string FeedKey);

    private static SeededAttachment CreateLegacyShapeFixedResource(
        ResourceLabDbContext db,
        string profileId,
        string scope,
        char hashChar,
        DateTimeOffset now)
    {
        var resource = NewResource(profileId, ResourceStatus.Ready, hashChar, now);
        resource.OwnerScope = scope;
        resource.SourceSizeBytes = 1024;

        var attachment = new ResourceAttachment
        {
            Id = Guid.NewGuid(),
            ContextId = "ctx-" + resource.Id.ToString("N")[..8],
            ContextUnit = "LAB00001",
            ResourceId = resource.Id,
            FileName = "legacy.webp",
            Status = ResourceAttachmentStatus.Active,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var objects = new[] { "thumbnail", "feed", "full" }.Select(role =>
        {
            var key = $"poc_lab/mxh/{scope}/images/{resource.Id:N}/{role}.webp";
            keys[role] = key;
            return new ResourceObject
            {
                Id = Guid.NewGuid(),
                ResourceId = resource.Id,
                ObjectKey = key,
                Role = role,
                SizeBytes = 10,
                ContentType = "image/webp",
                IsRequired = true,
                Status = ResourceObjectStatus.Verified,
                OutputHash = new string('8', 64),
                CreatedAtUtc = now
            };
        }).ToList();

        db.Resources.Add(resource);
        db.Attachments.Add(attachment);
        db.ResourceObjects.AddRange(objects);
        return new SeededAttachment(attachment.Id, keys["feed"]);
    }

    private static Resource NewResource(
        string profileId,
        ResourceStatus status,
        DateTimeOffset now) =>
        NewResource(profileId, status, 'a', now);

    private static Resource NewResource(
        string profileId,
        ResourceStatus status,
        char hashChar,
        DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        return new Resource
        {
            Id = id,
            OwnerModule = "mxh",
            OwnerScope = "LAB00001",
            ResourceType = ResourceObjectType.Images,
            SourceHash = new string(hashChar, 64),
            SourceSizeBytes = 1024,
            ProfileId = profileId,
            ProfileVersion = "1",
            Status = status,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
    }

    private static Resource NewResource(
        string profileId,
        ResourceStatus status,
        string sourceHash,
        DateTimeOffset now)
    {
        var resource = NewResource(profileId, status, 'x', now);
        resource.SourceHash = sourceHash;
        return resource;
    }

    private static async Task MigrateToAsync(ResourceLabDbContext db, string targetMigration)
    {
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(targetMigration);
    }

    private static SqlException? FindSqlException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqlException sqlException)
            {
                return sqlException;
            }
        }

        return null;
    }

    private static async Task<(bool IsUnique, string? Filter)> ReadActiveIdentityIndexAsync(ResourceLabDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText =
                """
                SELECT i.[is_unique], i.[filter_definition]
                FROM sys.indexes AS i
                WHERE i.[object_id] = OBJECT_ID(N'[resourcelab].[Resources]')
                  AND i.[name] = N'UX_Resources_ActiveIdentity'
                """;
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private sealed class IsolatedResourceLabDatabase : IAsyncDisposable
    {
        private const string DatabasePrefix = "ResourceLabDb_ProfileNormTest_";

        private readonly string _masterConnectionString;

        private IsolatedResourceLabDatabase(string name, string masterConnectionString, string connectionString)
        {
            Name = name;
            _masterConnectionString = masterConnectionString;
            ConnectionString = connectionString;
        }

        public string Name { get; }
        public string ConnectionString { get; }

        public static async Task<IsolatedResourceLabDatabase> CreateAsync()
        {
            var baseConnection = Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
                ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";

            var masterBuilder = new SqlConnectionStringBuilder(baseConnection)
            {
                InitialCatalog = "master"
            };
            var masterConnectionString = masterBuilder.ConnectionString;
            var name = DatabasePrefix + Guid.NewGuid().ToString("N");
            if (!name.StartsWith(DatabasePrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unexpected isolated database name '{name}'.");
            }

            await using (var connection = new SqlConnection(masterConnectionString))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = $"CREATE DATABASE [{name}]";
                await command.ExecuteNonQueryAsync();
            }

            var databaseBuilder = new SqlConnectionStringBuilder(baseConnection)
            {
                InitialCatalog = name
            };
            return new IsolatedResourceLabDatabase(name, masterConnectionString, databaseBuilder.ConnectionString);
        }

        public ResourceLabDbContext CreateContext()
        {
            var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
                .UseSqlServer(
                    ConnectionString,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
                .Options;
            return new ResourceLabDbContext(options);
        }

        public async ValueTask DisposeAsync()
        {
            SqlConnection.ClearAllPools();
            await using var connection = new SqlConnection(_masterConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"""
                IF DB_ID(N'{Name}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{Name}];
                END
                """;
            await command.ExecuteNonQueryAsync();
        }
    }
}
