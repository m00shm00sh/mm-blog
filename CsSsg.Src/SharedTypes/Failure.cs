using Microsoft.AspNetCore.Http.HttpResults;

namespace CsSsg.Src.SharedTypes;

internal enum Failure
{
    /// entry not found
    NotFound = 1,
    /// entry found but permissions do not permit access
    NotPermitted,
    /// cannot create entry because it would cause a conflict or cannot fetch entry because interleaved update detected
    Conflict,
    /// cannot create entry because a column failed length constraints
    TooLong,
    /// cannot find matching handler
    NoHandler,
    /// request parameters were malformed or invalid
    BadRequest,
}

internal static class FailureExtensions
{
    extension(Failure f)
    {
        ///<summary>
        /// Converts a Failure code to a status-code-only IResult.
        /// </summary>
        /// <returns>
        /// <list>
        ///     <item>a <see cref="NotFound"/> for NotFound</item>
        ///     <item>a <see cref="ForbidHttpResult"/> for NotPermitted</item>
        ///     <item>a <see cref="BadRequest"/> for conflict or length result</item>
        ///     <item>a 503 status result for a missing storage handler</item>
        /// </list>
        /// </returns>
        /// <exception cref="ArgumentOutOfRangeException">when Failure value is unhandled</exception>
        internal IResult AsResult()
            => f switch
            {
                Failure.NotFound =>
                    TypedResults.NotFound(),
                Failure.NotPermitted =>
                    TypedResults.Forbid(),
                Failure.Conflict =>
                    TypedResults.Conflict(),
                Failure.TooLong or Failure.BadRequest =>
                    // a Results.UnprocessableEntity would also do here since it's a validation failure
                    TypedResults.BadRequest(),
                Failure.NoHandler =>
                    TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable),
                _ => throw new ArgumentOutOfRangeException(nameof(f), f, null)
            };
    }
}

internal static class FailureOpenapiHelpers
{
    extension(RouteHandlerBuilder builder)
    {
        /// <summary>
        /// Annotates the status codes a handler can produce from a <see cref="Failure"/>.
        /// </summary>
        /// <param name="badRequest">
        /// whether the endpoint can produce <see cref="Failure.TooLong"/>. Read paths cannot.
        /// </param>
        /// <param name="noHandler">
        /// whether the endpoint performs storage work and can therefore produce <see cref="Failure.NoHandler"/>.
        /// </param>
        internal RouteHandlerBuilder AnnotateProducesFailure(bool badRequest = true, bool noHandler = false)
        {
            builder = builder.Produces(StatusCodes.Status404NotFound)
                .Produces(StatusCodes.Status403Forbidden)
                .Produces(StatusCodes.Status409Conflict);
            if (badRequest)
                builder = builder.Produces(StatusCodes.Status400BadRequest);
            if (noHandler)
                builder = builder.Produces(StatusCodes.Status503ServiceUnavailable);
            return builder;
        }
    }
}

/// <summary>
/// Exception wrapper for <see cref="Failure"/> to facilitate e.g. transaction aborts
/// </summary>
internal class FailureException(Failure code) : Exception($"Wrapped Failure={code} into exception")
{
    public Failure Code = code;
}
