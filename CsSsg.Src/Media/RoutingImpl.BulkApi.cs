using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Bulk;
using CsSsg.Src.Db;
using CsSsg.Src.Storage;
using CsSsg.Src.Filters;
using CsSsg.Src.Post;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;

namespace CsSsg.Src.Media;

public sealed record BulkMediaFetchInput(bool IncludeContent = true, bool IncludeRevisions = false);

public sealed record BulkMediaListInput(int Limit = 10, string? BeforeOrAt = null, string[]? Xtags = null,
    string? User = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BulkMediaManifestItem(string? Id = null, BulkTarget? Target = null) : IBulkItem;

internal partial class RoutingImpl
{
    private static readonly JsonSerializerOptions BulkJsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true
        };

    internal void AddMediaBulkRoutes(RouteGroupBuilder apiGroup)
    {
        foreach (var (action, handler, bucket) in new (string, Delegate, string)[]
                 {
                     ("create", BulkMediaCreateAsync, RateLimitBuckets.MediaUploads),
                     ("update", BulkMediaUpdateAsync, RateLimitBuckets.MediaUploads),
                     ("upsert", BulkMediaUpsertAsync, RateLimitBuckets.MediaUploads)
                 })
        {
            apiGroup.MapPost($"/bulk/media/{action}", handler)
                .UseApiKeyAuthentication()
                .AddBulkApiMetadata($"POST /api/v1/bulk/media/{action}", bucket, 10, 300, 60)
                .Produces<BulkResponse>()
                .Produces(StatusCodes.Status400BadRequest)
                .Produces(StatusCodes.Status401Unauthorized)
                .Produces(StatusCodes.Status403Forbidden)
                .Produces(StatusCodes.Status413PayloadTooLarge)
                .Produces(StatusCodes.Status429TooManyRequests);
        }

        apiGroup.MapPost("/bulk/media/fetch", BulkMediaFetchAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/media/fetch", RateLimitBuckets.ViewMediaObjects, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/media/delete", BulkMediaDeleteAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/media/delete", RateLimitBuckets.MediaWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/media/list", BulkMediaListAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/media/list", RateLimitBuckets.ViewMedia, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/media/rename", BulkMediaRenameAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/media/rename", RateLimitBuckets.MediaWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/media/tags", BulkMediaTagsAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/media/tags", RateLimitBuckets.MediaWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/media/chauthor", BulkMediaChangeAuthorAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/media/chauthor", RateLimitBuckets.MediaWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);
    }

    private ILogger<ContentAccessPermissionFilter> _mediaAccessLogger()
        => _loggerFactory.CreateLogger<ContentAccessPermissionFilter>();

    private async Task<(BulkRequest<BulkMediaManifestItem>? Manifest, IFormCollection? Form, IResult? Error)>
        _readMediaUploadAsync(HttpContext http, CancellationToken token)
    {
        if (!http.Request.HasFormContentType)
            return (null, null, Results.StatusCode(StatusCodes.Status415UnsupportedMediaType));
        var form = await http.Request.ReadFormAsync(token);
        if (!form.TryGetValue("manifest", out var manifestValues)
            || string.IsNullOrWhiteSpace(manifestValues.ToString()))
            return (null, null, Results.BadRequest(new
            {
                error = "invalid_envelope",
                detail = "manifest is required"
            }));
        BulkRequest<BulkMediaManifestItem>? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BulkRequest<BulkMediaManifestItem>>(
                manifestValues.ToString(), BulkJsonOptions);
        }
        catch (JsonException)
        {
            return (null, null, Results.BadRequest(new { error = "invalid_envelope", detail = "invalid manifest" }));
        }

        if (manifest is null)
            return (null, null, Results.BadRequest(new { error = "invalid_envelope", detail = "invalid manifest" }));
        if (manifest.ValidateEnvelope() is { } error)
            return (null, null, Results.BadRequest(new { error = "invalid_envelope", detail = error }));
        var items = manifest.Items!;
        if (items.Any(item => string.IsNullOrWhiteSpace(item.Id)))
            return (null, null, Results.BadRequest(new
            {
                error = "invalid_envelope",
                detail = "media upload items require an id matching their file part"
            }));
        var ids = items.Select(item => item.Id!).ToHashSet(StringComparer.Ordinal);
        var files = form.Files;
        if (files.Count != ids.Count
            || files.Any(file => file.Name is null || !ids.Contains(file.Name))
            || ids.Any(id => files.GetFile(id) is null))
        {
            return (null, null, Results.BadRequest(new
            {
                error = "invalid_envelope",
                detail = "file parts must match manifest item ids"
            }));
        }

        return (manifest, form, null);
    }

    private async Task<IResult> _runMediaUploadAsync(HttpContext http, BulkRequest<BulkMediaManifestItem> manifest,
        IFormCollection form, BulkAdmissionService admissionService, Func<int, BulkMediaManifestItem, IFormFile,
            Task<BulkResultEntry>> execute, CancellationToken token)
    {
        var metadata = http.GetEndpoint()!.Metadata.GetMetadata<BulkApiMetadata>()!;
        var admission = admissionService.Admit(http, metadata, manifest.Items!.Count);
        if (admission.Error is not null)
            return admission.Error;
        var lease = admission.Lease!;
        BulkRateLimitContext.Set(http, lease);
        try
        {
            var response = await BulkApiExecutor.RunAsync(http, manifest.Items!, item => item.Id,
                (index, item) => execute(index, item, form.Files.GetFile(item.Id!)!));
            return Results.Ok(response);
        }
        finally
        {
            http.Items.Remove("BulkApiRateLimitLease");
            lease.Dispose();
        }
    }

    private async Task<IResult> BulkMediaCreateAsync(HttpContext http, ClaimsPrincipal auth,
        StorageConnections conns, BulkAdmissionService admissionService, CancellationToken token)
    {
        var (manifest, form, error) = await _readMediaUploadAsync(http, token);
        if (error is not null)
            return error;
        var repo = conns.DbContext;
        return await _runMediaUploadAsync(http, manifest!, form!, admissionService, async (index, item, file) =>
        {
            var create = await BulkContentAuthorization.VerifyCreateAsync(repo, auth, media: true, token);
            if (create.Match(_ => false, f => true))
                return BulkResults.FromFailure(index, item.Id, Failure.NotFound);
            await using var stream = file.OpenReadStream();
            var contentType = string.IsNullOrWhiteSpace(file.ContentType)
                ? "application/octet-stream"
                : file.ContentType;
            var result = await DoSubmitMediaCreationAsync(file.FileName,
                new ContentBlob(contentType, ":inline:", -1), stream, auth, conns, token, file.Length);
            return result.Match(
                slug => BulkResults.Success(index, item.Id, StatusCodes.Status201Created, new { slug }),
                failure => BulkResults.FromFailure(index, item.Id, failure));
        }, token);
    }

    private async Task<IResult> BulkMediaUpdateAsync(HttpContext http, ClaimsPrincipal auth,
        StorageConnections conns, BulkAdmissionService admissionService, CancellationToken token)
    {
        var (manifest, form, error) = await _readMediaUploadAsync(http, token);
        if (error is not null)
            return error;
        var repo = conns.DbContext;
        return await _runMediaUploadAsync(http, manifest!, form!, admissionService, async (index, item, file) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_mediaAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, false, token);
            if (authorized.IsLeft)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            await using var stream = file.OpenReadStream();
            var contentType = string.IsNullOrWhiteSpace(file.ContentType)
                ? "application/octet-stream"
                : file.ContentType;
            var result = await DoSubmitMediaEditForNameAsync(slug, auth,
                new ContentBlob(contentType, ":inline:", -1), stream, permission.IsPublic, permission.CToken, conns,
                token, file.Length);
            return result.Match(
                failure => BulkResults.FromFailure(index, item.Id, failure),
                () => BulkResults.Success(index, item.Id));
        }, token);
    }

    private async Task<IResult> BulkMediaUpsertAsync(HttpContext http, ClaimsPrincipal auth,
        StorageConnections conns, BulkAdmissionService admissionService, CancellationToken token)
    {
        var (manifest, form, error) = await _readMediaUploadAsync(http, token);
        if (error is not null)
            return error;
        var repo = conns.DbContext;
        return await _runMediaUploadAsync(http, manifest!, form!, admissionService, async (index, item, file) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            var contentType = string.IsNullOrWhiteSpace(file.ContentType)
                ? "application/octet-stream"
                : file.ContentType;
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_mediaAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, false, token);
            if (authorized.IsRight)
            {
                var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
                await using var stream = file.OpenReadStream();
                var result = await DoSubmitMediaEditForNameAsync(slug, auth,
                    new ContentBlob(contentType, ":inline:", -1), stream, permission.IsPublic, permission.CToken,
                    conns, token, file.Length);
                return result.Match(
                    failure => BulkResults.FromFailure(index, item.Id, failure),
                    () => BulkResults.Success(index, item.Id, StatusCodes.Status200OK,
                        new { slug, created = false }));
            }

            if (authorized.Match(_ => Failure.NotFound, f => f) != Failure.NotFound)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var create = await BulkContentAuthorization.VerifyCreateAsync(repo, auth, media: true, token);
            if (create.Match(_ => false, f => true))
                return BulkResults.FromFailure(index, item.Id, Failure.NotFound);
            await using var createStream = file.OpenReadStream();
            var created = await DoSubmitMediaCreationAsync(slug, new ContentBlob(contentType, ":inline:", -1),
                createStream, auth, conns, token, file.Length);
            return created.Match(
                inserted => BulkResults.Success(index, item.Id, StatusCodes.Status201Created,
                    new { slug = inserted, created = true }),
                failure => BulkResults.FromFailure(index, item.Id, failure));
        }, token);
    }

    private async Task<IResult> BulkMediaFetchAsync(HttpContext http,
        BulkRequest<BulkItem<BulkMediaFetchInput?>> request, ClaimsPrincipal auth, AppDbContext repo,
        StorageConnections conns, CancellationToken token)
    {
        var includeAnyContent = request.Items!.Any(item => item.Input?.IncludeContent ?? true);
        if (includeAnyContent
            && http.Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase)
            && !http.Request.Headers.Accept.ToString().Contains("*/*", StringComparison.Ordinal))
            return Results.StatusCode(StatusCodes.Status406NotAcceptable);

        if (!includeAnyContent)
        {
            var metadataResponse = await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id,
                async (index, item) => await _fetchMediaMetadataAsync(index, item, auth, repo, token));
            return Results.Ok(metadataResponse);
        }

        var lease = BulkRateLimitContext.Require(http);
        var results = new List<BulkResultEntry>();
        var parts = new List<BulkMediaPart>();
        for (var index = 0; index < request.Items!.Count; index++)
        {
            var item = request.Items[index];
            if (!lease.TryConsume())
            {
                results.Add(BulkResults.RateLimited(index, item.Id, lease.RetryAfter));
                continue;
            }

            var input = item.Input ?? new BulkMediaFetchInput();
            if (!input.IncludeContent)
            {
                results.Add(await _fetchMediaMetadataAsync(index, item, auth, repo, token));
                continue;
            }

            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
            {
                results.Add(BulkResults.Invalid(index, item.Id, "target.slug is required"));
                continue;
            }

            var authorized = await BulkContentAuthorization.AuthorizeAsync(_mediaAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, false, false, token);
            if (authorized.IsLeft)
            {
                results.Add(BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f)));
                continue;
            }

            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            var revision = item.Target?.Revision ?? 0;
            var fetched = await DoGetMediaForNameAsync(slug, permission.CToken, conns, token, revision);
            if (fetched.IsLeft)
            {
                results.Add(BulkResults.FromFailure(index, item.Id,
                    fetched.Match(_ => Failure.NotFound, f => f)));
                continue;
            }

            var (obj, stream) = fetched.Match(v => v, _ => throw new InvalidOperationException());
            http.Response.RegisterForDispose(stream);
            var includeRevisions = input.IncludeRevisions;
            object? revisions = null;
            if (includeRevisions)
            {
                var meta = await repo.GetMetadataForMediaAsync(slug, token, expandRevisions: true);
                revisions = meta?.Item1.Revisions;
            }
            results.Add(BulkResults.Success(index, item.Id, StatusCodes.Status200OK, new
            {
                content_type = obj.ContentType,
                size = obj.Size,
                last_modified = obj.LastModified,
                revisions
            }));
            parts.Add(new BulkMediaPart(item.Id ?? index.ToString(CultureInfo.InvariantCulture), obj.ContentType,
                stream));
        }

        var envelope = BulkResults.Envelope(results);
        return new BulkMediaFetchMultipartResult(envelope, parts);
    }

    private async Task<BulkResultEntry> _fetchMediaMetadataAsync(int index,
        BulkItem<BulkMediaFetchInput?> item, ClaimsPrincipal auth, AppDbContext repo, CancellationToken token)
    {
        if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
            return BulkResults.Invalid(index, item.Id, "target.slug is required");
        var authorized = await BulkContentAuthorization.AuthorizeAsync(_mediaAccessLogger(), _cache, repo,
            FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, false, false, token);
        if (authorized.IsLeft)
            return BulkResults.FromFailure(index, item.Id,
                authorized.Match(_ => Failure.NotFound, f => f));
        var includeRevisions = item.Input?.IncludeRevisions ?? false;
        var meta = await repo.GetMetadataForMediaAsync(slug, token, expandRevisions: includeRevisions);
        if (meta is null)
            return BulkResults.FromFailure(index, item.Id, Failure.NotFound);
        return BulkResults.Success(index, item.Id, StatusCodes.Status200OK, meta.Value.Item1);
    }

    private async Task<BulkResponse> BulkMediaDeleteAsync(HttpContext http,
        BulkRequest<BulkItem<JsonElement?>> request, ClaimsPrincipal auth, StorageConnections conns,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        var repo = conns.DbContext;
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_mediaAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, true, token);
            if (authorized.IsLeft)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            var result = await DoDeleteMediumAsync(slug, permission.IsPublic, uid, permission.CToken, conns,
                token);
            return result.Match(
                failure => BulkResults.FromFailure(index, item.Id, failure),
                () => BulkResults.Success(index, item.Id));
        });
    }

    private async Task<BulkResponse> BulkMediaListAsync(HttpContext http,
        BulkRequest<BulkItem<BulkMediaListInput?>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            var input = item.Input ?? new BulkMediaListInput();
            var date = input.BeforeOrAt is null
                ? DateTime.UtcNow
                : DateTime.Parse(input.BeforeOrAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var result = await DoGetAllAvailableMediaEntriesForUserAsync(auth, Math.Max(1, input.Limit), date,
                repo, token, input.Xtags?.ToList() ?? [], input.User);
            return result.Match(
                listing => BulkResults.Success(index, item.Id, StatusCodes.Status200OK, listing),
                failure => BulkResults.FromFailure(index, item.Id, failure));
        });
    }

    private async Task<BulkResponse> BulkMediaRenameAsync(HttpContext http,
        BulkRequest<BulkItem<IManageCommand.Rename>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            if (item.Input is null)
                return BulkResults.Invalid(index, item.Id, "input is required");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_mediaAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, true, token);
            if (authorized.IsLeft)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            var result = await DoSubmitRenameForNameAsync(slug, uid, item.Input, permission.CToken, repo, token);
            return result.Match(
                newSlug => BulkResults.Success(index, item.Id, StatusCodes.Status200OK, new { slug = newSlug }),
                failure => BulkResults.FromFailure(index, item.Id, failure));
        });
    }

    private async Task<BulkResponse> BulkMediaTagsAsync(HttpContext http,
        BulkRequest<BulkItem<IManageCommand.SetTags>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            if (item.Input is null)
                return BulkResults.Invalid(index, item.Id, "input is required");
            if (item.Input.Tags.Visibility == IManageCommand.PostVisibility.Public)
                return BulkResults.Invalid(index, item.Id, "media visibility cannot be public");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_mediaAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, true, token);
            if (authorized.IsLeft)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            var result = await DoSubmitChangeTagsForNameAsync(slug, uid, item.Input, permission.CToken, repo,
                token);
            return result.Match(
                failure => BulkResults.FromFailure(index, item.Id, failure),
                () => BulkResults.Success(index, item.Id));
        });
    }

    private async Task<BulkResponse> BulkMediaChangeAuthorAsync(HttpContext http,
        BulkRequest<BulkItem<IManageCommand.SetAuthor>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        var uid = auth.RequireUid();
        return await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id, async (index, item) =>
        {
            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                return BulkResults.Invalid(index, item.Id, "target.slug is required");
            if (item.Input is null)
                return BulkResults.Invalid(index, item.Id, "input is required");
            var authorized = await BulkContentAuthorization.AuthorizeAsync(_mediaAccessLogger(), _cache, repo,
                FilterConfigurationExtensions.ContentAccessFilterConfig, slug, auth, true, true, token);
            if (authorized.IsLeft)
                return BulkResults.FromFailure(index, item.Id,
                    authorized.Match(_ => Failure.NotFound, f => f));
            var permission = authorized.Match(p => p, _ => throw new InvalidOperationException());
            var result = await DoSubmitSetAuthorForNameAsync(slug, uid, permission.IsPublic, item.Input,
                permission.CToken, repo, token);
            return result.Match(
                _ => BulkResults.Success(index, item.Id),
                failure => BulkResults.FromFailure(index, item.Id, failure));
        });
    }
}

