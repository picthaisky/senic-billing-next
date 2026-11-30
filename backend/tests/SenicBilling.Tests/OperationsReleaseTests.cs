using Microsoft.Extensions.Configuration;
using Npgsql;
using SenicBilling.API.Security;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Storage;
using SenicBilling.Tests.TestSupport;

namespace SenicBilling.Tests;

/// <summary>
/// The operations release: how the database connection is put together, and how a running build
/// names itself. See docs/operations-release-notes.md.
/// </summary>
public class OperationsReleaseTests
{
    private static IConfiguration Settings(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    [Theory]
    [InlineData("plain-value-1")]
    [InlineData("semi;colon=equals")]
    [InlineData("quote'double\"back\\slash")]
    [InlineData(" spaces inside and around ")]
    [InlineData("Host=elsewhere;Username=other")]
    [InlineData("{braces}$dollar#hash%percent")]
    public void ConnectionParts_KeepEveryCharacterOfThePassword(string password)
    {
        var text = DatabaseConnection.Resolve(Settings(
            ("Database:Host", "database"), ("Database:Port", "5432"), ("Database:Name", "billing_db"),
            ("Database:Username", "app"), ("Database:Password", password),
            // The parts win over a string from a settings file.
            ("ConnectionStrings:DefaultConnection", "Host=ignored;Database=ignored;Username=ignored")));

        var parsed = new NpgsqlConnectionStringBuilder(text);
        Assert.Equal("database", parsed.Host);
        Assert.Equal(5432, parsed.Port);
        Assert.Equal("billing_db", parsed.Database);
        Assert.Equal("app", parsed.Username);
        Assert.Equal(password, parsed.Password);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-number")]
    [InlineData("0")]
    [InlineData("70000")]
    public void ConnectionParts_UseTheStandardPort_WhenNoneIsUsable(string? port)
    {
        var parsed = new NpgsqlConnectionStringBuilder(DatabaseConnection.Resolve(Settings(
            ("Database:Host", "database"), ("Database:Port", port), ("Database:Password", "x"))));

        Assert.Equal(5432, parsed.Port);
        Assert.Equal("senic_billing", parsed.Database);
        Assert.Equal("postgres", parsed.Username);
    }

    [Fact]
    public void WithoutParts_TheConfiguredConnectionStringIsUsedUnchanged()
    {
        const string configured = "Host=db.example;Port=6543;Database=d;Username=u;Password=p";

        Assert.Equal(configured, DatabaseConnection.Resolve(Settings(("ConnectionStrings:DefaultConnection", configured))));
        Assert.Equal(configured, DatabaseConnection.Resolve(Settings(
            ("Database:Host", "  "), ("ConnectionStrings:DefaultConnection", configured))));
    }

    [Fact]
    public void WithNothingConfigured_TheLocalDefaultHasNoPassword()
    {
        var parsed = new NpgsqlConnectionStringBuilder(DatabaseConnection.Resolve(Settings()));

        Assert.Equal("localhost", parsed.Host);
        Assert.True(string.IsNullOrEmpty(parsed.Password));
    }

    [Fact]
    public void Startup_HasNoCredentialLiterals()
    {
        var program = File.ReadAllText(Path.Combine(
            SecurityReleaseAccessTests.RepositoryRoot(), "backend", "src", "SenicBilling.API", "Program.cs"));

        Assert.DoesNotContain("Password=", program, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"Minio:(AccessKey|SecretKey)""\]\s*\?\?", program);
        Assert.Contains("StorageCredentials.Resolve(builder.Configuration)", program);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("user", "")]
    [InlineData(" ", "value")]
    public void Storage_WithoutBothCredentials_GetsAPairOfItsOwn_EachTime(string? accessKey, string? secretKey)
    {
        var settings = Settings(("Minio:AccessKey", accessKey), ("Minio:SecretKey", secretKey));

        var first = StorageCredentials.Resolve(settings);
        var second = StorageCredentials.Resolve(settings);

        Assert.False(first.Configured);
        Assert.NotEqual(first.AccessKey, second.AccessKey);
        Assert.NotEqual(first.SecretKey, second.SecretKey);
        Assert.True(first.SecretKey.Length >= 32);
    }

    [Fact]
    public void Storage_WithBothCredentials_UsesThemAsGiven()
    {
        var credentials = StorageCredentials.Resolve(Settings(("Minio:AccessKey", "user"), ("Minio:SecretKey", " a value ")));

        Assert.Equal(new StorageCredentials("user", " a value ", true), credentials);
    }

    [Theory]
    [InlineData("sha-0123abc", "sha-0123abc")]
    [InlineData(" v1.2.3_rc-1 ", "v1.2.3_rc-1")]
    [InlineData(null, AppVersion.Unknown)]
    [InlineData("", AppVersion.Unknown)]
    [InlineData("two words", AppVersion.Unknown)]
    [InlineData("line\r\nbreak", AppVersion.Unknown)]
    [InlineData("<b>", AppVersion.Unknown)]
    public void Version_IsAPlainTagOrUnknown(string? value, string expected) =>
        Assert.Equal(expected, AppVersion.Read(value));

    [Fact]
    public void Version_LongerThanATag_IsUnknown() =>
        Assert.Equal(AppVersion.Unknown, AppVersion.Read(new string('a', 65)));
}

/// <summary>The health endpoints of the real application.</summary>
[Collection(PostgresCollection.Name)]
public class OperationsReleaseHostTests(PostgresServer server)
{
    [Theory]
    [InlineData("/health")]
    [InlineData("/api/health")]
    public async Task Health_NamesTheRunningBuild_AndKeepsItsPlainBody(string path)
    {
        var database = await server.CreateDatabaseAsync();
        await using var app = new TestApp(database, TestApp.NewKey());

        using var response = await app.CreateClient().GetAsync(path);

        Assert.Equal(AppVersion.Current, Assert.Single(response.Headers.GetValues(AppVersion.Header)));
        // MinIO is not part of this test, so the status may be Unhealthy; the body is still one word.
        Assert.Contains(await response.Content.ReadAsStringAsync(), new[] { "Healthy", "Degraded", "Unhealthy" });
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
    }
}
