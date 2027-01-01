using Microsoft.AspNetCore.Antiforgery;

namespace CsSsg.Src.Slices.ViewModels.User;

public record UpdateDetails(AntiforgeryTokenSet Antiforgery,
    string CurrentEmail,
    CsSsg.Src.User.UserUsage Usage,
    bool CanEditDetails,
    string Destination,
    string DeleteActionLink,
    bool CanChangeRoles,
    string RoleDestination,
    IReadOnlyList<RoleTokenView> Roles,
    string EditableRoles,
    string RolesLink,
    string RoleHistoryLink,
    string ApiKeysLink)
    : Form(Destination, "Update Details", Antiforgery);
