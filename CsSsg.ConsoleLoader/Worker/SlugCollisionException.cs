namespace CsSsg.ConsoleLoader.Worker;

/// <summary>
/// Thrown during preflight when two local asset files map to the same upload slug.
/// </summary>
internal sealed class SlugCollisionException : Exception
{
    public SlugCollisionException(string slug, IReadOnlyCollection<string> files)
        : base($"upload slug collision for '{slug}' between files: {string.Join(", ", files)}")
    {
        Slug = slug;
        Files = files;
    }

    public string Slug { get; }

    public IReadOnlyCollection<string> Files { get; }
}