internal sealed record BulkMediaPart(string ContentId, string ContentType, Stream Stream);

internal sealed class BulkMediaFetchMultipartResult(BulkResponse envelope, IReadOnlyList<BulkMediaPart> parts)
    : IResult
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        const string boundary = "bulk-result";
        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        httpContext.Response.ContentType = $"multipart/mixed; boundary={boundary}";
        try
        {
            await httpContext.Response.WriteAsync(
                $"--{boundary}\r\nContent-Type: application/json\r\n\r\n", httpContext.RequestAborted);
            await JsonSerializer.SerializeAsync(httpContext.Response.Body, envelope, JsonOptions,
                httpContext.RequestAborted);
            await httpContext.Response.WriteAsync("\r\n", httpContext.RequestAborted);
            foreach (var part in parts)
            {
                await httpContext.Response.WriteAsync(
                    $"--{boundary}\r\nContent-Type: {part.ContentType}\r\nContent-ID: <{part.ContentId}>\r\n\r\n",
                    httpContext.RequestAborted);
                await part.Stream.CopyToAsync(httpContext.Response.Body, httpContext.RequestAborted);
                await httpContext.Response.WriteAsync("\r\n", httpContext.RequestAborted);
            }

            await httpContext.Response.WriteAsync($"--{boundary}--\r\n", httpContext.RequestAborted);
        }
        finally
        {
            foreach (var part in parts)
                await part.Stream.DisposeAsync();
        }
    }
}
