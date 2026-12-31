using System.Text.Json;

namespace CsSsg.Src.Bulk;

internal sealed record BulkMultipartPart(string ContentId, string ContentType, Stream Stream);

internal sealed class BulkMultipartResult(BulkResponse envelope, IReadOnlyList<BulkMultipartPart> parts)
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
