using LanguageExt;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Storage;

/// <summary>
/// Shared mechanics for handling content blobs across media and static assets.
/// </summary>
internal static class ContentAssetOperations
{
    internal sealed class PreparedUpload(Stream stream, long length, bool ownsStream) : IAsyncDisposable
    {
        internal Stream Stream { get; } = stream;
        internal long Length { get; } = length;

        public ValueTask DisposeAsync() => ownsStream ? Stream.DisposeAsync() : ValueTask.CompletedTask;
    }

    internal static async Task<Either<Failure, PreparedUpload>> PrepareUploadAsync(Stream data, long sizeLimit,
        CancellationToken token)
    {
        var original = data;
        var prepared = data;
        if (await data.BufferIfNotSeekableAsync(sizeLimit, token) is { } buffered)
            prepared = buffered;
        else
            return Failure.TooLong;

        if (prepared.Length > sizeLimit)
        {
            if (!ReferenceEquals(prepared, original))
                await prepared.DisposeAsync();
            return Failure.TooLong;
        }
        return new PreparedUpload(prepared, prepared.Length, !ReferenceEquals(prepared, original));
    }

    internal static Task<Either<Failure, string>> SaveBlobAsync(Resolver resolver, StorageConnections conns,
        string? instanceLabel, ContentBlob contents, Stream data, CancellationToken token)
        => resolver.SaveBlobAsync(conns,
            new BlobStoreRequest(data.Length, contents.ContentType, instanceLabel), data, token);

    internal static async Task CompensateDeleteBlobAsync(Resolver resolver, StorageConnections conns,
        string location, Action<string, Failure>? logFailure, CancellationToken token)
    {
        var results = (await resolver.DeleteBlobsAsync(conns, [location], token)).ToList();
        if (results.Count != 1)
            throw new InvalidOperationException(
                $"unexpected: we had one blob to delete but {results.Count} were returned");
        var (_, failure) = results[0];
        if (failure != default)
            logFailure?.Invoke(location, failure);
        await conns.DbContext.RemoveCompletedInflightBlobsAsync(results, token);
    }

    internal static async Task<IReadOnlyList<(string Location, Failure Failure)>> DeleteBlobsAndRetireAsync(
        Resolver resolver, StorageConnections conns, IEnumerable<string> locations, CancellationToken token)
    {
        var results = (await resolver.DeleteBlobsAsync(conns, locations, token)).ToList();
        await conns.DbContext.RemoveCompletedInflightBlobsAsync(results, token);
        return results;
    }

    internal static async Task<Either<Failure, (ContentBlob Blob, Stream Stream)>> FetchBlobAsync(
        Resolver resolver, StorageConnections conns, ContentBlob blob, CancellationToken token)
        => (await resolver.FetchBlobAsync(conns, blob.ContentLocation, token)).Map(stream => (blob, stream));

    internal static FileStreamHttpResult StreamBlob(HttpContext ctx, ContentBlob blob, Stream stream)
    {
        ctx.Response.RegisterForDispose(stream);
        var file = TypedResults.Stream(stream, contentType: blob.ContentType, lastModified: blob.LastModified);
        if (file.LastModified is { } lastModified)
            ctx.SetModifiedSinceValue(lastModified.UtcDateTime);
        return file;
    }
}
