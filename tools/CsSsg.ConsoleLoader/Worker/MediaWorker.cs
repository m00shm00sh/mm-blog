using CsSsg.Src.Bulk;
using CsSsg.Tooling;
using CsSsg.Src.Post;

namespace CsSsg.ConsoleLoader.Worker;

internal sealed class MediaWorker
{
    public static async Task<IReadOnlyList<string?>> BulkSetTagsAsync(IReadOnlyList<string> slugs, BulkApiClient client,
        CancellationToken token)
    {
        // Media forbids the Public visibility enum value, but adding the public tag through Tags makes it public.
        var command = new IManageCommand.SetTags(new IManageCommand.PostTags
        {
            Visibility = IManageCommand.PostVisibility.Tags,
            Tags = ["public"]
        });
        var items = slugs.Select((slug, index) => new BulkItem<IManageCommand.SetTags>(
            Id: $"tags-{index}",
            Target: new BulkTarget(Slug: slug),
            Input: command)).ToList();
        var outcomes = await client.PostBulkJsonAsync("/api/v1/bulk/media/tags", items, token);
        return outcomes.Select(outcome => outcome.Success
            ? null
            : outcome.ErrorMessage ?? $"{(int)outcome.Status}: bulk tag update failed").ToList();
    }
}
