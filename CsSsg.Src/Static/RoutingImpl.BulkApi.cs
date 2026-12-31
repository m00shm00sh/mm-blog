using System.Globalization;
using System.Security.Claims;
using System.Text.Json;

using CsSsg.Src.Auth;
using CsSsg.Src.Bulk;
using CsSsg.Src.Db;
using CsSsg.Src.Post;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Storage;

namespace CsSsg.Src.Static;

internal sealed partial class RoutingImpl
{
    private static readonly JsonSerializerOptions StaticBulkJsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true
        };

    private void AddStaticBulkRoutes(RouteGroupBuilder apiGroup)
    {
        foreach (var (action, handler) in new (string, Delegate)[]
                 {
                     ("upsert", BulkStaticUpsertAsync),
                     ("update", BulkStaticUpdateAsync)
                 })
        {
            apiGroup.MapPost($"/bulk/static/{action}", handler)
                .UseApiKeyAuthentication()
                .AddBulkApiMetadata($"POST /api/v1/bulk/static/{action}", RateLimitBuckets.StaticUploads, 10, 300, 60)
                .Produces<BulkResponse>()
                .Produces(StatusCodes.Status400BadRequest)
                .Produces(StatusCodes.Status401Unauthorized)
                .Produces(StatusCodes.Status403Forbidden)
                .Produces(StatusCodes.Status413PayloadTooLarge)
                .Produces(StatusCodes.Status429TooManyRequests);
        }

        apiGroup.MapPost("/bulk/static/fetch", BulkStaticFetchAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/static/fetch", RateLimitBuckets.ViewStaticObjects, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/static/list", BulkStaticListAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/static/list", RateLimitBuckets.ViewStatic, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/static/rename", BulkStaticRenameAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/static/rename", RateLimitBuckets.StaticWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);

        apiGroup.MapPost("/bulk/static/delete", BulkStaticDeleteAsync)
            .UseApiKeyAuthentication()
            .AddBulkApi("POST /api/v1/bulk/static/delete", RateLimitBuckets.StaticWrites, 10, 300, 60)
            .Produces<BulkResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests);
    }

    private static async Task<(BulkRequest<BulkStaticManifestItem>? Manifest, IFormCollection? Form, IResult? Error)>
        _readStaticUploadAsync(HttpContext http, CancellationToken token)
    {
        if (!http.Request.HasFormContentType)
            return (null, null, Results.StatusCode(StatusCodes.Status415UnsupportedMediaType));
        IFormCollection form;
        try
        {
            form = await http.Request.ReadFormAsync(token);
        }
        catch (InvalidDataException)
        {
            return (null, null, Results.BadRequest(new
            {
                error = "invalid_envelope",
                detail = "invalid multipart form"
            }));
        }
        if (!form.TryGetValue("manifest", out var manifestValues)
            || string.IsNullOrWhiteSpace(manifestValues.ToString()))
            return (null, null, Results.BadRequest(new
            {
                error = "invalid_envelope",
                detail = "manifest is required"
            }));
        BulkRequest<BulkStaticManifestItem>? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BulkRequest<BulkStaticManifestItem>>(
                manifestValues.ToString(), StaticBulkJsonOptions);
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
        if (items.Any(item =>
                string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Target?.Slug)))
            return (null, null, Results.BadRequest(new
            {
                error = "invalid_envelope",
                detail = "static upload items require an id matching their file part and target.slug"
            }));
        var ids = items.Select(item => item.Id!).ToHashSet(StringComparer.Ordinal);
        var files = form.Files;
        if (files.Count != ids.Count
            || files.Any(file => !ids.Contains(file.Name))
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

    private static async Task<IResult> _runStaticUploadAsync(HttpContext http,
        BulkRequest<BulkStaticManifestItem> manifest, IFormCollection form,
        BulkAdmissionService admissionService, Func<int, BulkStaticManifestItem, IFormFile, Task<BulkResultEntry>> execute)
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

    private async Task<IResult> BulkStaticUpsertAsync(HttpContext http, ClaimsPrincipal auth,
        StorageConnections conns, BulkAdmissionService admissionService, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var (manifest, form, error) = await _readStaticUploadAsync(http, token);
        if (error is not null)
            return error;
        return await _runStaticUploadAsync(http, manifest!, form!, admissionService,
            async (index, item, file) =>
            {
                await using var stream = file.OpenReadStream();
                var contentType = string.IsNullOrWhiteSpace(file.ContentType)
                    ? "application/octet-stream"
                    : file.ContentType;
                var result = await DoSubmitStaticUpsertAsync(item.Target!.Slug!,
                    new ContentBlob(contentType, ":inline:", -1), stream, auth, conns, token, file.Length);
                return result.Match(
                    upload => BulkResults.Success(index, item.Id, upload.Created
                        ? StatusCodes.Status201Created
                        : StatusCodes.Status200OK, upload),
                    failure => BulkResults.FromFailure(index, item.Id, failure));
            });
    }

    private async Task<IResult> BulkStaticUpdateAsync(HttpContext http, ClaimsPrincipal auth,
        StorageConnections conns, BulkAdmissionService admissionService, CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var (manifest, form, error) = await _readStaticUploadAsync(http, token);
        if (error is not null)
            return error;
        return await _runStaticUploadAsync(http, manifest!, form!, admissionService,
            async (index, item, file) =>
            {
                var slug = item.Target!.Slug!;
                var metadata = await conns.DbContext.GetMetadataForStaticAsync(slug, token);
                if (metadata is null)
                    return BulkResults.FromFailure(index, item.Id, Failure.NotFound);
                await using var stream = file.OpenReadStream();
                var contentType = string.IsNullOrWhiteSpace(file.ContentType)
                    ? "application/octet-stream"
                    : file.ContentType;
                var result = await DoSubmitStaticEditForNameAsync(slug, auth,
                    new ContentBlob(contentType, ":inline:", -1), stream, metadata.Value.Item2, conns,
                    token, file.Length);
                return result.Match(
                    failure => BulkResults.FromFailure(index, item.Id, failure),
                    () => BulkResults.Success(index, item.Id));
            });
    }

    private async Task<IResult> BulkStaticFetchAsync(HttpContext http,
        BulkRequest<BulkItem<BulkStaticFetchInput?>> request, ClaimsPrincipal auth, StorageConnections conns,
        CancellationToken token)
    {
        var includeAnyContent = request.Items!.Any(item => item.Input?.IncludeContent ?? true);
        var accept = http.Request.Headers.Accept.ToString();
        switch (includeAnyContent)
        {
            case true when accept.Contains("application/json", StringComparison.OrdinalIgnoreCase)
                           && !accept.Contains("*/*", StringComparison.Ordinal):
                return Results.StatusCode(StatusCodes.Status406NotAcceptable);
        }

        if (!includeAnyContent)
        {
            var metadataResponse = await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id,
                async (index, item) => await _fetchStaticMetadataAsync(index, item, conns, token));
            return Results.Ok(metadataResponse);
        }

        var lease = BulkRateLimitContext.Require(http);
        var results = new List<BulkResultEntry>();
        var parts = new List<BulkMultipartPart>();
        for (var index = 0; index < request.Items!.Count; index++)
        {
            var item = request.Items[index];
            if (!lease.TryConsume())
            {
                results.Add(BulkResults.RateLimited(index, item.Id, lease.RetryAfter));
                continue;
            }

            var (includeContent, includeRevisions) = item.Input ?? new BulkStaticFetchInput();
            if (!includeContent)
            {
                results.Add(await _fetchStaticMetadataAsync(index, item, conns, token));
                continue;
            }

            if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
            {
                results.Add(BulkResults.Invalid(index, item.Id, "target.slug is required"));
                continue;
            }

            var metadata = await conns.DbContext.GetMetadataForStaticAsync(slug, token,
                expandRevisions: includeRevisions);
            if (metadata is null)
            {
                results.Add(BulkResults.FromFailure(index, item.Id, Failure.NotFound));
                continue;
            }

            var revision = item.Target?.Revision ?? 0;
            var fetched = await DoGetStaticForNameAsync(slug, conns, token, revision);
            if (fetched.IsLeft)
            {
                results.Add(BulkResults.FromFailure(index, item.Id,
                    fetched.Match(_ => Failure.NotFound, f => f)));
                continue;
            }

            var (obj, stream) = fetched.Match(v => v, _ => throw new InvalidOperationException());
            http.Response.RegisterForDispose(stream);
            object? revisions = includeRevisions ? metadata.Value.Item1.Revisions : null;
            results.Add(BulkResults.Success(index, item.Id, StatusCodes.Status200OK, new
            {
                content_type = obj.ContentType,
                size = obj.Size,
                last_modified = obj.LastModified,
                revisions
            }));
            parts.Add(new BulkMultipartPart(item.Id ?? index.ToString(CultureInfo.InvariantCulture),
                obj.ContentType, stream));
        }

        var envelope = BulkResults.Envelope(results);
        return new BulkMultipartResult(envelope, parts);
    }

    private static async Task<BulkResultEntry> _fetchStaticMetadataAsync(int index,
        BulkItem<BulkStaticFetchInput?> item, StorageConnections conns, CancellationToken token)
    {
        if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
            return BulkResults.Invalid(index, item.Id, "target.slug is required");
        var meta = await conns.DbContext.GetMetadataForStaticAsync(slug, token,
            expandRevisions: item.Input?.IncludeRevisions ?? false);
        return meta is null
            ? BulkResults.FromFailure(index, item.Id, Failure.NotFound)
            : BulkResults.Success(index, item.Id, StatusCodes.Status200OK, meta.Value.Item1);
    }

    private static async Task<IResult> BulkStaticListAsync(HttpContext http,
        BulkRequest<BulkItem<BulkStaticListInput?>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var response = await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id,
            async (index, item) =>
            {
                var input = item.Input ?? new BulkStaticListInput();
                DateTimeOffset date;
                if (input.BeforeOrAt is null)
                {
                    date = DateTimeOffset.UtcNow.AddYears(1);
                }
                else if (!DateTimeOffset.TryParse(input.BeforeOrAt, CultureInfo.InvariantCulture,
                             DateTimeStyles.RoundtripKind, out date))
                {
                    return BulkResults.Invalid(index, item.Id, "invalid before_or_at");
                }

                var listing = await repo.GetAllStaticEntriesAsync(date, Math.Max(1, input.Limit), token);
                return BulkResults.Success(index, item.Id, StatusCodes.Status200OK, listing);
            });
        return Results.Ok(response);
    }

    private async Task<IResult> BulkStaticRenameAsync(HttpContext http,
        BulkRequest<BulkItem<IManageCommand.Rename>> request, ClaimsPrincipal auth, AppDbContext repo,
        CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var uid = auth.RequireUid();
        var response = await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id,
            async (index, item) =>
            {
                if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                    return BulkResults.Invalid(index, item.Id, "target.slug is required");
                if (item.Input is null)
                    return BulkResults.Invalid(index, item.Id, "input is required");
                var result = await DoSubmitStaticRenameAsync(slug, uid, item.Input.RenameTo, repo, token);
                return result.Match(
                    newSlug => BulkResults.Success(index, item.Id, StatusCodes.Status200OK, new { slug = newSlug }),
                    failure => BulkResults.FromFailure(index, item.Id, failure));
            });
        return Results.Ok(response);
    }

    private async Task<IResult> BulkStaticDeleteAsync(HttpContext http,
        BulkRequest<BulkItem<JsonElement?>> request, ClaimsPrincipal auth, StorageConnections conns,
        CancellationToken token)
    {
        if (!HasAdmin(auth))
            return Results.Forbid();
        var response = await BulkApiExecutor.RunAsync(http, request.Items!, item => item.Id,
            async (index, item) =>
            {
                if (BulkJsonHelpers.RequireSlug(item.Target) is not { } slug)
                    return BulkResults.Invalid(index, item.Id, "target.slug is required");
                var metadata = await conns.DbContext.GetMetadataForStaticAsync(slug, token);
                if (metadata is null)
                    return BulkResults.FromFailure(index, item.Id, Failure.NotFound);
                var result = await DoDeleteStaticAsync(slug, metadata.Value.Item2, conns, token);
                return result.Match(
                    failure => BulkResults.FromFailure(index, item.Id, failure),
                    () => BulkResults.Success(index, item.Id));
            });
        return Results.Ok(response);
    }
}
