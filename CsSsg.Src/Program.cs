using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;
using Microsoft.AspNetCore.Routing.Constraints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.ApiKeys;
using CsSsg.Src.Bulk;
using CsSsg.Src.Db;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Media;
using CsSsg.Src.Observability;
using CsSsg.Src.Post;
using CsSsg.Src.Program;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.Search;
using CsSsg.Src.Static;
using CsSsg.Src.Storage;
using CsSsg.Src.User;

const string API_PREFIX = "/api/v1";

// solves flakey System.IO.IOException:
// The configured user limit (128) on the number of inotify instances has been reached, or the per-process limit
// on the number of open file descriptors has been reached.
Environment.SetEnvironmentVariable("DOTNET_hostBuilder:reloadConfigOnChange", "false");

var builder = WebApplication.CreateSlimBuilder(args);
if (builder.Configuration.GetSection("S3MediaStorage").Exists())
    throw new InvalidOperationException(
        "The S3MediaStorage configuration section is obsolete; configure S3 instead.");
if (builder.Configuration.GetSection("MediaBlobGc").Exists())
    throw new InvalidOperationException(
        "The MediaBlobGc configuration section is obsolete; configure StorageBlobGc instead.");
var flags = Features.ParseFeatureFlagsString(
    builder.Configuration.GetFromEnvironmentOrConfig("FEATURES", "Features"));
var envGate = EnvironmentFeature.FromEnvironment(builder.Environment);
builder.Services.Configure<RouteOptions>(options =>
    options.SetParameterPolicy<RegexInlineRouteConstraint>("regex")
);
flags.Gate(Features.JsonApi, () =>
{
    builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(options =>
    {
        options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    });
    builder.ConfigureJwt();
    builder.ConfigureApiKeys();
    builder.Services.AddScoped<TokenService>();
    builder.Services.AddSingleton<ApiKeyLastUsedTracker>();
    JwtSecurityTokenHandler.DefaultMapInboundClaims = false;
});
builder.Services.AddFusionCache()
    .WithDefaultEntryOptions(new FusionCacheEntryOptions
    {
        Duration = TimeSpan.FromMinutes(1)
    });
builder.Services.AddScoped<ApiKeyService>();
builder.AddDefaultForbid();
flags.Gate(Features.HtmlApi, () =>
{
    builder.Services.AddAntiforgery();
    builder.ConfigureCookies();
});
builder.Services.AddAuthorization();
builder.AddAppObservability();
builder.AddAppRateLimiting();
builder.Services.AddSingleton<IPasswordHasher, Argon2IdPasswordHasher>();
builder.Services.AddExceptionHandler<ExceptionHandler>();
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetFromEnvironmentOrConfig(
        "DB_URL", "ConnectionStrings:DbUrl"),
        PostgresSupportExtensions.OptionsBuilder)
        .ApplyOptions());
builder.Services.AddScoped<StorageConnections>(sp =>
    new StorageConnections(sp.GetRequiredService<AppDbContext>()));
builder.Services.AddSingleton<Features>(flags);
// NOTE: order handler registrations by manual preference so that the first available is the best one
flags.Gate(Features.S3Storage, () =>
{
    builder.Services.AddOptions<S3StorageOptions>()
        .Bind(builder.Configuration.GetSection(S3StorageOptions.SectionName))
        .Validate(o => o.TryValidate(out _), "S3 configuration is invalid: check instances, default, bucket, and credentials")
        .ValidateOnStart();
    builder.Services.AddSingleton<IStorageHandler, S3StorageHandler>();
    builder.Services.AddHostedService<S3LabelSyncWorker>();
});
#pragma warning disable CS0618 // legacy database handler is kept for migration and legacy reads
flags.Gate(Features.DbMediaStorage, () =>
    builder.Services.AddSingleton<IStorageHandler, DbStorageHandler>());
#pragma warning restore CS0618
builder.Services.AddSingleton<Resolver>();
builder.Services.AddOptions<StorageBlobGcOptions>()
    .Bind(builder.Configuration.GetSection("StorageBlobGc"))
    .Validate(o => o.Interval > TimeSpan.Zero, "StorageBlobGc:Interval must be positive")
    .Validate(o => o.GracePeriod > TimeSpan.Zero, "StorageBlobGc:GracePeriod must be positive")
    .Validate(o => o.BatchSize > 0, "StorageBlobGc:BatchSize must be positive");
builder.Services.AddOptions<MediaBlobMigrationOptions>()
    .Bind(builder.Configuration.GetSection("MediaBlobMigration"))
    .Validate(o => o.Interval > TimeSpan.Zero, "MediaBlobMigration:Interval must be positive")
    .Validate(o => o.BatchSize > 0, "MediaBlobMigration:BatchSize must be positive");
