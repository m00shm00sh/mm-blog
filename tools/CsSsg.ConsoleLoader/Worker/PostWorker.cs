using CsSsg.Src.Bulk;
using CsSsg.Tooling;
using CsSsg.Src.Post;

namespace CsSsg.ConsoleLoader.Worker;

internal sealed class PostWorker
{
    public static async Task<IReadOnlyList<string?>> BulkSetTagsAsync(IReadOnlyList<string> slugs, BulkApiClient client,
        CancellationToken token)
    {
        var command = new IManageCommand.SetTags(new IManageCommand.PostTags
        {
            Visibility = IManageCommand.PostVisibility.Public
        });
        var items = slugs.Select((slug, index) => new BulkItem<IManageCommand.SetTags>(
            Id: $"tags-{index}",
            Target: new BulkTarget(Slug: slug),
            Input: command)).ToList();
        var outcomes = await client.PostBulkJsonAsync("/api/v1/bulk/blog/tags", items, token);
        return outcomes.Select(outcome => outcome.Success
            ? null
            : outcome.ErrorMessage ?? $"{(int)outcome.Status}: bulk tag update failed").ToList();
    }
}
