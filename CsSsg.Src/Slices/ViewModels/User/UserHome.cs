namespace CsSsg.Src.Slices.ViewModels.User;

public record UserHome(
    string CurrentEmail,
    CsSsg.Src.User.UserUsage Usage,
    string ToManagePage,
    string ToSignoutPage,
    string ToApiKeysPage,
    string? AdminUsersLink = null);
