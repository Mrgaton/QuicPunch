namespace QuicNet.WebUi;

/// <summary>One byte range of an HTTP request (RFC 9110). Several ranges at once are answered with the whole file.</summary>
internal static class HttpByteRange
{
    internal enum Result { Whole, Partial, Unsatisfiable }

    internal static Result Parse(string? header, long size, out long start, out long end)
    {
        start = 0;
        end = size - 1;
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || header.Contains(',')) return Result.Whole;
        string value = header["bytes=".Length..].Trim();
        int dash = value.IndexOf('-');
        if (dash < 0) return Result.Whole;
        string first = value[..dash].Trim(), last = value[(dash + 1)..].Trim();
        var digits = System.Globalization.NumberStyles.None;
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (first.Length == 0)
        {
            // "-500" asks for the last 500 bytes.
            if (!long.TryParse(last, digits, invariant, out long suffix)) return Result.Whole;
            if (suffix == 0 || size == 0) return Result.Unsatisfiable;
            start = Math.Max(0, size - suffix);
            return Result.Partial;
        }
        if (!long.TryParse(first, digits, invariant, out long from)) return Result.Whole;
        long to = size - 1;
        if (last.Length > 0 && (!long.TryParse(last, digits, invariant, out to))) return Result.Whole;
        if (from >= size || to < from) return Result.Unsatisfiable;
        start = from;
        end = Math.Min(to, size - 1);
        return Result.Partial;
    }
}
