using System.Text;

namespace CsSsg.Tooling;

public sealed record ApiKeySetupOptions(
    string ToolName,
    string ConfigPath,
    string Description,
    string ConfigExample,
    IReadOnlyCollection<string> RequiredRoles,
    IReadOnlyCollection<string> RequiredPermits,
    string ProvisionUserArgs,
    string KeyName);

/// <summary>
/// Shared formatting for API-key setup guidance printed by command-line tools.
/// </summary>
public static class ApiKeySetupInstructions
{
    public static string Text(ApiKeySetupOptions options)
    {
        var text = new StringBuilder();
        text.AppendLine($"{options.ToolName}: [Login] apikey is missing or empty in {options.ConfigPath}.");
        text.AppendLine();
        text.AppendLine(options.Description);

        text.AppendLine();
        text.AppendLine("Required owner role(s):");
        foreach (var role in options.RequiredRoles)
            text.AppendLine($"  - {role}");

        text.AppendLine();
        text.AppendLine("Required API-key permit(s):");
        foreach (var permit in options.RequiredPermits)
            text.AppendLine($"  - {permit}");

        text.AppendLine();
        text.AppendLine($"Example {options.ConfigPath}:");
        foreach (var line in options.ConfigExample.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            text.AppendLine(trimmed.Length == 0 ? string.Empty : "  " + trimmed);
        }

        text.AppendLine();
        text.AppendLine("Create a least-privilege loader user and API key:");
        text.AppendLine();
        text.AppendLine("  # 1. Provision a user with the required roles (requires the app DB configuration).");
        text.AppendLine("  printf '%s\\n' \"$PASSWORD\" | dotnet run --project tools/CsSsg.AdminCli -- \\");
        text.AppendLine($"    create-user loader@example.com {options.ProvisionUserArgs}");
        text.AppendLine();
        text.AppendLine("  # 2. Log in to obtain a JWT. Replace the password and server URL as needed.");
        text.AppendLine("  TOKEN=$(curl -fsS -X POST http://localhost:8888/api/v1/auth/login \\");
        text.AppendLine("    -H 'Content-Type: application/json' \\");
        text.AppendLine("    -d '{\"email\":\"loader@example.com\",\"password\":\"YOUR_PASSWORD\"}' \\");
        text.AppendLine("    | python3 -c 'import json,sys; print(json.load(sys.stdin)[\"token\"])')");
        text.AppendLine();
        text.AppendLine("  # 3. Create an API key with the required permits.");
        text.AppendLine("  curl -fsS -X POST http://localhost:8888/api/v1/user/api-keys \\");
        text.AppendLine("    -H \"Authorization: Bearer $TOKEN\" \\");
        text.AppendLine("    -H 'Content-Type: application/json' \\");
        text.Append("    -d '{\"name\":\"").Append(options.KeyName).Append("\",\"permits\":[");
        text.Append(string.Join(",", options.RequiredPermits.Select(permit =>
            $"{{\"permit\":\"{permit}\",\"max_batch_size\":50}}")));
        text.AppendLine("]}'");
        text.AppendLine();
        text.AppendLine($"  Copy the returned token into [Login] apikey in {options.ConfigPath}. The token is only returned once.");
        text.AppendLine("  The same key can also be created through the HTML page /user/api-keys.");
        return text.ToString();
    }

    public static void Write(TextWriter writer, ApiKeySetupOptions options)
        => writer.WriteLine(Text(options));
}
