using System.Net;
using System.Runtime.CompilerServices;

using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using E = LanguageExt;
using Microsoft.Extensions.Options;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Storage;

/// <summary>
/// Stores media blobs in one or more named S3-compatible object stores (AWS S3, Garage, MinIO, R2, ...).
/// </summary>
/// <remarks>
/// Stored locations encode the instance label and blob UUID: <c>s3:&lt;label&gt;:&lt;uuid&gt;</c>.
/// The durable locator is stored in the <c>s3_labels</c> table and resolved by label: either (region, bucket)
/// for standard AWS S3 or (service URL, bucket) for Garage/testing mocks and other S3-compatible endpoints.
/// Path-style addressing is derived from whether a service URL is present; credentials remain
/// configuration/secrets-only keyed by label. Legacy <c>s3:&lt;uuid&gt;</c> locations resolve through
/// the default label.
/// </remarks>
internal sealed class S3StorageHandler : IRequestAwareStorageHandler, IDisposable
{
    internal const string Prefix = "s3";

    private readonly Dictionary<string, S3StorageOptions.ResolvedInstance> _configured;
    private readonly string _defaultLabel;
    private readonly ILogger<S3StorageHandler> _logger;
    private readonly IAmazonS3? _providedClient;
    private readonly bool _ownsProvidedClient;
    private readonly Dictionary<ClientKey, ClientInstance> _clients = new();
    private readonly Lock _clientCreationLock = new();
    private bool _disposed;

    public S3StorageHandler(IOptions<S3StorageOptions> options, ILogger<S3StorageHandler> logger)
        : this(options.Value.Resolve(), logger, providedClient: null, ownsProvidedClient: false)
    {
    }

    /// <summary>
    /// Test seam that injects an S3 client so handler error mapping can be tested without an object store.
    /// </summary>
    internal S3StorageHandler(IOptions<S3StorageOptions> options, ILogger<S3StorageHandler> logger,
        IAmazonS3 providedClient)
        : this(options.Value.Resolve(), logger, providedClient, ownsProvidedClient: false)
    {
    }

    private S3StorageHandler(S3StorageOptions.ResolvedConfiguration resolved, ILogger<S3StorageHandler> logger,
        IAmazonS3? providedClient, bool ownsProvidedClient)
    {
        _configured = resolved.Instances.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        _defaultLabel = resolved.DefaultLabel;
        _logger = logger;
        _providedClient = providedClient;
        _ownsProvidedClient = ownsProvidedClient;
    }

    public string StorageName => "S3Storage";

    string IStorageHandler.Prefix => Prefix;

    private static bool TryParseUri(string uri, out string? label, out Guid id)
    {
        var tokens = uri.Split(':');
        switch (tokens.Length)
        {
            case 2 when string.Equals(tokens[0], Prefix, StringComparison.Ordinal)
                        && Guid.TryParse(tokens[1], out id):
                label = null;
                return true;
            case 3 when string.Equals(tokens[0], Prefix, StringComparison.Ordinal)
                        && Guid.TryParse(tokens[2], out id):
                label = tokens[1];
                return true;
            default:
                label = null;
                id = Guid.Empty;
                return false;
        }
    }

    private static string LocationFor(string label, Guid id)
        => $"{Prefix}:{label}:{id:D}";

    private bool TryResolveConfiguredLabel(string? requestedLabel, out string label)
    {
        label = string.IsNullOrWhiteSpace(requestedLabel) ? _defaultLabel : requestedLabel.Trim();
        return _configured.ContainsKey(label);
    }

    private static ResolvedEffective WithRow(S3StorageOptions.ResolvedInstance configured, S3Label row)
        => new(
            configured.Label,
            row.Region,
            row.Bucket,
            row.ServiceUrl,
            row.Prefix,
            // Credentials stay configuration/secrets-only; the immutable row supplies region or service URL + bucket.
            configured.AccessKey,
            configured.SecretKey,
            configured.SessionToken);

    private static ResolvedEffective FromRow(S3Label row)
        => new(row.Label, row.Region, row.Bucket, row.ServiceUrl, row.Prefix, null, null, null);

    private static ResolvedEffective FromConfigured(S3StorageOptions.ResolvedInstance configured)
        => new(configured.Label, configured.Region, configured.Bucket, configured.ServiceUrl,
            configured.Prefix, configured.AccessKey, configured.SecretKey, configured.SessionToken);

