namespace CsSsg.ConsoleLoader.Worker;

/// <summary>
/// Thrown during preflight when two local asset files map to the same upload slug.
/// </summary>
internal sealed class SlugCollisionException(string slug, IReadOnlyCollection<string> files)
    : Exception($"upload slug collision for '{slug}' between files: {string.Join(", ", files)}");
