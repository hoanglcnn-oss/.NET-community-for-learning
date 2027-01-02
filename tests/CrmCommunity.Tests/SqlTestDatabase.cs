using System.Text.RegularExpressions;
using CrmCommunity.Web.Data.ResourceLab;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Tests;

/// <summary>
/// Policy và safety guard cho SQL integration test.
///
/// Vì sao integration test cần database riêng:
/// - Test SQL thực hiện migration, ghi/xóa dữ liệu và đôi khi drop database.
/// - Owner dùng ResourceLabDb cho manual test/demo; mọi test chạy trên đó đều có thể
///   làm mất dữ liệu hoặc áp migration dở dang lên môi trường đang phát triển.
/// - Vì vậy mỗi test/lần chạy phải có database test độc lập, được tạo từ connection
///   test tường minh và chỉ được cleanup đúng database do chính fixture tạo.
///
/// Thành phần nào là API có sẵn và thành phần nào là policy của project:
/// - .NET/EF Core/SQL Server cung cấp: SqlConnectionStringBuilder, SqlConnection,
///   SqlCommand, CREATE DATABASE/DROP DATABASE, DB_ID(), DbContext.Database.MigrateAsync().
/// - Project tự định nghĩa: tên biến môi trường RESOURCELAB_TEST_SQL_CONNECTION,
///   prefix database test, danh sách catalog cấm, quy tắc chỉ cleanup database
///   thuộc fixture hiện tại và việc fail fast thay vì fallback về owner connection.
/// </summary>
internal static class SqlTestDatabaseGuard
{
    internal const string EnvironmentVariable = "RESOURCELAB_TEST_SQL_CONNECTION";
    internal const string DatabasePrefix = "ResourceLabTest_";

    private static readonly HashSet<string> ForbiddenCatalogs = new(StringComparer.OrdinalIgnoreCase)
    {
        "ResourceLabDb",
        "master",
        "model",
        "msdb",
        "tempdb"
    };

    private static readonly Regex SafeDatabaseNamePattern =
        new(@"^[A-Za-z0-9_]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Đọc connection dành riêng cho test từ biến môi trường.
    /// Không có fallback về ResourceLabDb, appsettings hay credential mặc định.
    /// </summary>
    internal static string GetBaseConnectionString()
    {
        // Nếu RUN_SQL_TESTS chưa bật thì test đã bị skip bởi EnvFact;
        // khi test được bật, thiếu cấu hình phải fail fast thay vì đoán connection.
        return ResolveBaseConnectionString(Environment.GetEnvironmentVariable(EnvironmentVariable));
    }

    internal static string ResolveBaseConnectionString(string? rawConnectionString)
    {
        var baseConnectionString = ValidateBaseConnectionString(rawConnectionString);
        return baseConnectionString;
    }

    /// <summary>
    /// Validate connection test trước khi dùng làm nguồn server/credential để provision.
    /// Catalog của base connection cũng không được là owner DB hoặc system DB.
    /// </summary>
    internal static string ValidateBaseConnectionString(string? rawConnectionString)
    {
        if (string.IsNullOrWhiteSpace(rawConnectionString))
        {
            throw new InvalidOperationException(
                $"SQL integration tests require an explicit '{EnvironmentVariable}' connection string. " +
                "Fallback to the owner database or hard-coded credentials is not allowed.");
        }

        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(rawConnectionString);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                $"'{EnvironmentVariable}' is not a valid SQL Server connection string.", ex);
        }

        if (string.IsNullOrWhiteSpace(builder.DataSource))
        {
            throw new InvalidOperationException(
                $"'{EnvironmentVariable}' must specify a SQL Server DataSource.");
        }

        if (string.IsNullOrWhiteSpace(builder.InitialCatalog))
        {
            throw new InvalidOperationException(
                $"'{EnvironmentVariable}' must specify an explicit non-owner InitialCatalog.");
        }

        if (ForbiddenCatalogs.Contains(builder.InitialCatalog))
        {
            throw new InvalidOperationException(
                $"'{EnvironmentVariable}' points to forbidden catalog '{builder.InitialCatalog}'. " +
                "Use a dedicated test connection, never ResourceLabDb or a system database.");
        }

