using Microsoft.EntityFrameworkCore;
using Npgsql;

using CsSsg.Src.Db;
using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Db;

/// <summary>
/// Verifies that database-generated IDs use version 7 UUIDs.
/// </summary>
public class IdDefaultTests : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory;

    public IdDefaultTests(PostgresFixture fixture)
    {
        _contextFactory = fixture.CreateContext;
    }

    [Fact]
    public async Task TestAllIdColumns_DefaultToUuidV7()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var conn = await db.GetPostgresConnectionAsync(token);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT c.relname, pg_get_expr(d.adbin, d.adrelid)
            FROM pg_attrdef d
            JOIN pg_attribute a ON a.attrelid = d.adrelid AND a.attnum = d.adnum
            JOIN pg_class c ON c.oid = d.adrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE a.attname = 'id'
              AND c.relkind = 'r'
              AND n.nspname = 'public'
            ORDER BY c.relname
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync(token);

        var defaults = new Dictionary<string, string>();
        while (await reader.ReadAsync(token))
            defaults.Add(reader.GetString(0), reader.GetString(1));

        string[] expectedTables =
        [
            "api_keys", "media", "media_blobs", "media_revisions", "media_tag_history", "media_tag_history_items",
            "media_tags", "post_comment_revisions", "post_comments", "post_revisions", "post_tag_history",
            "post_tag_history_items", "post_tags", "posts", "static_assets", "static_revisions",
            "user_role_history", "user_role_history_items", "user_roles", "users"
        ];

        Assert.Equal(expectedTables, defaults.Keys.ToArray());
        Assert.All(defaults.Values, expression => Assert.Equal("uuidv7()", expression));
    }

    [Fact]
    public async Task TestEfInsertedUser_GetsUuidV7Id()
    {
        await using var db = _contextFactory();
        var user = new CsSsg.Src.Db.User
        {
            Email = $"{Guid.CreateVersion7():N}@test.local",
            PassV2 = ""
        };

        db.Users.Add(user);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        // the version nibble is the first character of the third UUID group
        Assert.Equal('7', user.Id.ToString("N")[12]);
    }
}
