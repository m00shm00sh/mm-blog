using Microsoft.AspNetCore.Antiforgery;
using RazorSlices;

using CsSsg.Src.Slices.Media;
using CsSsg.Src.Slices.ViewModels.Media;
using CsSsg.Src.Slices.ViewModels.Post;

namespace CsSsg.Src.Slices.ViewModels;

internal static class ContentPageHelpers
{
    internal static PostLayout MakeHeader(string mediaHomeLink)
        => new(
            NewPostLink: CsSsg.Src.Post.RoutingExtensions.LinkForName(CsSsg.Src.Post.RoutingConstants.NEW_SLUG),
            MediaHomeLink: mediaHomeLink,
            UserLink: CsSsg.Src.User.RoutingConstants.USER_PREFIX
        );

    internal static RazorSlice<Upload> RenderUploadPage(string prefix, PostLayout header, string? nameSlug,
        AntiforgeryTokenSet aft)
    {
        var toSubmitPage = nameSlug is null ? $"{prefix}/" : $"{prefix}/{nameSlug}";
        return TypedResults.RazorSlice<UploaderView, Upload>(new Upload(header, aft, toSubmitPage, nameSlug));
    }
}