        return builder.ConnectionString;
    }

    /// <summary>
    /// Tạo connection tới master chỉ dùng cho thao tác provision/cleanup.
    /// Đây là connection riêng, tách khỏi connection dùng để migrate/chạy test.
    /// </summary>
    internal static string BuildMasterConnectionString(string baseConnectionString)
    {
        var validatedBase = ValidateBaseConnectionString(baseConnectionString);
        var builder = new SqlConnectionStringBuilder(validatedBase)
        {
            InitialCatalog = "master"
        };
        return builder.ConnectionString;
    }

    /// <summary>
    /// Tạo tên database test duy nhất với prefix thống nhất.
    /// GUID tránh collision khi nhiều fixture/test process chạy song song hoặc
    /// một lần chạy trước bị dở dang. GUID không phải cơ chế authorization;
    /// quyền cleanup vẫn do fixture và ValidateCleanupTarget quyết định.
    /// </summary>
    internal static string BuildDatabaseName(string? label = null)
    {
        var safeLabel = string.IsNullOrWhiteSpace(label)
            ? "Integration"
            : Regex.Replace(label, "[^A-Za-z0-9_]", string.Empty);

        if (string.IsNullOrWhiteSpace(safeLabel))
        {
            safeLabel = "Integration";
        }

        if (safeLabel.Length > 32)
        {
            safeLabel = safeLabel[..32];
        }

        var name = $"{DatabasePrefix}{safeLabel}_{Guid.NewGuid():N}";
        return ValidateDatabaseName(name);
    }

    /// <summary>
    /// Policy tên database: chỉ chấp nhận database test có prefix của project,
    /// không phải owner/system database và chỉ gồm ký tự an toàn để quote identifier.
    /// </summary>
    internal static string ValidateDatabaseName(string? catalog)
    {
        if (string.IsNullOrWhiteSpace(catalog))
        {
            throw new InvalidOperationException("SQL test database name is missing.");
        }

        if (ForbiddenCatalogs.Contains(catalog))
        {
            throw new InvalidOperationException(
                $"SQL integration tests are forbidden from using catalog '{catalog}'.");
        }

        if (!catalog.StartsWith(DatabasePrefix, StringComparison.Ordinal) ||
            catalog.Length == DatabasePrefix.Length)
        {
            throw new InvalidOperationException(
                $"SQL test database name '{catalog}' must start with '{DatabasePrefix}' and include a unique suffix.");
        }

        if (!SafeDatabaseNamePattern.IsMatch(catalog))
        {
            throw new InvalidOperationException(
                $"SQL test database name '{catalog}' contains unsupported characters.");
        }

        return catalog;
    }

    /// <summary>
    /// Xác nhận catalog đang thao tác đúng là database do fixture hiện tại tạo.
    /// Không đủ nếu chỉ kiểm tra prefix: một fixture khác hoặc database còn sót
    /// từ lần chạy trước có cùng prefix vẫn phải bị từ chối.
    /// </summary>
    internal static string ValidateCleanupTarget(string? catalog, string? ownedDatabaseName)
    {
        var validatedCatalog = ValidateDatabaseName(catalog);
        if (string.IsNullOrWhiteSpace(ownedDatabaseName))
        {
            throw new InvalidOperationException(
                "Cleanup refused because the fixture has no recorded owned database.");
        }

        var validatedOwned = ValidateDatabaseName(ownedDatabaseName);
        if (!string.Equals(validatedCatalog, validatedOwned, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Cleanup refused for database '{validatedCatalog}': it is not owned by this fixture (owned database is '{validatedOwned}').");
        }

        return validatedCatalog;
    }

    internal static string ValidateTargetConnectionString(string connectionString, string ownedDatabaseName)
    {
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("SQL test target connection string is invalid.", ex);
        }

        if (string.IsNullOrWhiteSpace(builder.DataSource))
        {
            throw new InvalidOperationException("SQL test target connection string must specify a DataSource.");
        }

        ValidateCleanupTarget(builder.InitialCatalog, ownedDatabaseName);
        return builder.ConnectionString;
    }
}

/// <summary>
/// Database test cô lập cho một fixture.
///
/// Pseudocode an toàn:
/// - Chỉ được tạo qua CreateAsync() sau khi đọc và validate RESOURCELAB_TEST_SQL_CONNECTION.
/// - Tạo database mới với tên duy nhất (prefix chung + GUID); ghi nhận tên đó là tài sản
///   của riêng fixture này (_ownedDatabaseName + _ownsDatabase).
/// - Connection provision dùng master; connection migrate/test dùng đúng database vừa tạo
///   (không dùng master hay catalog của base connection để migrate/test).
/// - DisposeAsync validate lại danh tính database rồi mới drop, kể cả khi test throw.
/// - Không quét prefix để dọn database cũ; không cleanup database của fixture khác.
/// </summary>
public sealed class SqlTestDatabase : IAsyncDisposable
{
    private readonly string _masterConnectionString;
    private readonly string _ownedDatabaseName;
    private bool _ownsDatabase;

