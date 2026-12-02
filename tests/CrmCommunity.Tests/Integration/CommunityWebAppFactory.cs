using CrmCommunity.Web.Common.Storage;
using CrmCommunity.Web.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CrmCommunity.Tests.Integration;

public sealed class CommunityWebAppFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly string _environmentName;

    public CommunityWebAppFactory() : this("Development")
    {
    }

    internal CommunityWebAppFactory(string environmentName)
    {
        _environmentName = environmentName;

        var baseConnection = Environment.GetEnvironmentVariable("CRM_TEST_SQL_CONNECTION")
            ?? "Server=localhost,14333;Database=CrmCommunityTest;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";

        var builder = new SqlConnectionStringBuilder(baseConnection)
        {
            InitialCatalog = $"CrmCommunityTest_{Guid.NewGuid():N}"
        };

        ConnectionString = builder.ConnectionString;
        StorageRoot = Path.Combine(Path.GetTempPath(), "crm-community-int-storage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(StorageRoot);
    }

    public string ConnectionString { get; }
    public string StorageRoot { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(_environmentName);
        builder.UseSetting("ConnectionStrings:DefaultConnection", ConnectionString);
        builder.UseSetting("Storage:RootPath", StorageRoot);
        builder.UseSetting("Database:AutoMigrateAndSeed", "false");

        builder.ConfigureServices(services =>
        {
            var toRemove = services.Where(d =>
                    d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                    (d.ServiceType.IsGenericType &&
                     d.ServiceType.GetGenericTypeDefinition().Name.StartsWith("IDbContextOptionsConfiguration", StringComparison.Ordinal) &&
                     d.ServiceType.GenericTypeArguments.Contains(typeof(AppDbContext))))
                .ToList();

            foreach (var descriptor in toRemove)
            {
                services.Remove(descriptor);
            }

            services.RemoveAll<AppDbContext>();
            services.AddDbContext<AppDbContext>(options => options.UseSqlServer(ConnectionString));
            services.PostConfigure<StorageOptions>(options => options.RootPath = StorageRoot);
        });
    }

    public HttpClient CreateNoRedirectClient() =>
        CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

    public async Task InitializeAsync()
    {
        await DevDataSeeder.SeedAsync(Services);
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        SqlConnection.ClearAllPools();

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(ConnectionString)
            .Options;

        await using var db = new AppDbContext(dbOptions);
        await db.Database.EnsureDeletedAsync();

        if (Directory.Exists(StorageRoot))
        {
            Directory.Delete(StorageRoot, recursive: true);
        }
    }
}
