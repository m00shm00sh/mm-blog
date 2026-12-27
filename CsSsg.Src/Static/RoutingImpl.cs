using System.Globalization;
using System.Security.Claims;

using LanguageExt;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using RazorSlices;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Filters;
using CsSsg.Src.Media;
using CsSsg.Src.Observability;
using CsSsg.Src.Post;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Slices.Media;
using CsSsg.Src.Slices.Static;
using CsSsg.Src.Slices.ViewModels.Media;
using CsSsg.Src.Slices.ViewModels.Post;
using CsSsg.Src.Slices.ViewModels.Static;
using CsSsg.Src.Storage;
using CsSsg.Src.User;
using static CsSsg.Src.Post.IManageCommand;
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

    internal void AddHtmlRoutes(WebApplication app)
    {
        app.MapGet(STATIC_PREFIX, GetListingAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ViewMedia);

        app.MapGet(STATIC_PREFIX + NAME_SLUG, InvokeDoGetStaticAsync)
            .UseCookieAuthentication()
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitBuckets.ViewPosts)
            .AddIfModifiedSinceFilter(IfModifiedSinceFilterConfig);

        app.MapGet(STATIC_PREFIX + NEW_SLUG, GetCreator)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites);

        app.MapPost(STATIC_PREFIX, SubmitCreationFormAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaUploads);

        app.MapGet(STATIC_PREFIX + NAME_SLUG + EDIT_SUFFIX, GetUpdaterForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites);

        app.MapPost(STATIC_PREFIX + NAME_SLUG, SubmitUpdateFormForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaUploads);

        app.MapGet(STATIC_PREFIX + NAME_SLUG + MANAGE_SUFFIX, GetManagePageForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ViewMediaHistory);

        app.MapPost(STATIC_PREFIX + NAME_SLUG + SUBMIT_RENAME_SUFFIX, SubmitRenameForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites);

        app.MapPost(STATIC_PREFIX + NAME_SLUG + SUBMIT_DELETE_SUFFIX, SubmitDeleteForNameAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.MediaWrites);
    }

    private static bool HasAdmin(ClaimsPrincipal auth)
        => auth.HasAdminContentPermission();

    private static PostLayout MakeHeader()
        => new PostLayout(
            NewPostLink: Post.RoutingExtensions.LinkForName(Post.RoutingConstants.NEW_SLUG),
            MediaHomeLink: Media.RoutingConstants.MEDIA_PREFIX,
            UserLink: User.RoutingConstants.USER_PREFIX
        );

    private async Task<Results<FileStreamHttpResult, NotFound, StatusCodeHttpResult>>
        InvokeDoGetStaticAsync(string name, HttpContext ctx, StorageConnections conns, CancellationToken token,
            int revision = 0)
    {
        using var operation = ContentOperation.Start(metrics, "static", "read");
        var locationResult = await cache.GetOrSetAsync<Either<Failure, Static.Object>>(
            $"static.location/{name}@{revision}",
            async _ => await conns.DbContext.GetObjectLocationForSlugAsync(name, token, revision),
            tags: ["static", $"static.*/{name}"], token: token);

        if (locationResult.Case is Failure locationFailure)
        {
            operation.SetResult(locationFailure);
            return locationFailure switch
            {
                Failure.NotFound => TypedResults.NotFound(),
                Failure.NoHandler => TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable),
                _ => throw UnexpectedEnumValueException.Create(locationFailure)
            };
        }
        var o = locationResult.Match(x => x, _ => throw new InvalidOperationException());
        var streamResult = await resolver.FetchBlobAsync(conns, o.ContentLocation, token);
        var result = streamResult.Map(s => (o, s));
        return result.Match<Results<FileStreamHttpResult, NotFound, StatusCodeHttpResult>>(
            os =>
            {
                var (o, s) = os;
                ctx.Response.RegisterForDispose(s);
                var file = TypedResults.Stream(s, contentType: o.ContentType, lastModified: o.LastModified);
                if (file.LastModified is { } lastModified)
                    ctx.SetModifiedSinceValue(lastModified.UtcDateTime);
                return file;
            },
            failure => failure switch
            {
                Failure.NotFound => TypedResults.NotFound(),
                Failure.NoHandler => TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable),
                _ => throw UnexpectedEnumValueException.Create(failure)
            });
    }

    private async Task<IResult> GetListingAsync(ClaimsPrincipal auth, AppDbContext repo, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var entries = await repo.GetAllStaticEntriesAsync(DateTimeOffset.UtcNow.AddYears(1), 100, token);
        var listing = new StaticListing(MakeHeader(),
            entries.Select(e => new StaticListingEntry(e.Slug, LinkForName(e.Slug), e.ContentType, e.Size,
                e.AuthorHandle, e.LastModified, e.RevisionCount, LinkForName(e.Slug) + MANAGE_SUFFIX)),
            STATIC_PREFIX + NEW_SLUG);
        return TypedResults.RazorSlice<StaticListingView, StaticListing>(listing);
    }

    private static IResult RenderUploadPage(string? nameSlug, AntiforgeryTokenSet aft)
    {
        var toSubmitPage = nameSlug is null ? LinkForName("") : LinkForName(nameSlug);
        return TypedResults.RazorSlice<UploaderView, Upload>(
            new Upload(MakeHeader(), aft, toSubmitPage, nameSlug));
    }

    private static IResult GetCreator(ClaimsPrincipal auth, HttpContext ctx, IAntiforgery af)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        return RenderUploadPage(null, af.GetAndStoreTokens(ctx));
    }

    private async Task<IResult> GetUpdaterForNameAsync(string name, ClaimsPrincipal auth, HttpContext ctx,
        AppDbContext repo, IAntiforgery af, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        if (await repo.GetMetadataForStaticAsync(name, token) is null)
            return Results.NotFound();
        return RenderUploadPage(name, af.GetAndStoreTokens(ctx));
    }

    private async Task<IResult> SubmitCreationFormAsync(IFormFile upload, ClaimsPrincipal auth,
        StorageConnections conns, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        auth.RequireUid();
        await using var stream = upload.OpenReadStream();
        var result = await DoSubmitStaticCreationAsync(upload.FileName,
            new Static.Object(upload.ContentType, ":inline:", -1), stream, auth, conns, token, upload.Length);
        return result.Match(insertedName => Results.Redirect(LinkForName(insertedName)),
            f => f.AsResult());
    }

    private async Task<IResult> SubmitUpdateFormForNameAsync(string name, IFormFile upload,
        ClaimsPrincipal auth, HttpContext ctx, StorageConnections conns, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var metadata = await conns.DbContext.GetMetadataForStaticAsync(name, token, resolveAuthor: false);
        if (metadata is null)
            return Results.NotFound();
        await using var stream = upload.OpenReadStream();
        var result = await DoSubmitStaticEditForNameAsync(name, auth,
            new Static.Object(upload.ContentType, ":inline:", -1), stream, metadata.Value.Item2, conns,
            token, upload.Length);
        return result.Match(f => f.AsResult(), () => Results.Redirect(LinkForName(name)));
    }

    private async Task<IResult> GetManagePageForNameAsync(string name, ClaimsPrincipal auth, HttpContext ctx,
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
            aft, LinkForName(name) + SUBMIT_RENAME_SUFFIX, LinkForName(name) + SUBMIT_DELETE_SUFFIX);
        return TypedResults.RazorSlice<StaticManageView, StaticManageEntry>(view);
    }

    private async Task<IResult> SubmitRenameForNameAsync(string name, IFormCollection form,
        ClaimsPrincipal auth, AppDbContext repo, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var uid = auth.RequireUid();
        var metadata = await repo.GetMetadataForStaticAsync(name, token, resolveAuthor: false);
        if (metadata is null)
            return Results.NotFound();
        var cToken = metadata.Value.Item2;
        return await ManageCommandForms.SubmitAsync<IManageCommand.Rename>(form, IManageCommand.FormFrom.Rename,
            async renameCommand =>
            {
                var result = await repo.RenameStaticSlugAsync(uid, name, Slugify(renameCommand.RenameTo), cToken,
                    token);
                if (result.Case is string newSlug)
                    await InvalidateStaticCachesAsync(name, newSlug, token);
                return result.Match(newSlug => Results.Redirect(LinkForName(newSlug)),
                    f => f.AsResult());
            });
    }

    private async Task<IResult> SubmitDeleteForNameAsync(string name, IFormCollection form,
        ClaimsPrincipal auth, StorageConnections conns, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var uid = auth.RequireUid();
        var metadata = await conns.DbContext.GetMetadataForStaticAsync(name, token, resolveAuthor: false);
        if (metadata is null)
            return Results.NotFound();
        var cToken = metadata.Value.Item2;
        return await ManageCommandForms.SubmitAsync<IManageCommand.Delete>(form, IManageCommand.FormFrom.Delete,
            async _ =>
            {
                var result = await DoDeleteStaticAsync(name, uid, cToken, conns, token);
                return result.Match(f => f.AsResult(), () => Results.Redirect(STATIC_PREFIX));
            });
    }

    private static string Slugify(string filename) => SharedTypes.Slug.SlugifyFilename(filename);

    private async Task<Either<Failure, string>> DoSubmitStaticCreationAsync(string filename,
        Static.Object entry, Stream data, ClaimsPrincipal user, StorageConnections conns,
        CancellationToken token, long? contentLength = null)
    {
        using var operation = ContentOperation.Start(metrics, "static", "create");
        using var upload = StaticUploadOperation.Start(metrics, "create", contentLength);
        var repo = conns.DbContext;
        var sizeLimit = await repo.GetUserMediaUploadSizeLimitAsync(user, token);
        var uid = user.RequireUid();
        var originalData = data;
        if (await data.BufferIfNotSeekableAsync(sizeLimit, token) is { } buffered)
            data = buffered;
        else
        {
            operation.SetResult(Failure.TooLong);
            upload.SetResult(Either<Failure, string>.Left(Failure.TooLong));
            return Failure.TooLong;
        }

        try
        {
            var dataLength = data.Length;
            upload.SetContentLength(dataLength);
            if (sizeLimit < dataLength)
            {
                operation.SetResult(Failure.TooLong);
                upload.SetResult(Either<Failure, string>.Left(Failure.TooLong));
                return Failure.TooLong;
            }
            entry = entry with { Size = dataLength };
            filename = Slugify(filename);
            var locResult = await resolver.SaveBlobAsync(conns,
                new BlobStoreRequest(dataLength, entry.ContentType, _staticInstanceLabel), data, token);
            switch (locResult.Case)
            {
                case Failure f:
                    operation.SetResult(f);
                    upload.SetResult(Either<Failure, string>.Left(f));
                    return f;
                case string loc:
                    entry = entry with { ContentLocation = loc };
                    break;
            }

            var insertStatus = await repo.CreateNewStaticAsync(uid, filename, entry, token);
            switch (insertStatus.Case)
            {
                case SharedContent.InsertResult inserted:
                    await InvalidateStaticCachesAsync(inserted.InsertedName, null, token);
                    operation.SetResult("success");
                    upload.SetResult(Either<Failure, string>.Right(inserted.InsertedName));
                    return inserted.InsertedName;
                case Failure f:
                    var result = (await resolver.DeleteBlobsAsync(conns, [entry.ContentLocation], token)).ToList();
                    if (result.Count != 1)
                        throw new InvalidOperationException(
                            $"unexpected: we had one blob to delete but {result.Count} were returned");
                    await repo.RemoveCompletedInflightBlobsAsync(result, token);
                    operation.SetResult(f);
                    upload.SetResult(Either<Failure, string>.Left(f));
                    return f;
                default:
                    throw new InvalidOperationException("unexpected insert result");
            }
        }
        finally
        {
            if (!ReferenceEquals(data, originalData))
                await data.DisposeAsync();
        }
    }

    private async Task<Option<Failure>> DoSubmitStaticEditForNameAsync(string name, ClaimsPrincipal user,
        Static.Object contents, Stream data, SharedContent.ConcurrencyToken cToken, StorageConnections conns,
        CancellationToken token, long? contentLength = null)
    {
        using var operation = ContentOperation.Start(metrics, "static", "update");
        using var upload = StaticUploadOperation.Start(metrics, "edit", contentLength);
        var repo = conns.DbContext;
        var sizeLimit = await repo.GetUserMediaUploadSizeLimitAsync(user, token);
        var uid = user.RequireUid();
        var originalData = data;
        if (await data.BufferIfNotSeekableAsync(sizeLimit, token) is { } buffered)
            data = buffered;
        else
        {
            operation.SetResult(Failure.TooLong);
            upload.SetResult(Option<Failure>.Some(Failure.TooLong));
            return Failure.TooLong;
        }

        try
        {
            var dataLength = data.Length;
            upload.SetContentLength(dataLength);
            if (sizeLimit < dataLength)
            {
                operation.SetResult(Failure.TooLong);
                upload.SetResult(Option<Failure>.Some(Failure.TooLong));
                return Failure.TooLong;
            }
            contents = contents with { Size = dataLength };
            var locResult = await resolver.SaveBlobAsync(conns,
                new BlobStoreRequest(dataLength, contents.ContentType, _staticInstanceLabel), data, token);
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
            if (updateResult.IsSome)
            {
                var f = (Failure)updateResult.Case;
                var deletes = (await resolver.DeleteBlobsAsync(conns, [contents.ContentLocation], token)).ToList();
                await repo.RemoveCompletedInflightBlobsAsync(deletes, token);
                operation.SetResult(f);
                upload.SetResult(Option<Failure>.Some(f));
                return f;
            }

            await InvalidateStaticCachesAsync(name, null, token);
            operation.SetResult("success");
            upload.SetResult(Option<Failure>.None);
            return Option<Failure>.None;
        }
        finally
        {
            if (!ReferenceEquals(data, originalData))
                await data.DisposeAsync();
        }
    }

    private async Task<Option<Failure>> DoDeleteStaticAsync(string name, Guid userId,
        SharedContent.ConcurrencyToken cToken, StorageConnections conns, CancellationToken token)
    {
        using var operation = ContentOperation.Start(metrics, "static", "delete");
        var repo = conns.DbContext;
        var execDeleteResult = await repo.DeleteStaticAsync(userId, name, cToken,
            resolver.CheckHandlersAvailable, token);
        switch (execDeleteResult.Case)
        {
            case Failure f:
                operation.SetResult(f);
                return f;
            case IEnumerable<string> toDelete:
                var storageDeleteResult = (await resolver.DeleteBlobsAsync(conns, toDelete, token)).ToList();
                foreach (var (_, failure) in storageDeleteResult)
                    if (failure != default && failure != Failure.NotFound)
                        _logger.LogWarning("static delete failed: {failure}", failure);
                await repo.RemoveCompletedInflightBlobsAsync(storageDeleteResult, token);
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
