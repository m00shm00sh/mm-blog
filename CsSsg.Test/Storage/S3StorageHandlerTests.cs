using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.Storage;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Storage;

public class S3StorageHandlerTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task FetchBlob_MapsMissingAndFailedRequests()
    {
        await using var db = fixture.CreateContext();
        var conns = new StorageConnections(db);
        var token = TestContext.Current.CancellationToken;
        var label = UniqueLabel();
        var client = new FakeS3Client();
        using var handler = Handler(label, client);
        var uri = $"s3:{label}:{Guid.CreateVersion7():D}";

        client.GetObject = _ => throw S3Error(HttpStatusCode.NotFound);
        Assert.Equal(Failure.NotFound, Assert.IsType<Failure>(
            (await handler.FetchBlobByIdAsync(conns, uri, token)).Case));

        client.GetObject = _ => throw S3Error(HttpStatusCode.InternalServerError, "NoSuchKey");
        Assert.Equal(Failure.NotFound, Assert.IsType<Failure>(
            (await handler.FetchBlobByIdAsync(conns, uri, token)).Case));

        client.GetObject = _ => throw S3Error(HttpStatusCode.InternalServerError);
        Assert.Equal(Failure.NoHandler, Assert.IsType<Failure>(
            (await handler.FetchBlobByIdAsync(conns, uri, token)).Case));

        await Assert.ThrowsAsync<ArgumentException>(
            () => handler.FetchBlobByIdAsync(conns, "invalid-uri", token));
    }

    [Fact]
    public async Task FetchBlob_ObjectStreamDelegatesAndDisposesResponseStream()
    {
        await using var db = fixture.CreateContext();
        var conns = new StorageConnections(db);
        var token = TestContext.Current.CancellationToken;
        var label = UniqueLabel();
        var data = new byte[] { 1, 2, 3, 4 };
        var inner = new TrackingStream(data);
        var client = new FakeS3Client
        {
            GetObject = _ => Task.FromResult(new GetObjectResponse { ResponseStream = inner })
        };
        using var handler = Handler(label, client);

        var fetched = await handler.FetchBlobByIdAsync(conns,
            $"s3:{label}:{Guid.CreateVersion7():D}", token);
        var stream = Assert.IsAssignableFrom<Stream>(fetched.Case);

        Assert.True(stream.CanRead);
        Assert.True(stream.CanSeek);
        Assert.False(stream.CanWrite);
        Assert.Equal(data.Length, stream.Length);
        stream.Position = 1;
        Assert.Equal(1, stream.Position);

        Span<byte> span = stackalloc byte[2];
        Assert.Equal(2, stream.Read(span));
        Assert.Equal(data[1..3], span.ToArray());

        stream.Position = 0;
        var buffer = new byte[4];
        Assert.Equal(2, stream.Read(buffer, 0, 2));
        Assert.Equal(data[..2], buffer[..2]);

        stream.Position = 0;
        Assert.Equal(2, await stream.ReadAsync(buffer, 0, 2, token));
        Assert.Equal(data[..2], buffer[..2]);

        stream.Position = 0;
        var memory = new byte[3].AsMemory();
        Assert.Equal(3, await stream.ReadAsync(memory, token));
        Assert.Equal(data[..3], memory.ToArray());

        Assert.Equal(0, stream.Seek(0, SeekOrigin.Begin));
        stream.Flush();
        Assert.Throws<NotSupportedException>(() => stream.SetLength(1));
        Assert.Throws<NotSupportedException>(() => stream.Write([1], 0, 1));
        await Assert.ThrowsAsync<NotSupportedException>(
            () => stream.WriteAsync([1], 0, 1, token));
        await Assert.ThrowsAsync<NotSupportedException>(
            () => stream.WriteAsync(new byte[1].AsMemory(), token).AsTask());

        await stream.DisposeAsync();
        Assert.True(inner.DisposedAsync);

        var syncInner = new TrackingStream(data);
        client.GetObject = _ => Task.FromResult(new GetObjectResponse { ResponseStream = syncInner });
        var syncFetched = await handler.FetchBlobByIdAsync(conns,
            $"s3:{label}:{Guid.CreateVersion7():D}", token);
        var syncStream = Assert.IsAssignableFrom<Stream>(syncFetched.Case);
        syncStream.Dispose();
        Assert.True(syncInner.Disposed);
    }

    [Fact]
    public async Task DeleteBlobs_MapsMissingAndFailedHeadAndDeleteRequests()
    {
        await using var db = fixture.CreateContext();
        var conns = new StorageConnections(db);
        var token = TestContext.Current.CancellationToken;
        var label = UniqueLabel();
        var client = new FakeS3Client();
        using var handler = Handler(label, client);
        var uri = $"s3:{label}:{Guid.CreateVersion7():D}";

        await Assert.ThrowsAsync<ArgumentException>(
            () => handler.DeleteBlobsAsync(conns, ["invalid-uri"], token));

        var unknown = Assert.Single(await handler.DeleteBlobsAsync(conns,
            [$"s3:missing-{label}:{Guid.CreateVersion7():D}"], token));
        Assert.Equal(Failure.NoHandler, unknown.Item2);

        client.GetObjectMetadata = _ => throw S3Error(HttpStatusCode.NotFound);
        var missingHead = Assert.Single(await handler.DeleteBlobsAsync(conns, [uri], token));
        Assert.Equal(Failure.NotFound, missingHead.Item2);

        client.GetObjectMetadata = _ => throw S3Error(HttpStatusCode.InternalServerError);
        var failedHead = Assert.Single(await handler.DeleteBlobsAsync(conns, [uri], token));
        Assert.Equal(Failure.NoHandler, failedHead.Item2);

        client.GetObjectMetadata = _ => Task.FromResult(new GetObjectMetadataResponse());
        client.DeleteObject = _ => throw S3Error(HttpStatusCode.NotFound);
        var missingDelete = Assert.Single(await handler.DeleteBlobsAsync(conns, [uri], token));
        Assert.Equal(Failure.NotFound, missingDelete.Item2);

        client.DeleteObject = _ => throw S3Error(HttpStatusCode.InternalServerError);
        var failedDelete = Assert.Single(await handler.DeleteBlobsAsync(conns, [uri], token));
        Assert.Equal(Failure.NoHandler, failedDelete.Item2);

        DeleteObjectRequest? deleted = null;
        client.DeleteObject = request =>
        {
            deleted = request;
            return Task.FromResult(new DeleteObjectResponse());
        };
        var success = Assert.Single(await handler.DeleteBlobsAsync(conns, [uri], token));
        Assert.Equal(default, success.Item2);
        Assert.NotNull(deleted);
        Assert.Equal("bucket", deleted.BucketName);
    }

    [Fact]
    public async Task InsertBlob_MapsHeadAndConditionalPutFailuresAndSendsConflictGuard()
    {
        await using var db = fixture.CreateContext();
        var conns = new StorageConnections(db);
        var token = TestContext.Current.CancellationToken;
        var label = UniqueLabel();
        var client = new FakeS3Client();
        using var handler = Handler(label, client, prefix: "assets");

        client.GetObjectMetadata = _ => throw S3Error(HttpStatusCode.InternalServerError);
        var headFailure = await handler.InsertBlobAsync(conns,
            new BlobStoreRequest(2, "a/a", label), Guid.CreateVersion7(), new MemoryStream([1, 2]), token);
        Assert.Equal(Failure.NoHandler, Assert.IsType<Failure>(headFailure.Case));

        client.GetObjectMetadata = _ => throw S3Error(HttpStatusCode.NotFound);
        client.PutObject = _ => throw S3Error(HttpStatusCode.BadRequest, "PreconditionFailed");
        var conflictCode = await handler.InsertBlobAsync(conns,
            new BlobStoreRequest(2, "a/a", label), Guid.CreateVersion7(), new MemoryStream([1, 2]), token);
        Assert.Equal(Failure.Conflict, Assert.IsType<Failure>(conflictCode.Case));

        client.PutObject = _ => throw S3Error(HttpStatusCode.PreconditionFailed);
        var conflictStatus = await handler.InsertBlobAsync(conns,
            new BlobStoreRequest(2, "a/a", label), Guid.CreateVersion7(), new MemoryStream([1, 2]), token);
        Assert.Equal(Failure.Conflict, Assert.IsType<Failure>(conflictStatus.Case));

        client.PutObject = _ => throw S3Error(HttpStatusCode.InternalServerError);
        var putFailure = await handler.InsertBlobAsync(conns,
            new BlobStoreRequest(2, "a/a", label), Guid.CreateVersion7(), new MemoryStream([1, 2]), token);
        Assert.Equal(Failure.NoHandler, Assert.IsType<Failure>(putFailure.Case));

        var saveName = Guid.CreateVersion7();
        PutObjectRequest? put = null;
        client.PutObject = request =>
        {
            put = request;
            return Task.FromResult(new PutObjectResponse());
        };
        var saved = await handler.InsertBlobAsync(conns,
            new BlobStoreRequest(2, "a/a", label), saveName, new MemoryStream([1, 2]), token);
        Assert.Equal($"s3:{label}:{saveName:D}", Assert.IsType<string>(saved.Case));
        Assert.NotNull(put);
        Assert.Equal("bucket", put.BucketName);
        Assert.Equal($"assets/{saveName:D}", put.Key);
        Assert.Equal("*", put.IfNoneMatch);
        Assert.False(put.UseChunkEncoding);
    }

    [Fact]
    public async Task ListBlobs_PaginatesFiltersMalformedAndExpiredObjectsAndHandlesErrors()
    {
        await using var db = fixture.CreateContext();
        var conns = new StorageConnections(db);
        var token = TestContext.Current.CancellationToken;
        var label = UniqueLabel();
        var client = new FakeS3Client();
        using var handler = Handler(label, client, prefix: "assets");

        var included = Guid.CreateVersion7();
        var cutoffNew = Guid.CreateVersion7();
        var secondPage = Guid.CreateVersion7();
        var wrongPrefix = Guid.CreateVersion7();
        var old = DateTime.UtcNow.AddHours(-2);
        var recent = DateTime.UtcNow.AddMinutes(-5);
        var cutoff = DateTime.UtcNow.AddHours(-1);
        ListObjectsV2Request? firstRequest = null;
        ListObjectsV2Request? secondRequest = null;
        client.ListObjectsV2 = request =>
        {
            if (request.ContinuationToken is null)
            {
                firstRequest = request;
                return Task.FromResult(new ListObjectsV2Response
                {
                    IsTruncated = true,
                    NextContinuationToken = "next",
                    S3Objects =
                    [
                        new S3Object { Key = $"assets/{included:D}", LastModified = old },
                        new S3Object { Key = $"assets/{cutoffNew:D}", LastModified = recent },
                        new S3Object { Key = "assets/not-a-guid", LastModified = old },
                        new S3Object { Key = $"other/{wrongPrefix:D}", LastModified = old }
                    ]
                });
            }

            secondRequest = request;
            return Task.FromResult(new ListObjectsV2Response
            {
                IsTruncated = false,
                S3Objects = [new S3Object { Key = $"assets/{secondPage:D}", LastModified = old }]
            });
        };

        var listed = new List<string>();
        await foreach (var location in handler.ListBlobsAsync(conns, cutoff, token))
            listed.Add(location);

        Assert.Equal([$"s3:{label}:{included:D}", $"s3:{label}:{secondPage:D}"], listed);
        Assert.NotNull(firstRequest);
        Assert.Null(firstRequest.ContinuationToken);
        Assert.Equal("bucket", firstRequest.BucketName);
        Assert.Equal("assets/", firstRequest.Prefix);
        Assert.NotNull(secondRequest);
        Assert.Equal("next", secondRequest.ContinuationToken);

        client.ListObjectsV2 = _ => throw S3Error(HttpStatusCode.InternalServerError);
        var failed = new List<string>();
        await foreach (var location in handler.ListBlobsAsync(conns, null, token))
            failed.Add(location);
        Assert.Empty(failed);
    }

    [Fact]
    public async Task LocationsAndLabels_ValidateUriAndConfiguredRouting()
    {
        await using var db = fixture.CreateContext();
        var conns = new StorageConnections(db);
        var token = TestContext.Current.CancellationToken;
        var label = UniqueLabel();
        var client = new FakeS3Client();
        using var handler = Handler(label, client);

        var id = Guid.CreateVersion7();
        Assert.True(handler.CanHandleUri($"s3:{label}:{id:D}"));
        Assert.True(handler.CanHandleUri($"s3:{id:D}"));
        Assert.False(handler.CanHandleUri($"other:{label}:{id:D}"));
        Assert.False(handler.CanHandleUri("s3:not-a-guid"));
        Assert.True(handler.CanStore(new BlobStoreRequest(0, "a/a", label)));
        Assert.False(handler.CanStore(new BlobStoreRequest(0, "a/a", $"missing-{label}")));
        Assert.Null(await handler.GetBlobLocationAsync(conns, id,
            new BlobStoreRequest(0, "a/a", $"missing-{label}"), token));

        var location = await handler.GetBlobLocationAsync(conns, id,
            new BlobStoreRequest(0, "a/a", label), token);
        Assert.Equal($"s3:{label}:{id:D}", location);
    }

    private static string UniqueLabel() => $"test-{Guid.NewGuid():N}";

    private static S3StorageHandler Handler(string label, FakeS3Client client, string? prefix = null)
        => new(Options.Create(new S3StorageOptions
        {
            Label = label,
            DefaultInstance = label,
            Bucket = "bucket",
            Region = "us-east-1",
            AccessKey = "access",
            SecretKey = "secret",
            Prefix = prefix
        }), NullLogger<S3StorageHandler>.Instance, client);

    private static AmazonS3Exception S3Error(HttpStatusCode statusCode, string? errorCode = null)
        => new("simulated S3 failure", ErrorType.Sender, errorCode ?? "", "request-id", statusCode);

    private sealed class FakeS3Client() : AmazonS3Client(
        new AnonymousAWSCredentials(),
        new AmazonS3Config { RegionEndpoint = RegionEndpoint.USEast1 })
    {
        public Func<GetObjectRequest, Task<GetObjectResponse>>? GetObject { get; set; }

        public Func<GetObjectMetadataRequest, Task<GetObjectMetadataResponse>>? GetObjectMetadata { get; set; }

        public Func<PutObjectRequest, Task<PutObjectResponse>>? PutObject { get; set; }

        public Func<DeleteObjectRequest, Task<DeleteObjectResponse>>? DeleteObject { get; set; }

        public Func<ListObjectsV2Request, Task<ListObjectsV2Response>>? ListObjectsV2 { get; set; }

        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request,
            CancellationToken cancellationToken = default)
            => GetObject?.Invoke(request) ?? throw new InvalidOperationException("unexpected GetObject call");

        public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(GetObjectMetadataRequest request,
            CancellationToken cancellationToken = default)
            => GetObjectMetadata?.Invoke(request)
               ?? throw new InvalidOperationException("unexpected GetObjectMetadata call");

        public override Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request,
            CancellationToken cancellationToken = default)
            => PutObject?.Invoke(request) ?? throw new InvalidOperationException("unexpected PutObject call");

        public override Task<DeleteObjectResponse> DeleteObjectAsync(DeleteObjectRequest request,
            CancellationToken cancellationToken = default)
            => DeleteObject?.Invoke(request) ?? throw new InvalidOperationException("unexpected DeleteObject call");

        public override Task<ListObjectsV2Response> ListObjectsV2Async(ListObjectsV2Request request,
            CancellationToken cancellationToken = default)
            => ListObjectsV2?.Invoke(request) ?? throw new InvalidOperationException("unexpected ListObjectsV2 call");
    }

    private sealed class TrackingStream(byte[] data) : MemoryStream(data)
    {
        public bool Disposed { get; private set; }
        public bool DisposedAsync { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Disposed = true;
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            DisposedAsync = true;
            await base.DisposeAsync();
        }
    }
}
