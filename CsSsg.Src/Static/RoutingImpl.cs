using System.Security.Claims;

using LanguageExt;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using RazorSlices;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Observability;
using CsSsg.Src.Post;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Slices.Static;
using CsSsg.Src.Slices.ViewModels.Media;
using CsSsg.Src.Slices.ViewModels;
using CsSsg.Src.Slices.ViewModels.Post;
using CsSsg.Src.Slices.ViewModels.Static;
using CsSsg.Src.Storage;
using CsSsg.Src.User;
using static CsSsg.Src.Post.SharedContent;
using static CsSsg.Src.Static.FilterConfigurationExtensions;
using static CsSsg.Src.Static.RoutingConstants;

namespace CsSsg.Src.Static;

internal sealed partial class RoutingImpl(
    ILoggerFactory loggerFactory,
    Resolver resolver,
    IFusionCache cache,
    AppMetrics metrics,
    IOptions<S3StorageOptions>? s3Options)
{
    private readonly ILogger<RoutingImpl> _logger = loggerFactory.CreateLogger<RoutingImpl>();
    private readonly string _staticInstanceLabel = s3Options?.Value.StaticInstance ?? "static";

    private static string LinkForName(string? name)
        => $"{STATIC_PREFIX}/{name}";

    internal void AddPublicRoutes(WebApplication app)
    {
        app.MapGet(STATIC_PREFIX + NAME_SLUG, InvokeDoGetStaticAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewStaticObjects)
            .AddIfModifiedSinceFilter(IfModifiedSinceFilterConfig)
            .Produces(StatusCodes.Status304NotModified)
            .AnnotateProducesFailure(badRequest: false, noHandler: true);
    }

    internal void AddHtmlRoutes(WebApplication app)
    {
        app.MapGet(STATIC_PREFIX, GetListingAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ViewStatic);

        app.MapGet(STATIC_PREFIX + NEW_SLUG, GetCreator)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticWrites);

        app.MapPost(STATIC_PREFIX, SubmitCreationFormAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticUploads);

        app.MapGet(STATIC_PREFIX + NAME_SLUG + EDIT_SUFFIX, GetUpdaterForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticWrites);

        app.MapPost(STATIC_PREFIX + NAME_SLUG, SubmitUpdateFormForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticUploads);

        app.MapGet(STATIC_PREFIX + NAME_SLUG + MANAGE_SUFFIX, GetManagePageForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ViewStaticHistory);

        app.MapPost(STATIC_PREFIX + NAME_SLUG + SUBMIT_RENAME_SUFFIX, SubmitRenameForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticWrites);

        app.MapPost(STATIC_PREFIX + NAME_SLUG + SUBMIT_DELETE_SUFFIX, SubmitDeleteForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticWrites);

        app.MapPost(STATIC_PREFIX + NAME_SLUG + SUBMIT_PRUNE_SUFFIX, SubmitPruneForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.StaticWrites);
    }

    private static bool HasAdmin(ClaimsPrincipal auth)
        => auth.HasAdminContentPermission();

    private static PostLayout MakeHeader()
        => ContentPageHelpers.MakeHeader(Media.RoutingConstants.MEDIA_PREFIX);

    private async Task<Either<Failure, (ContentBlob Blob, Stream Stream)>> DoGetStaticForNameAsync(
        string name, StorageConnections conns, CancellationToken token, int revision = 0)
    {
        using var operation = ContentOperation.Start(metrics, "static", "read");
        var locationResult = await cache.GetOrSetAsync(
            $"static.location/{name}@{revision}",
            async _ => await conns.DbContext.GetObjectLocationForSlugAsync(name, token, revision),
            tags: ["static", $"static.*/{name}"], token: token);

        if (locationResult.Case is Failure locationFailure)
        {
            operation.SetResult(locationFailure);
            return locationFailure;
        }
        var location = locationResult.Match(x => x, _ => throw new InvalidOperationException());
        var result = await ContentAssetOperations.FetchBlobAsync(resolver, conns, location, token);
        return operation.Track(result);
    }

    private async Task<Results<FileStreamHttpResult, NotFound, StatusCodeHttpResult>>
        InvokeDoGetStaticAsync(string name, HttpContext ctx, StorageConnections conns, CancellationToken token,
            int revision = 0)
    {
        var result = await DoGetStaticForNameAsync(name, conns, token, revision);
        return result.Match<Results<FileStreamHttpResult, NotFound, StatusCodeHttpResult>>(
            os => ContentAssetOperations.StreamBlob(ctx, os.Blob, os.Stream),
            failure => failure switch
            {
                Failure.NotFound => TypedResults.NotFound(),
                Failure.NoHandler => TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable),
                Failure.NotPermitted or Failure.Conflict or Failure.TooLong or Failure.BadRequest =>
                    throw UnexpectedEnumValueException.Create(failure),
                _ => throw UnexpectedEnumValueException.Create(failure)
            });
    }

    private static async Task<IResult> GetListingAsync(ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var entries = await repo.GetAllStaticEntriesAsync(DateTimeOffset.UtcNow.AddYears(1), 100, token);
        var listing = new StaticListing(MakeHeader(),
            entries.Select(e => new StaticListingEntry(e.Slug, LinkForName(e.Slug), e.ContentType, e.Size,
                e.LastModified, e.RevisionCount, LinkForName(e.Slug) + MANAGE_SUFFIX)),
            STATIC_PREFIX + NEW_SLUG);
        return TypedResults.RazorSlice<StaticListingView, StaticListing>(listing);
    }

    private static RazorSlice<Upload> RenderUploadPage(string? nameSlug, AntiforgeryTokenSet aft)
        => ContentPageHelpers.RenderUploadPage(STATIC_PREFIX, MakeHeader(), nameSlug, aft);

    private static IResult GetCreator(ClaimsPrincipal auth, HttpContext ctx, IAntiforgery af)
        => HasAdmin(auth) ? RenderUploadPage(null, af.GetAndStoreTokens(ctx)) : Results.Forbid();

    private static async Task<IResult> GetUpdaterForNameAsync(string name, ClaimsPrincipal auth, HttpContext ctx,
        AppDbContext repo, IAntiforgery af, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        return await repo.GetMetadataForStaticAsync(name, token) is null
            ? Results.NotFound()
            : RenderUploadPage(name, af.GetAndStoreTokens(ctx));
    }

    private async Task<IResult> SubmitCreationFormAsync(IFormFile upload, ClaimsPrincipal auth,
        StorageConnections conns, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        auth.RequireUid();
        await using var stream = upload.OpenReadStream();
        var result = await DoSubmitStaticUpsertAsync(upload.FileName,
            new ContentBlob(upload.ContentType, ":inline:", -1), stream, auth, conns, token, upload.Length);
        return result.Match(inserted => Results.Redirect(LinkForName(inserted.Slug)),
            f => f.AsResult());
    }

    private async Task<IResult> SubmitUpdateFormForNameAsync(string name, IFormFile upload,
        ClaimsPrincipal auth, HttpContext ctx, StorageConnections conns, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var metadata = await conns.DbContext.GetMetadataForStaticAsync(name, token);
        if (metadata is null)
            return Results.NotFound();
        await using var stream = upload.OpenReadStream();
        var result = await DoSubmitStaticEditForNameAsync(name, auth,
            new ContentBlob(upload.ContentType, ":inline:", -1), stream, metadata.Value.Item2, conns,
            token, upload.Length);
        return result.Match(f => f.AsResult(), () => Results.Redirect(LinkForName(name)));
    }

    private static async Task<IResult> GetManagePageForNameAsync(string name, ClaimsPrincipal auth, HttpContext ctx,
        AppDbContext repo, IAntiforgery af, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var metadata = await repo.GetMetadataForStaticAsync(name, token, expandRevisions: true);
        if (metadata is null)
            return Results.NotFound();
        var (entry, _) = metadata.Value;
        var aft = af.GetAndStoreTokens(ctx);
        var view = new StaticManageEntry(MakeHeader(), name, entry.ContentType, entry.Size, entry.Revisions,
            aft, LinkForName(name) + SUBMIT_RENAME_SUFFIX, LinkForName(name) + SUBMIT_DELETE_SUFFIX,
            LinkForName(name) + SUBMIT_PRUNE_SUFFIX);
        return TypedResults.RazorSlice<StaticManageView, StaticManageEntry>(view);
    }

    private async Task<IResult> SubmitRenameForNameAsync(string name, IFormCollection form,
        ClaimsPrincipal auth, AppDbContext repo, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var uid = auth.RequireUid();
        return await ManageCommandForms.SubmitAsync<IManageCommand.Rename>(form, IManageCommand.FormFrom.Rename,
            async renameCommand =>
            {
                var result = await DoSubmitStaticRenameAsync(name, uid, renameCommand.RenameTo, repo, token);
                return result.Match(resolvedSlug => Results.Redirect(LinkForName(resolvedSlug)),
                    f => f.AsResult());
            });
    }

    private async Task<IResult> SubmitDeleteForNameAsync(string name, IFormCollection form,
        ClaimsPrincipal auth, StorageConnections conns, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var metadata = await conns.DbContext.GetMetadataForStaticAsync(name, token);
        if (metadata is null)
            return Results.NotFound();
        var cToken = metadata.Value.Item2;
        return await ManageCommandForms.SubmitAsync<IManageCommand.Delete>(form, IManageCommand.FormFrom.Delete,
            async _ =>
            {
                var result = await DoDeleteStaticAsync(name, cToken, conns, token);
                return result.Match(f => f.AsResult(), () => Results.Redirect(STATIC_PREFIX));
            });
    }

    private async Task<IResult> SubmitPruneForNameAsync(string name, IFormCollection form,
        ClaimsPrincipal auth, StorageConnections conns, IAntiforgery aft, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var metadata = await conns.DbContext.GetMetadataForStaticAsync(name, token);
        if (metadata is null)
            return Results.NotFound();
        var cToken = metadata.Value.Item2;
        return await ManageCommandForms.SubmitAsync<IManageCommand.PruneRevisions>(
            form, IManageCommand.FormFrom.Prune, async _ =>
            {
                var result = await DoPruneStaticRevisionsAsync(name, cToken, conns, token);
                return result.Match(f => f.AsResult(),
                    () => Results.Redirect(LinkForName(name) + MANAGE_SUFFIX));
            });
    }

    private async Task<Option<Failure>> DoPruneStaticRevisionsAsync(string name, ConcurrencyToken cToken,
        StorageConnections conns, CancellationToken token)
    {
        using var operation = ContentOperation.Start(metrics, "static", "prune");
        var result = await conns.DbContext.PruneStaticRevisionsAsync(name, cToken, token);
        operation.SetResult(result);
        if (result.IsNone)
            await InvalidateStaticCachesAsync(name, null, token);
        return result;
    }

    private async Task<Either<Failure, StaticUploadResult>> DoSubmitStaticUpsertAsync(string filename,
        ContentBlob entry, Stream data, ClaimsPrincipal user, StorageConnections conns,
        CancellationToken token, long? contentLength = null)
    {
        using var operation = ContentOperation.Start(metrics, "static", "create");
        using var upload = ContentUploadOperation.Start(metrics, UploadMetricKind.Static, "create", contentLength);
        var repo = conns.DbContext;
        var sizeLimit = await repo.GetUserMediaUploadSizeLimitAsync(user, token);
        var uid = user.RequireUid();
        var preparedResult = await ContentAssetOperations.PrepareUploadAsync(data, sizeLimit, token);
        if (preparedResult.Case is Failure prepareFailure)
        {
            operation.SetResult(prepareFailure);
            upload.SetResult(Either<Failure, StaticUploadResult>.Left(prepareFailure));
            return prepareFailure;
        }
        await using var prepared = preparedResult.Match(x => x, _ => throw new InvalidOperationException());
        var uploadData = prepared.Stream;
        var dataLength = prepared.Length;
        upload.SetContentLength(dataLength);
        entry = entry with { Size = dataLength };
        var slug = Slug.SlugifyFilename(filename);
        var locResult = await ContentAssetOperations.SaveBlobAsync(resolver, conns, _staticInstanceLabel,
            entry, uploadData, token);
        switch (locResult.Case)
        {
            case Failure f:
                operation.SetResult(f);
                upload.SetResult(Either<Failure, StaticUploadResult>.Left(f));
                return f;
            case string loc:
                entry = entry with { ContentLocation = loc };
                break;
        }

        var upsertStatus = await repo.UpsertStaticAsync(uid, slug, entry, token);
        switch (upsertStatus.Case)
        {
            case StaticUploadResult result:
                await InvalidateStaticCachesAsync(result.Slug, null, token);
                operation.SetResult("success");
                upload.SetResult(Either<Failure, StaticUploadResult>.Right(result));
                return result;
            case Failure f:
                await ContentAssetOperations.CompensateDeleteBlobAsync(resolver, conns,
                    entry.ContentLocation, null, token);
                operation.SetResult(f);
                upload.SetResult(Either<Failure, StaticUploadResult>.Left(f));
                return f;
            default:
                throw new InvalidOperationException("unexpected upsert result");
        }
    }

    private async Task<Either<Failure, string>> DoSubmitStaticRenameAsync(string name, Guid uid, string newName,
        AppDbContext repo, CancellationToken token)
    {
        using var operation = ContentOperation.Start(metrics, "static", "rename");
        var result = await repo.RenameStaticSlugAsync(uid, name, Slug.SlugifyFilename(newName), token);
        if (result.Case is string renamedSlug)
            await InvalidateStaticCachesAsync(name, renamedSlug, token);
        return operation.Track(result);
    }

    private async Task<Option<Failure>> DoSubmitStaticEditForNameAsync(string name, ClaimsPrincipal user,
        ContentBlob contents, Stream data, ConcurrencyToken cToken, StorageConnections conns,
        CancellationToken token, long? contentLength = null)
    {
        using var operation = ContentOperation.Start(metrics, "static", "update");
        using var upload = ContentUploadOperation.Start(metrics, UploadMetricKind.Static, "edit", contentLength);
        var repo = conns.DbContext;
        var sizeLimit = await repo.GetUserMediaUploadSizeLimitAsync(user, token);
        var uid = user.RequireUid();
        var preparedResult = await ContentAssetOperations.PrepareUploadAsync(data, sizeLimit, token);
        if (preparedResult.Case is Failure prepareFailure)
        {
            operation.SetResult(prepareFailure);
            upload.SetResult(Option<Failure>.Some(prepareFailure));
            return prepareFailure;
        }
        await using var prepared = preparedResult.Match(x => x, _ => throw new InvalidOperationException());
        var uploadData = prepared.Stream;
            var dataLength = prepared.Length;
            upload.SetContentLength(dataLength);
            contents = contents with { Size = dataLength };
            var locResult = await ContentAssetOperations.SaveBlobAsync(resolver, conns, _staticInstanceLabel,
                contents, uploadData, token);
            switch (locResult.Case)
            {
                case Failure f:
                    operation.SetResult(f);
                    upload.SetResult(Option<Failure>.Some(f));
                    return f;
                case string loc:
                    contents = contents with { ContentLocation = loc };
                    break;
            }

            var updateResult = await repo.UpdateStaticObjectAsync(uid, name, contents, cToken, token);
            if (updateResult.ToNullable() is { } updateFail)
            {
                await ContentAssetOperations.CompensateDeleteBlobAsync(resolver, conns,
                    contents.ContentLocation, null, token);
                operation.SetResult(updateFail);
                upload.SetResult(Option<Failure>.Some(updateFail));
                return updateFail;
            }

            await InvalidateStaticCachesAsync(name, null, token);
            operation.SetResult("success");
            upload.SetResult(Option<Failure>.None);
            return Option<Failure>.None;
    }

    private async Task<Option<Failure>> DoDeleteStaticAsync(string name,
        ConcurrencyToken cToken, StorageConnections conns, CancellationToken token)
    {
        using var operation = ContentOperation.Start(metrics, "static", "delete");
        var repo = conns.DbContext;
        var execDeleteResult = await repo.DeleteStaticAsync(name, cToken,
            resolver.CheckHandlersAvailable, token);
        switch (execDeleteResult.Case)
        {
            case Failure f:
                operation.SetResult(f);
                return f;
            case IEnumerable<string> toDelete:
                var storageDeleteResult = await ContentAssetOperations.DeleteBlobsAndRetireAsync(
                    resolver, conns, toDelete, token);
                foreach (var (_, failure) in storageDeleteResult)
                    if (failure != default && failure != Failure.NotFound)
                        _logger.LogWarning("static delete failed: {failure}", failure);
                break;
        }
        await InvalidateStaticCachesAsync(name, null, token);
        operation.SetResult("success");
        return Option<Failure>.None;
    }

    private async Task InvalidateStaticCachesAsync(string name, string? newName, CancellationToken token)
    {
        await cache.RemoveByTagAsync("static", token: token);
        await cache.RemoveAsync($"ifms-static/{name}", token: token);
        if (newName is not null)
            await cache.RemoveAsync($"ifms-static/{newName}", token: token);
    }
}
