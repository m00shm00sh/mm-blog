namespace CsSsg.StaticLoader;

internal static class ApiKeyInstructions
{
    private const string ConfigPlaceholder = "__CONFIG_PATH__";

    internal static string Text(string configPath)
        => """
            static-loader: [Login] apikey is missing or empty in __CONFIG_PATH__.

            The static loader needs an API key whose owner has the special:admin-content role and whose
            permit set includes static-uploads.

            Example __CONFIG_PATH__:

              server = "http://localhost:8888"
              # batch_size = 50

              [Login]
              apikey = "cssg_<prefix>_<secret>"

              [Logging]
              default = "Information"

            Create a least-privilege loader user (admin-content only) and an API key:

              # 1. Provision a user with the admin-content role (requires the app DB configuration).
              printf '%s\n' "$PASSWORD" | dotnet run --project tools/CsSsg.AdminCli -- \
                create-user loader@example.com -d -e special:admin-content

              # 2. Log in to obtain a JWT. Replace the password and server URL as needed.
              TOKEN=$(curl -fsS -X POST http://localhost:8888/api/v1/auth/login \
                -H 'Content-Type: application/json' \
                -d '{"email":"loader@example.com","password":"YOUR_PASSWORD"}' \
                | python3 -c 'import json,sys; print(json.load(sys.stdin)["token"])')

              # 3. Create an API key with the static-uploads permit.
              curl -fsS -X POST http://localhost:8888/api/v1/user/api-keys \
                -H "Authorization: Bearer $TOKEN" \
                -H 'Content-Type: application/json' \
                -d '{"name":"static-loader","permits":[{"permit":"static-uploads","max_batch_size":50}]}'

              Copy the returned token into [Login] apikey in __CONFIG_PATH__. The token is only returned once.
              The same key can also be created through the HTML page /user/api-keys.
            """.Replace(ConfigPlaceholder, configPath, StringComparison.Ordinal);

    internal static void Write(TextWriter writer, string configPath)
        => writer.WriteLine(Text(configPath));
}
