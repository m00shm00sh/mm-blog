using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;

namespace CsSsg.Test.User;

internal static class UsageSeed
{
    internal static async Task SeedUsageAsync(AppDbContext db, string email,
        IReadOnlyList<string> articleRevisions, IReadOnlyList<int> mediaRevisionLengths, CancellationToken token)
    {
        var userId = await db.Users.AsNoTracking()
            .Where(u => u.Email == email)
            .Select(u => u.Id)
            .SingleAsync(token);
        if (articleRevisions.Count > 0)
        {
            var postId = Guid.CreateVersion7();
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO posts (id, slug, author_id) VALUES ({postId}, {postId:N}, {userId})", token);
            foreach (var contents in articleRevisions)
            {
                await db.Database.ExecuteSqlAsync(
                    $"""
                     INSERT INTO post_revisions (display_title, contents, author_id, post_id)
                     VALUES ('title', {contents}, {userId}, {postId})
                     """, token);
            }
        }
        if (mediaRevisionLengths.Count > 0)
        {
            var mediaId = Guid.CreateVersion7();
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO media (id, slug, author_id) VALUES ({mediaId}, {mediaId:N}, {userId})", token);
            foreach (var length in mediaRevisionLengths)
            {
                var location = "seed:" + Guid.NewGuid().ToString("N");
                await db.Database.ExecuteSqlAsync(
                    $"""
                     INSERT INTO media_revisions (content_length, content_type, location, author_id, media_id)
                     VALUES ({length}, 'text/plain', {location}, {userId}, {mediaId})
                     """, token);
            }
        }
    }
}