    private SqlTestDatabase(string name, string masterConnectionString, string baseConnectionString)
    {
        _ownedDatabaseName = SqlTestDatabaseGuard.ValidateDatabaseName(name);
        _masterConnectionString = masterConnectionString;

        var targetBuilder = new SqlConnectionStringBuilder(baseConnectionString)
        {
            InitialCatalog = _ownedDatabaseName
        };
        ConnectionString = SqlTestDatabaseGuard.ValidateTargetConnectionString(
            targetBuilder.ConnectionString,
            _ownedDatabaseName);
    }

    internal string Name => _ownedDatabaseName;

    internal string ConnectionString { get; }

    internal static async Task<SqlTestDatabase> CreateAsync(
        string? label = null,
        CancellationToken ct = default)
    {
        var baseConnectionString = SqlTestDatabaseGuard.GetBaseConnectionString();
        var masterConnectionString = SqlTestDatabaseGuard.BuildMasterConnectionString(baseConnectionString);
        var databaseName = SqlTestDatabaseGuard.BuildDatabaseName(label);
        var database = new SqlTestDatabase(databaseName, masterConnectionString, baseConnectionString);

        // Tạo database test duy nhất bằng master connection (provisioning),
        // không dùng connection của web app và không dùng catalog owner.
        await using (var connection = new SqlConnection(masterConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE [{databaseName}]";
            await command.ExecuteNonQueryAsync(ct);
        }

        // Chỉ đánh dấu ownership sau khi CREATE DATABASE thành công.
        database._ownsDatabase = true;
        return database;
    }

    internal DbContextOptions<ResourceLabDbContext> CreateOptions()
    {
        var connectionString = SqlTestDatabaseGuard.ValidateTargetConnectionString(
            ConnectionString,
            _ownedDatabaseName);
        return new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
    }

    internal ResourceLabDbContext CreateContext()
    {
        return new ResourceLabDbContext(CreateOptions());
    }

    internal async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var db = CreateContext();
        await db.Database.MigrateAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_ownsDatabase)
        {
            return;
        }

        // Validate lại danh tính ngay trước khi drop; chỉ database do fixture này tạo
        // mới được phép cleanup, không dựa vào prefix hay quét database còn sót.
        var target = SqlTestDatabaseGuard.ValidateCleanupTarget(_ownedDatabaseName, _ownedDatabaseName);

        SqlConnection.ClearAllPools();
        await using var connection = new SqlConnection(_masterConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            IF DB_ID(@name) IS NOT NULL
            BEGIN
                DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@name);
                EXEC sys.sp_executesql @sql;
            END
            """;
        command.Parameters.AddWithValue("@name", target);
        await command.ExecuteNonQueryAsync();

        // Chỉ đánh dấu đã cleanup sau khi DROP thành công; nếu drop lỗi, lỗi phải nổi lên
        // thay vì bị nuốt và bỏ lại database test.
        _ownsDatabase = false;
    }
}

/// <summary>
/// Base class cho test class có SQL integration test.
///
/// Luồng thực thi theo pseudocode:
/// 1. RUN_SQL_TESTS chưa bật -> [EnvFact("RUN_SQL_TESTS")] skip test, không đọc config,
///    không mở connection và không tạo database nào.
/// 2. RUN_SQL_TESTS=1 -> test gọi GetDatabaseAsync(), helper đọc riêng
///    RESOURCELAB_TEST_SQL_CONNECTION.
/// 3. Thiếu, rỗng, parse lỗi hoặc trỏ vào owner/system database -> throw ngay (fail fast);
///    tuyệt đối không fallback sang ResourceLabDb, appsettings hay credential hard-coded.
/// 4. Tạo database test với prefix thống nhất + GUID duy nhất; ghi nhận đây là database
///    do fixture hiện tại sở hữu.
/// 5. Chạy migration rồi execute integration test trên đúng database đó.
/// 6. Kết thúc bình thường hoặc test throw -> DisposeAsync xác minh lại database đúng
///    ownership của fixture rồi mới cleanup; không đụng database khác hay database còn sót.
///
/// Database chỉ được tạo lazy khi test SQL thực sự gọi GetDatabaseAsync(),
/// nên unit test trong cùng class không phụ thuộc SQL Server.
/// DisposeAsync luôn chạy kể cả khi test thất bại để cleanup đúng database fixture đã tạo.
/// </summary>
public abstract class SqlIntegrationTestBase : IAsyncLifetime
{
    private SqlTestDatabase? _database;

    protected SqlTestDatabase CurrentDatabase =>
        _database ?? throw new InvalidOperationException(
            "SQL test database has not been initialized for this test. Call GetDatabaseAsync() first.");

    protected async Task<SqlTestDatabase> GetDatabaseAsync(string label)
    {
        return _database ??= await SqlTestDatabase.CreateAsync(label);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_database is null)
        {
            return;
        }

        var database = _database;
        _database = null;
        await database.DisposeAsync();
    }
}