    private async Task<ResolvedEffective?> ResolveLabelAsync(AppDbContext db, string label,
        CancellationToken token)
    {
        var row = await db.FindS3LabelAsync(label, token);
        if (row is not null)
        {
            return _configured.TryGetValue(label, out var configured)
                ? WithRow(configured, row)
                : FromRow(row);
        }

        // Before the first push/sync of a configured label, fall back to its configured locator but never lose
        // the durable row once a save or worker sync has written it.
        return _configured.TryGetValue(label, out var fallback) ? FromConfigured(fallback) : null;
    }

    private static async Task InsertLabelRowIfMissingAsync(AppDbContext db,
        S3StorageOptions.ResolvedInstance configured, CancellationToken token)
    {
        await db.InsertS3LabelIfMissingAsync(new S3Label
        {
            Label = configured.Label,
            Region = configured.Region,
            Bucket = configured.Bucket,
            ServiceUrl = configured.ServiceUrl,
            Prefix = configured.Prefix
        }, token);
    }

    private static string ObjectKey(ResolvedEffective instance, Guid id)
    {
        var name = id.ToString("D");
        return instance.ObjectPrefix.Length == 0 ? name : $"{instance.ObjectPrefix}/{name}";
    }

    private static bool TryParseKey(ResolvedEffective instance, string? key, out Guid id)
    {
        if (string.IsNullOrEmpty(key))
        {
            id = Guid.Empty;
            return false;
        }
        var value = key;
        // ReSharper disable once InvertIf
        if (instance.ObjectPrefix.Length != 0)
        {
            var prefix = $"{instance.ObjectPrefix}/";
            if (!value.StartsWith(prefix, StringComparison.Ordinal))
            {
                id = Guid.Empty;
                return false;
            }
            value = value[prefix.Length..];
        }
        return Guid.TryParse(value, out id);
    }

    public bool CanHandleUri(string uri)
        => TryParseUri(uri, out _, out _);

    public bool CanStore(BlobStoreRequest request)
        => TryResolveConfiguredLabel(request.InstanceLabel, out _);

    public async Task<string?> GetBlobLocationAsync(StorageConnections conns, Guid saveName,
        BlobStoreRequest request, CancellationToken token)
    {
        if (!TryResolveConfiguredLabel(request.InstanceLabel, out var label))
            return null;
        await InsertLabelRowIfMissingAsync(conns.DbContext, _configured[label], token);
        return LocationFor(label, saveName);
    }

    public async Task<E.Either<Failure, Stream>> FetchBlobByIdAsync(StorageConnections conns, string uri,
        CancellationToken token)
    {
        if (!TryParseUri(uri, out var parsedLabel, out var id))
            throw new ArgumentException("uri has invalid format", nameof(uri));
        var resolved = await ResolveLabelAsync(conns.DbContext, parsedLabel ?? _defaultLabel, token);
        if (resolved is null)
            return Failure.NoHandler;
        return await FetchFromInstanceAsync(resolved, GetClient(resolved), uri, id, token);
    }

