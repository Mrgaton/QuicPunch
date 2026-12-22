namespace QuicNet;

/// <summary>Rules for files that came from another person.</summary>
internal static class ReceivedFileSafety
{
    // A list of harmless formats, not of dangerous ones: Windows runs far more
    // extensions than anyone can enumerate. Macro-enabled documents stay out.
    private static readonly HashSet<string> Openable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".avif", ".heic",
        ".mp3", ".wav", ".ogg", ".opus", ".m4a", ".aac", ".flac",
        ".mp4", ".webm", ".mov", ".mkv", ".avi", ".m4v",
        ".txt", ".log", ".csv", ".md", ".pdf", ".zip", ".7z",
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp"
    };

    internal static bool CanOpenDirectly(string path) => Openable.Contains(Path.GetExtension(path));

    // Types the interface may render in its own origin. SVG, HTML and PDF can run
    // script there, so they are only ever downloaded.
    internal static bool CanRenderInline(string mime) => mime.Split(';', 2)[0].Trim().ToLowerInvariant() is
        "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif" or "image/x-icon" or
        "audio/aac" or "audio/x-m4a" or "audio/x-wav" or "audio/x-flac" or
        "audio/mpeg" or "audio/wav" or "audio/ogg" or "audio/opus" or "audio/mp4" or "audio/webm" or "audio/flac" or
        "video/mp4" or "video/webm" or "video/ogg" or "video/quicktime" or "video/x-matroska";

    internal const string ContentSecurityPolicy =
        "sandbox; default-src 'none'; img-src 'self'; media-src 'self'; style-src 'unsafe-inline'";

    /// <summary>
    /// Records that Windows must treat the file as downloaded from the Internet, so
    /// SmartScreen and Office apply their warnings however the user opens it.
    /// </summary>
    internal static void MarkFromInternet(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        // FAT volumes have no alternate streams; the download itself must not fail.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }
}
