using Microsoft.Data.SqlClient;

namespace CrmCommunity.Tests;

public sealed class SqlTestDatabaseGuardTests
{
    private const string TestServerPrefix = "Server=localhost,14333;User Id=sa;Password=test-only;TrustServerCertificate=True;Database=";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveBaseConnectionString_MissingTestConnection_FailsFast(string? raw)
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => SqlTestDatabaseGuard.ResolveBaseConnectionString(raw));

        Assert.Contains("RESOURCELAB_TEST_SQL_CONNECTION", ex.Message);
    }

    [Theory]
    [InlineData("Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=test-only;TrustServerCertificate=True;")]
    [InlineData("Server=localhost,14333;Database=master;User Id=sa;Password=test-only;TrustServerCertificate=True;")]
    [InlineData("Server=localhost,14333;Database=tempdb;User Id=sa;Password=test-only;TrustServerCertificate=True;")]
    [InlineData("Server=localhost,14333;Database=msdb;User Id=sa;Password=test-only;TrustServerCertificate=True;")]
    [InlineData("Server=localhost,14333;Database=model;User Id=sa;Password=test-only;TrustServerCertificate=True;")]
    public void ResolveBaseConnectionString_OwnerOrSystemDatabase_Rejected(string connectionString)
    {
        Assert.Throws<InvalidOperationException>(
            () => SqlTestDatabaseGuard.ResolveBaseConnectionString(connectionString));
    }

    [Fact]
    public void ResolveBaseConnectionString_MissingCatalog_Rejected()
    {
        Assert.Throws<InvalidOperationException>(
            () => SqlTestDatabaseGuard.ResolveBaseConnectionString(
                "Server=localhost,14333;User Id=sa;Password=test-only;TrustServerCertificate=True;"));
    }

    [Fact]
    public void ResolveBaseConnectionString_DedicatedNonOwnerConnection_Accepted()
    {
        var connectionString = SqlTestDatabaseGuard.ResolveBaseConnectionString(
            TestServerPrefix + "ResourceLabTest_Base;");

        var builder = new SqlConnectionStringBuilder(connectionString);
        Assert.Equal("ResourceLabTest_Base", builder.InitialCatalog);
        Assert.Equal("localhost,14333", builder.DataSource);
    }

    [Theory]
    [InlineData("ResourceLabDb")]
    [InlineData("ResourceLabDb_LifecycleTests")]
    [InlineData("master")]
    [InlineData("tempdb")]
    [InlineData("ResourceLabTest_")]
    [InlineData("OtherPrefix_abc")]
    [InlineData("ResourceLabTest_bad-name")]
    public void ValidateDatabaseName_WrongPrefixForbiddenOrInvalid_Rejected(string catalog)
    {
        Assert.Throws<InvalidOperationException>(
            () => SqlTestDatabaseGuard.ValidateDatabaseName(catalog));
    }

    [Fact]
    public void ValidateDatabaseName_ValidPrefixedDatabase_Accepted()
    {
        var name = SqlTestDatabaseGuard.BuildDatabaseName("GuardTest");

        Assert.StartsWith("ResourceLabTest_", name);
        Assert.Equal(name, SqlTestDatabaseGuard.ValidateDatabaseName(name));
    }

    [Fact]
    public void BuildDatabaseName_ProducesUniqueNamesForConcurrentFixtures()
    {
        var names = Enumerable.Range(0, 32)
            .Select(_ => SqlTestDatabaseGuard.BuildDatabaseName("Fixture"))
            .ToArray();

        Assert.All(names, name => Assert.StartsWith("ResourceLabTest_", name));
        Assert.Equal(names.Length, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void ValidateCleanupTarget_ForeignOrStaleDatabase_Rejected()
    {
        var owned = SqlTestDatabaseGuard.BuildDatabaseName("OwnedFixture");
        var foreign = SqlTestDatabaseGuard.BuildDatabaseName("OwnedFixture");
        var legacyFixed = "ResourceLabDb_LifecycleTests";

        Assert.Throws<InvalidOperationException>(
            () => SqlTestDatabaseGuard.ValidateCleanupTarget(foreign, owned));
        Assert.Throws<InvalidOperationException>(
            () => SqlTestDatabaseGuard.ValidateCleanupTarget(legacyFixed, owned));
        Assert.Throws<InvalidOperationException>(
            () => SqlTestDatabaseGuard.ValidateCleanupTarget(owned, null));
        Assert.Throws<InvalidOperationException>(
            () => SqlTestDatabaseGuard.ValidateCleanupTarget(owned, foreign));
    }

    [Fact]
    public void ValidateCleanupTarget_OwnedDatabase_Accepted()
    {
        var owned = SqlTestDatabaseGuard.BuildDatabaseName("OwnedFixture");

        Assert.Equal(owned, SqlTestDatabaseGuard.ValidateCleanupTarget(owned, owned));
    }

    [Fact]
    public void ValidateTargetConnectionString_OwnerOrForeignDatabase_Rejected()
    {
        var owned = SqlTestDatabaseGuard.BuildDatabaseName("TargetFixture");
        var foreign = SqlTestDatabaseGuard.BuildDatabaseName("TargetFixture");
        var ownerConnection = TestServerPrefix + "ResourceLabDb;";
        var foreignConnection = TestServerPrefix + foreign + ";";
        var ownedConnection = TestServerPrefix + owned + ";";

        Assert.Throws<InvalidOperationException>(
            () => SqlTestDatabaseGuard.ValidateTargetConnectionString(ownerConnection, owned));
        Assert.Throws<InvalidOperationException>(
            () => SqlTestDatabaseGuard.ValidateTargetConnectionString(foreignConnection, owned));
        var validated = SqlTestDatabaseGuard.ValidateTargetConnectionString(ownedConnection, owned);
        var validatedBuilder = new SqlConnectionStringBuilder(validated);
        Assert.Equal(owned, validatedBuilder.InitialCatalog);
        Assert.Equal("localhost,14333", validatedBuilder.DataSource);
    }
}