builder.Services.AddOptions<SearchOptions>()
    .Bind(builder.Configuration.GetSection(SearchOptions.SectionName))
    .Validate(o => o.DefaultLimit > 0, "Search:DefaultLimit must be positive")
    .Validate(o => o.MaxLimit >= o.DefaultLimit, "Search:MaxLimit must be at least DefaultLimit")
    .Validate(o => o.MaxQueryLength > 0, "Search:MaxQueryLength must be positive")
    .Validate(o => o.RrfK > 0, "Search:RrfK must be positive")
    .Validate(o => o is { LexicalWeight: >= 0, VectorWeight: >= 0 }
        && (o.LexicalWeight > 0 || o.VectorWeight > 0),
        "Search branch weights must be non-negative and at least one must be positive")
    .Validate(o => o is { MaxVectorDistance: > 0 and <= 2 },
        "Search:MaxVectorDistance must be in (0, 2]")
    .Validate(o => o is { CandidateMultiplier: > 0, MinCandidateLimit: > 0 }
        && o.MaxCandidateLimit >= o.MinCandidateLimit,
        "Search candidate limit settings must be positive and ordered")
    .Validate(o => o.Embeddings.Dimensions == SearchOptions.EmbeddingDimensions,
        $"Search:Embeddings:Dimensions must be {SearchOptions.EmbeddingDimensions} to match the schema")
    .Validate(o => !o.Embeddings.Enabled
        || o.Embeddings.Provider is EmbeddingOptions.ProviderHashing or EmbeddingOptions.ProviderBgeOnnx,
        "Search:Embeddings:Enabled requires a registered provider ('hashing' or 'bge-onnx')")
    .Validate(o => !o.Embeddings.Enabled
        || o.Embeddings.Provider != EmbeddingOptions.ProviderBgeOnnx
        || (!string.IsNullOrWhiteSpace(o.Embeddings.ModelPath)
            && !string.IsNullOrWhiteSpace(o.Embeddings.TokenizerPath)),
        "Search:Embeddings bge-onnx requires ModelPath and TokenizerPath")
    .Validate(o => o.Embeddings is { BatchSize: > 0, MaxInputCharacters: > 0 }
        && o.Embeddings.PollInterval > TimeSpan.Zero,
        "Search:Embeddings batch, input, and poll settings must be positive")
    .ValidateOnStart();
builder.Services.AddSingleton<IEmbeddingGenerator>(sp =>
{
    var opts = sp.GetRequiredService<IOptions<SearchOptions>>().Value;
    if (!opts.Embeddings.Enabled)
        return new NullEmbeddingGenerator();
    return opts.Embeddings.Provider switch
    {
        EmbeddingOptions.ProviderHashing => new HashingEmbeddingGenerator(opts.Embeddings.Dimensions),
        EmbeddingOptions.ProviderBgeOnnx => new BgeOnnxEmbeddingGenerator(
            opts.Embeddings.ModelPath, opts.Embeddings.TokenizerPath),
        _ => new NullEmbeddingGenerator()
    };
});
builder.Services.AddScoped<PostSearchService>();
builder.Services.AddScoped<PostSearchEmbeddingProcessor>();
builder.Services.AddScoped<PostSearchEmbeddingRehasher>();
builder.Services.AddHostedService<PostSearchEmbeddingWorker>();
// The cleaner is storage-handler agnostic, so it must not be gated on any particular storage backend. It
// exits immediately when the resolver has no handlers, so registering it unconditionally is safe.
builder.Services.AddHostedService<StorageBlobGarbageCollector>();
builder.Services.AddHostedService<MediaBlobMigrationWorker>();
envGate.Gate(EnvironmentFeature.Dev, () =>
{
    builder.Logging.AddConsole();
    builder.Logging.AddDebug();
});
envGate.Gate(EnvironmentFeature.Dev, () =>
{
    builder.Services.AddOpenApi();
    builder.Services.AddSwaggerGen(options =>
        options.CustomSchemaIds(type => type.FullName!.Replace('+', '.')));
});

var app = builder.Build();
app.UseAppObservability();
envGate.Gate(EnvironmentFeature.Dev, () =>
{
    app.MapOpenApi();
    app.UseSwagger();
    app.UseSwaggerUI();
});
app.UseAuthentication();
flags.Gate(Features.JsonApi, () =>
{
    app.UseApiKeyAuthenticationMiddleware();
    app.UseBulkApiRouteRateLimit();
    app.UseApiKeyPermitMiddleware();
});
app.UseRateLimiter();
flags.Gate(Features.JsonApi, () =>
{
    app.UseApiKeyAuthenticationFailureMiddleware();
});
app.UseAuthorization();
flags.Gate(Features.HtmlApi, () =>
{
    app.UseAntiforgery();
    app.UseMiddleware<AntiforgeryFailureHandlerMiddleware>(envGate);
});
app.UseExceptionHandler(_ => { });
var cache = app.Services.GetRequiredService<IFusionCache>();
var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
var appMetrics = app.Services.GetRequiredService<AppMetrics>();
app.AddBlogRoutes(flags, loggerFactory, cache, appMetrics, API_PREFIX);
app.AddMediaRoutes(flags, loggerFactory, app.Services.GetRequiredService<Resolver>(), cache, appMetrics,
    API_PREFIX);
app.AddStaticAssetRoutes(flags, loggerFactory, app.Services.GetRequiredService<Resolver>(), cache, appMetrics,
    app.Services.GetService<IOptions<S3StorageOptions>>());
app.AddUserRoutes(flags, envGate, app.Services.GetSinglePasswordHasher(), cache,
    loggerFactory, app.Services.GetRequiredService<ILoginAttemptLimiter>(), appMetrics, API_PREFIX);
flags.Gate(Features.JsonApi, () => ApiKeyRoutes.AddApiKeyRoutes(app, API_PREFIX));
flags.Gate(Features.HtmlApi, () => ApiKeyHtmlRoutes.AddApiKeyHtmlRoutes(app));
app.Run();