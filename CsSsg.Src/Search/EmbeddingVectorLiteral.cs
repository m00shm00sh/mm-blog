using System.Globalization;

namespace CsSsg.Src.Search;

internal static class EmbeddingVectorLiteral
{
    internal static bool IsValid(ReadOnlySpan<float> vector, int dimensions)
    {
        if (vector.Length != dimensions)
            return false;
        foreach (var value in vector)
        {
            if (!float.IsFinite(value))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Formats a vector as a pgvector literal using invariant float formatting.
    /// </summary>
    internal static string Format(ReadOnlySpan<float> vector)
    {
        var parts = new string[vector.Length];
        for (var i = 0; i < vector.Length; i++)
        {
            if (!float.IsFinite(vector[i]))
                throw new ArgumentException("embedding contains a non-finite value", nameof(vector));
            parts[i] = vector[i].ToString("R", CultureInfo.InvariantCulture);
        }
        return "[" + string.Join(",", parts) + "]";
    }
}
