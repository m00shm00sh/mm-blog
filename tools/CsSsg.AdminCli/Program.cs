using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Program;
using CsSsg.Src.User;

return await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
    if (args.Length == 0 || !string.Equals(args[0], "create-user", StringComparison.Ordinal))
    {
        PrintUsage();
        return 2;
    }

    CreateUserOptions options;
    try
    {
        options = ParseCreateUserOptions(args[1..]);
    }
    catch (ArgumentException ex)
    {
        Console.Error.WriteLine(ex.Message);
        PrintUsage();
        return 2;
    }

    if (string.IsNullOrWhiteSpace(options.Email))
    {
        Console.Error.WriteLine("create-user requires an email address.");
        PrintUsage();
        return 2;
    }

    var password = Console.In.ReadLine() ?? string.Empty;
    if (string.IsNullOrWhiteSpace(password))
    {
        Console.Error.WriteLine("password must be supplied on stdin");
        return 2;
    }

    var builder = WebApplication.CreateSlimBuilder();
    builder.AddAppDatabase();
    builder.AddAppPasswordHasher();

    await using var app = builder.Build();
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var passwordHasher = scope.ServiceProvider.GetSinglePasswordHasher();

    var result = await AdminProvisioning.CreateUserAsync(db, passwordHasher, options.Email, password,
        options.IncludeDefaultRoles, options.IncludeAdminRoles, options.ExtraRoles, CancellationToken.None);
    return result.Match(
        userId =>
        {
            Console.WriteLine($"created user {options.Email} ({userId})");
            return 0;
        },
        failure =>
        {
            Console.Error.WriteLine($"failed to create user: {failure}");
            return 1;
        });
}

static CreateUserOptions ParseCreateUserOptions(string[] args)
{
    string? email = null;
    var includeDefaultRoles = true;
    var includeAdminRoles = false;
    var extraRoles = new List<(RoleNamespace, string)>();
    for (var i = 0; i < args.Length; i++)
    {
        var arg = args[i];
        switch (arg)
        {
            case "-d":
            case "--no-default-roles":
                includeDefaultRoles = false;
                break;
            case "-a":
            case "--admin":
                includeAdminRoles = true;
                break;
            case "-e":
            case "--extra-role":
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"missing value for {arg}");
                AddExtraRoles(args[++i], extraRoles);
                break;
            default:
                if (arg.StartsWith("--extra-role=", StringComparison.Ordinal))
                    AddExtraRoles(arg["--extra-role=".Length..], extraRoles);
                else if (arg.StartsWith('-'))
                    throw new ArgumentException($"unknown option: {arg}");
                else if (email is null)
                    email = arg;
                else
                    throw new ArgumentException($"unexpected argument: {arg}");
                break;
        }
    }
    return new CreateUserOptions(email, includeDefaultRoles, includeAdminRoles, extraRoles);
}

static void AddExtraRoles(string value, List<(RoleNamespace, string)> roles)
{
    foreach (var token in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        if (!RoleTokens.TryParseToken(token, out var role))
            throw new ArgumentException($"invalid role: {token}");
        roles.Add(RoleTokens.Normalize(role));
    }
}

static void PrintUsage()
{
    Console.Error.WriteLine("""
        Usage:
          CsSsg.AdminCli create-user <email> [-d] [-a] [-e role1,role2]

        The plaintext password is read from stdin (first line).

        Options:
          -d, --no-default-roles   omit the default user roles
          -a, --admin              add the administrative roles (admin-content, admin-users)
          -e, --extra-role <roles> add extra roles as comma-separated namespace:tag tokens
                                   (repeatable; for example view:public,edit:team)

        Database connection is read from DB_URL or ConnectionStrings:DbUrl using the
        same configuration loading as CsSsg.Src.
        """);
}

internal readonly record struct CreateUserOptions(string? Email, bool IncludeDefaultRoles,
    bool IncludeAdminRoles, IReadOnlyCollection<(RoleNamespace, string)> ExtraRoles);