    private async Task<E.Either<Failure, Stream>> FetchFromInstanceAsync(ResolvedEffective instance,
        IAmazonS3 client, string uri, Guid id, CancellationToken token)
    {
        try
        {
            var response = await client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = instance.Bucket,
                Key = ObjectKey(instance, id)
            }, token);
            return new ObjectStream(response);
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            return Failure.NotFound;
        }
        catch (AmazonS3Exception ex)
        {
            LogS3Failure("fetch", uri, ex);
            return Failure.NoHandler;
        }
    }

    public async Task<E.Either<Failure, string>> InsertBlobAsync(StorageConnections conns, Guid saveName,
        Stream data, CancellationToken token)
        => await InsertBlobAsync(conns,
            new BlobStoreRequest(data.CanSeek ? data.Length : 0, "application/octet-stream"),
            saveName, data, token);

    public async Task<E.Either<Failure, string>> InsertBlobAsync(StorageConnections conns,
        BlobStoreRequest request, Guid saveName, Stream data, CancellationToken token)
    {
        if (!TryResolveConfiguredLabel(request.InstanceLabel, out var label))
            return Failure.NoHandler;
        var configured = _configured[label];
        await InsertLabelRowIfMissingAsync(conns.DbContext, configured, token);
        // The durable row is authoritative and immutable; configured credentials are combined with its locator.
        var instance = await ResolveLabelAsync(conns.DbContext, label, token) ?? FromConfigured(configured);
        var client = GetClient(instance);
        var key = ObjectKey(instance, saveName);

        // Check first for services that do not implement conditional PutObject; the IfNoneMatch below still
        // closes the race on AWS S3 and other compliant implementations.
        try
        {
            await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = instance.Bucket,
                Key = key
            }, token);
            return Failure.Conflict;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            // expected for a new save name
        }
        catch (AmazonS3Exception ex)
        {
            LogS3Failure("insert-head", LocationFor(label, saveName), ex);
            return Failure.NoHandler;
        }

        try
        {
            await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = instance.Bucket,
                Key = key,
                InputStream = data,
                AutoCloseStream = false,
                // Conditional write makes a duplicate save name a conflict instead of an overwrite.
                IfNoneMatch = "*",
                // Avoid aws-chunked request bodies; some S3-compatible services do not implement them and
                // seekable streams make a regular signed payload cheap.
                UseChunkEncoding = false
            }, token);
            return LocationFor(label, saveName);
        }
        catch (AmazonS3Exception ex) when (IsPreconditionFailed(ex))
        {
            return Failure.Conflict;
        }
        catch (AmazonS3Exception ex)
        {
            LogS3Failure("insert", LocationFor(label, saveName), ex);
            return Failure.NoHandler;
        }
    }

    public async Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns,
        IEnumerable<string> uris, CancellationToken token)
    {
        var results = new List<(string, Failure)>();
        foreach (var uri in uris)
        {
            if (!TryParseUri(uri, out var parsedLabel, out var id))
                throw new ArgumentException("one or more uris have invalid format", nameof(uris));
            var resolved = await ResolveLabelAsync(conns.DbContext, parsedLabel ?? _defaultLabel, token);
            if (resolved is null)
            {
                results.Add((uri, Failure.NoHandler));
                continue;
            }
            var client = GetClient(resolved);

            try
            {
                await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
                {
                    BucketName = resolved.Bucket,
                    Key = ObjectKey(resolved, id)
                }, token);
            }
            catch (AmazonS3Exception ex) when (IsNotFound(ex))
            {
                results.Add((uri, Failure.NotFound));
                continue;
            }
            catch (AmazonS3Exception ex)
            {
                LogS3Failure("delete-head", uri, ex);
                results.Add((uri, Failure.NoHandler));
                continue;
            }

            try
            {
                await client.DeleteObjectAsync(new DeleteObjectRequest
                {
                    BucketName = resolved.Bucket,
                    Key = ObjectKey(resolved, id)
                }, token);
                results.Add((uri, default));
            }
            catch (AmazonS3Exception ex) when (IsNotFound(ex))
            {
                results.Add((uri, Failure.NotFound));
            }
            catch (AmazonS3Exception ex)
            {
                LogS3Failure("delete", uri, ex);
                results.Add((uri, Failure.NoHandler));
            }
        }
        return results;
    }

    public async IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns, DateTime? createdBefore,
        [EnumeratorCancellation] CancellationToken token)
    {
        var instances = await ListResolvableInstancesAsync(conns.DbContext, token);
        foreach (var instance in instances)
        {
            var client = GetClient(instance);
            string? continuationToken = null;
            do
            {
                ListObjectsV2Response response;
                try
                {
                    response = await client.ListObjectsV2Async(new ListObjectsV2Request
                    {
                        BucketName = instance.Bucket,
                        Prefix = instance.ObjectPrefix.Length == 0 ? null : $"{instance.ObjectPrefix}/",
                        ContinuationToken = continuationToken
                    }, token);
                }
                catch (AmazonS3Exception ex)
                {
                    LogS3Failure("list", instance.Label, ex);
                    break;
                }

                foreach (var item in response.S3Objects ?? [])
                {
                    if (createdBefore is { } cutoff && item.LastModified >= cutoff)
                        continue;
                    if (!TryParseKey(instance, item.Key, out var id))
                        continue;
                    yield return LocationFor(instance.Label, id);
                }
                continuationToken = response.IsTruncated == true ? response.NextContinuationToken : null;
            } while (continuationToken is not null && !token.IsCancellationRequested);
        }
    }

    private async Task<IReadOnlyList<ResolvedEffective>> ListResolvableInstancesAsync(AppDbContext db,
        CancellationToken token)
    {
        var rows = (await db.ListS3LabelsAsync(token))
            .ToDictionary(row => row.Label, StringComparer.Ordinal);
        var result = new List<ResolvedEffective>();
        foreach (var (label, configured) in _configured)
        {
            // Only labels with configured credentials are listable; durable rows supply the locator.
            result.Add(rows.TryGetValue(label, out var row)
                ? WithRow(configured, row)
                : FromConfigured(configured));
        }
        return result;
    }

    private static bool IsNotFound(AmazonS3Exception ex)
        => ex.StatusCode == HttpStatusCode.NotFound
           || string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase)
           || string.Equals(ex.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase);

    private static bool IsPreconditionFailed(AmazonS3Exception ex)
        => ex.StatusCode == HttpStatusCode.PreconditionFailed
           || string.Equals(ex.ErrorCode, "PreconditionFailed", StringComparison.OrdinalIgnoreCase);

    private void LogS3Failure(string operation, string target, Exception ex)
        => S3StorageLogging.LogOperationFailed(_logger, operation, target, ex);

    private IAmazonS3 GetClient(ResolvedEffective instance)
    {
        if (_providedClient is not null)
            return _providedClient;

        var key = new ClientKey(instance.ServiceUrl, instance.Region,
            instance.AccessKey, instance.SecretKey, instance.SessionToken);
        lock (_clientCreationLock)
        {
            if (_clients.TryGetValue(key, out var existing))
                return existing.Client;
            var client = CreateClient(instance);
            _clients[key] = new ClientInstance(client);
            return client;
        }
    }

    internal static AmazonS3Client CreateClient(S3StorageOptions options)
    {
        var resolved = options.Resolve();
        var instance = resolved.Instances[resolved.DefaultLabel];
        var effective = FromConfigured(instance);
        return CreateClient(effective);
    }

    private const string CustomEndpointSigningRegion = "us-east-1";

    private static AmazonS3Client CreateClient(ResolvedEffective instance)
    {
        var hasServiceUrl = !string.IsNullOrWhiteSpace(instance.ServiceUrl);
        // Custom S3-compatible endpoints use path-style by default; standard AWS endpoints use virtual-hosted
        // style derived from the region.
        var config = new AmazonS3Config
        {
            ForcePathStyle = hasServiceUrl
        };
        if (hasServiceUrl)
        {
            config.ServiceURL = instance.ServiceUrl;
            config.AuthenticationRegion = CustomEndpointSigningRegion;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(instance.Region
                ?? throw new InvalidOperationException("S3 label must resolve to Region or ServiceUrl"));
        }

        if (string.IsNullOrWhiteSpace(instance.AccessKey))
            return new AmazonS3Client(config);

        var secret = instance.SecretKey
            ?? throw new InvalidOperationException("S3:SecretKey is required when S3:AccessKey is set");
        if (!string.IsNullOrWhiteSpace(instance.SessionToken))
            return new AmazonS3Client(
                new SessionAWSCredentials(instance.AccessKey, secret, instance.SessionToken), config);
        return new AmazonS3Client(new BasicAWSCredentials(instance.AccessKey, secret), config);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var client in _clients.Values)
            client.Dispose();
        _clients.Clear();
        if (_ownsProvidedClient && _providedClient is IDisposable disposable)
            disposable.Dispose();
    }

    private sealed record ClientKey(
        string? ServiceUrl,
        string? Region,
        string? AccessKey,
        string? SecretKey,
        string? SessionToken);

    private sealed class ClientInstance(IAmazonS3 client) : IDisposable
    {
        public IAmazonS3 Client { get; } = client;

        public void Dispose()
        {
            if (Client is IDisposable disposable)
                disposable.Dispose();
        }
    }

    private sealed record ResolvedEffective(
        string Label,
        string? Region,
        string Bucket,
        string? ServiceUrl,
        string ObjectPrefix,
        string? AccessKey,
        string? SecretKey,
        string? SessionToken);

    /// <summary>
    /// Stream wrapper that keeps the S3 GetObject response alive for the lifetime of the response body.
    /// </summary>
    private sealed class ObjectStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync();
            response.Dispose();
        }
    }
}

internal static partial class S3StorageLogging
{
    [LoggerMessage(LogLevel.Error, "S3 media storage {operation} failed for {target}")]
    internal static partial void LogOperationFailed(ILogger logger, string operation, string target,
        Exception exception);
}
