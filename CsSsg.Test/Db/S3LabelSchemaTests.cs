using Microsoft.EntityFrameworkCore;
using Npgsql;

using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.Storage;
using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Db;

/// <summary>
/// Verifies the durable S3 label locator table stores only non-sensitive locator fields.
/// </summary>
public class S3LabelSchemaTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory = fixture.CreateContext;

    [Fact]
    public async Task TestS3Labels_ColumnsAreLocatorFieldsWithoutSecrets()
    {
        await using var db = _contextFactory();
        var conn = await db.GetPostgresConnectionAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT column_name, data_type, character_maximum_length, is_nullable
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 's3_labels'
            ORDER BY ordinal_position
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var columns = new List<(string Name, string Type, int? Length, string Nullable)>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            columns.Add((
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.GetString(3)));
        }

        Assert.Equal(["label", "region", "bucket", "service_url", "prefix"],
            columns.Select(c => c.Name).ToArray());
        Assert.Equal(64, columns.Single(c => c.Name == "label").Length);
        Assert.Equal("NO", columns.Single(c => c.Name == "label").Nullable);
        Assert.Equal(64, columns.Single(c => c.Name == "region").Length);
        Assert.Equal("YES", columns.Single(c => c.Name == "region").Nullable);
        Assert.Equal(255, columns.Single(c => c.Name == "bucket").Length);
        Assert.Equal("NO", columns.Single(c => c.Name == "bucket").Nullable);
        Assert.Equal(512, columns.Single(c => c.Name == "service_url").Length);
        Assert.Equal("YES", columns.Single(c => c.Name == "service_url").Nullable);
        Assert.Equal(255, columns.Single(c => c.Name == "prefix").Length);
        Assert.Equal("NO", columns.Single(c => c.Name == "prefix").Nullable);
        Assert.DoesNotContain(columns, c => c.Name.Contains("secret", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(columns, c => c.Name.Contains("token", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(columns, c => c.Name.Contains("credential", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(columns, c => c.Name.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TestS3Labels_UpdatesAreRejectedAndInsertConflictIsIgnored()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var label = $"immutable-{Guid.CreateVersion7():N}"[..32];
        await db.InsertS3LabelIfMissingAsync(new S3Label
        {
            Label = label,
            ServiceUrl = "http://example.invalid:9000",
            Bucket = "original",
            Prefix = "original-prefix"
        }, token);

        // Conflict is a no-op and does not rewrite the existing row.
        db.ChangeTracker.Clear();
        await db.InsertS3LabelIfMissingAsync(new S3Label
        {
            Label = label,
            Region = "region-b",
            Bucket = "changed",
            Prefix = "changed-prefix"
        }, token);
        var stored = await db.FindS3LabelAsync(label, token);
        Assert.NotNull(stored);
        Assert.Null(stored.Region);
        Assert.Equal("http://example.invalid:9000", stored.ServiceUrl);
        Assert.Equal("original", stored.Bucket);
        Assert.Equal("original-prefix", stored.Prefix);

        // Neither or both region/service_url violate the locator constraint.
        await Assert.ThrowsAsync<PostgresException>(async () => await db.Database.ExecuteSqlAsync(
            $"INSERT INTO s3_labels (label, bucket) VALUES ({label + "-neither"}, 'b')", token));
        await Assert.ThrowsAsync<PostgresException>(async () => await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO s3_labels (label, region, bucket, service_url)
             VALUES ({label + "-both"}, 'r', 'b', 'http://example.invalid')
             """, token));

        // The ignored insert must be detached so later EF operations on the same context still work.
        var otherLabel = $"other-{Guid.CreateVersion7():N}"[..32];
        await db.InsertS3LabelIfMissingAsync(new S3Label
        {
            Label = otherLabel,
            Region = "region-a",
            Bucket = "other-bucket"
        }, token);
        Assert.NotNull(await db.FindS3LabelAsync(otherLabel, token));

        // Direct inserts that omit prefix get the database default of "media".
        var defaultPrefixLabel = $"default-prefix-{Guid.CreateVersion7():N}"[..32];
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO s3_labels (label, region, bucket) VALUES ({defaultPrefixLabel}, 'region-a', 'b')",
            token);
        var defaulted = await db.FindS3LabelAsync(defaultPrefixLabel, token);
        Assert.NotNull(defaulted);
        Assert.Equal("media", defaulted.Prefix);

        var exception = await Assert.ThrowsAsync<PostgresException>(
            async () => await db.Database.ExecuteSqlAsync(
                $"UPDATE s3_labels SET bucket = 'changed' WHERE label = {label}", token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
    }
}
