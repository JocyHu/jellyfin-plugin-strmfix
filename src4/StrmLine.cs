using System;
using System.IO;

namespace StrmLocalPathFix;

/// <summary>
/// Reads the payload line of a .strm file. Shared by every patch that needs it.
/// </summary>
/// <remarks>
/// <para>
/// A .strm file is a text file whose first non-blank, non-comment line is the target. Jellyfin 13
/// implements exactly this in <c>ProbeProvider.FetchShortcutInfo</c> and in
/// <c>ProbeProvider.NormalizeStrmLine</c> (both private). This type reproduces that behaviour once so
/// <see cref="Patches.ProbeProviderPatch"/> and <see cref="Patches.StaleShortcutRepairPatch"/>
/// cannot drift apart: two copies of the rule would eventually disagree about tabs, CRLF or comments,
/// and the resulting bug would only show up on one of the two code paths.
/// </para>
/// <para>
/// This type only ever reads. It never creates, rewrites or truncates a .strm file.
/// </para>
/// </remarks>
internal static class StrmLine
{
    /// <summary>
    /// Returns the first usable line of a .strm file, or <see langword="null"/> when there is none.
    /// </summary>
    /// <param name="strmPath">Path of the .strm file.</param>
    /// <returns>
    /// The normalized first line that is neither blank nor a comment, or <see langword="null"/> when
    /// the file does not exist, cannot be read, or contains no usable line.
    /// </returns>
    /// <remarks>
    /// Unreadable files are reported as "no line" rather than as an exception: every caller treats
    /// that as "leave the item alone", which is also what stock Jellyfin does when the read fails.
    /// </remarks>
    public static string? ReadFirstUsableLine(string? strmPath)
    {
        if (string.IsNullOrWhiteSpace(strmPath) || !File.Exists(strmPath))
        {
            return null;
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(strmPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        foreach (var rawLine in lines)
        {
            var line = Normalize(rawLine);
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
            {
                continue;
            }

            return line;
        }

        return null;
    }

    /// <summary>
    /// Mirrors <c>ProbeProvider.NormalizeStrmLine</c> (private in Jellyfin): strips tabs, CR and LF, then trims.
    /// </summary>
    /// <param name="line">Raw line.</param>
    /// <returns>Normalized line.</returns>
    public static string Normalize(string line)
    {
        return line
            .Replace("\t", string.Empty, StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Trim();
    }
}
