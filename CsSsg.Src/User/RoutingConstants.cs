namespace CsSsg.Src.User;

/// <summary>
/// Route path constants shared by the user routing classes.
/// </summary>
internal static class RoutingConstants
{
    internal const string AUTH_PREFIX = "/auth";
    internal const string USER_PREFIX = "/user";
    internal const string SIGNUP_ENDPOINT = AUTH_PREFIX + "/signup";
    internal const string LOGIN_ENDPOINT = AUTH_PREFIX + "/login";
    internal const string LOGIN_ACTION = LOGIN_ENDPOINT + ".1";
    internal const string SIGNUP_ACTION = SIGNUP_ENDPOINT + ".1";
    internal const string SIGNOUT_ACTION = AUTH_PREFIX + "/signout";
    internal const string UPDATE_ENDPOINT = USER_PREFIX + "/details";
    internal const string UPDATE_ACTION = UPDATE_ENDPOINT + ".1";
    internal const string DELETE_ACTION = USER_PREFIX + "/delete";
    internal const string ROLES_ACTION = USER_PREFIX + "/roles";
    internal const string ROLES_SUFFIX = "/roles";
    internal const string ROLE_HISTORY_SUFFIX = ROLES_SUFFIX + "/history";
    internal const string USAGE_SUFFIX = "/usage";
    internal const string DETAILS_ROLES_ENDPOINT = UPDATE_ENDPOINT + ROLES_SUFFIX;
    internal const string DETAILS_ROLE_HISTORY_ENDPOINT = UPDATE_ENDPOINT + ROLE_HISTORY_SUFFIX;
    internal const string API_KEYS_ENDPOINT = USER_PREFIX + "/api-keys";
    internal const string ADMIN_USERS_ENDPOINT = "/admin/users";
}
