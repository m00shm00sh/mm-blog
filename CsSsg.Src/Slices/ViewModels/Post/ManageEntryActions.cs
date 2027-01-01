using Microsoft.AspNetCore.Antiforgery;

using CsSsg.Src.Post;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Slices.ViewModels.Post;

/// <summary>
/// Builds the manage-page metadata action links shared by posts and media.
/// </summary>
internal static class ManageEntryActions
{
    internal static EditMetadataActionLinks Create(AntiforgeryTokenSet antiforgery,
        IManageCommand.PostVisibility initialVisibility, Func<string, string> actionLink, string tagsSuffix)
        => new(antiforgery, initialVisibility,
            RenameActionLink: actionLink(ContentRouteSuffixes.SubmitRenameSuffix),
            PermissionsActionLink: actionLink(tagsSuffix),
            AuthorActionLink: actionLink(ContentRouteSuffixes.SubmitAuthorSuffix),
            DeleteActionLink: actionLink(ContentRouteSuffixes.SubmitDeleteSuffix),
            PruneActionLink: actionLink(ContentRouteSuffixes.PruneSuffix));
}
