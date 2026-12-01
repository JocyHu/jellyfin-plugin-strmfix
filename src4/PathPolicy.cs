using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace StrmLocalPathFix;

/// <summary>
/// The single decision point for "may this .strm target be handed to Jellyfin?".
/// </summary>
/// <remarks>
/// <para>
/// Jellyfin 13 hardened <c>BaseItem.ShortcutPath</c> against local paths (GHSA-j2hf-x4q5-47j3)
/// because a shortcut target reaches two very different consumers:
/// </para>
/// <list type="number">
/// <item><description>
/// <c>FFProbeVideoInfo</c> -> <c>MediaEncoder.GetMediaInfo</c> -> <c>EncodingUtils.GetFileInputArgument</c>,
/// which formats the path into a single <see cref="System.Diagnostics.ProcessStartInfo.Arguments"/>
/// string. Any value containing <c>://</c> skips <c>EscapeProcessArgument</c> and is only wrapped in
/// quotes, so a value with an embedded quote can close the quoting and append arbitrary ffprobe
/// arguments (arbitrary file write).
/// </description></item>
/// <item><description>
/// <c>BaseItem.GetVersionInfo</c> -> <c>MediaSourceInfo.Path</c> -> <c>?static=true</c> ->
/// <c>PhysicalFileResult</c>, which serves the target file verbatim (arbitrary file read).
/// </description></item>
/// </list>
/// <para>
/// Both consumers therefore have to agree on one predicate. This type is that predicate; both
/// patches call it, so a value accepted by the prefix can never be rejected by the postfix and
/// vice versa.
/// </para>
/// <para>
/// The rules are deliberately allow-list shaped, in two lanes:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>Remote lane</b> (<see cref="IsLegitRemote"/>): the first usable line is an absolute URI whose
/// scheme is one of http/https/rtsp/rtp - exactly the four schemes stock Jellyfin accepts. Such a
/// value is handed back to the original implementation unchanged, so upstream keeps ownership of
/// <c>ShortcutPath</c> and of the http/rtsp media source. No other scheme is ever allowed, and the
/// same quote/shell/control-character rules still apply, so a crafted line such as
/// <c>http://host/a" -o "/tmp/x</c> cannot use this lane.
/// </description></item>
/// <item><description>
/// <b>Local lane</b> (<see cref="TryResolve"/>): no <c>://</c> of any scheme, no shell/quote/control
/// characters, the value must be an absolute local path, and after <see cref="Path.GetFullPath(string)"/>
/// (which collapses <c>..</c>) it must live under one of
/// <see cref="PluginConfiguration.AllowedPathPrefixes"/> on a directory boundary.
/// </description></item>
/// </list>
/// </remarks>
internal static class PathPolicy
{
    /// <summary>
    /// Prefix used when the configuration does not define any. Mirrors the shipped default.
    /// </summary>
    public const string DefaultPrefix = "/volume2/CloudNAS";

    /// <summary>
    /// Characters that make a value dangerous for either consumer (argument injection / shell
    /// metacharacters / quotes / redirection). Control characters are rejected separately.
    /// </summary>
    private static readonly char[] ForbiddenChars = { '"', '\'', '`', '$', '&', '|', ';', '<', '>' };

    /// <summary>
    /// Remote schemes that stock Jellyfin accepts in a .strm file. Must stay in sync with
    /// <c>ProbeProvider.FetchShortcutInfo</c>.
    /// </summary>
    private static readonly string[] RemoteSchemes = { "http", "https", "rtsp", "rtp" };

    /// <summary>
    /// Maximum number of characters of an attacker controlled value that is written to the log.
    /// </summary>
    private const int MaxLoggedValueLength = 200;

    /// <summary>
    /// Decides whether a raw .strm line is a remote URL that Jellyfin itself supports.
    /// </summary>
    /// <param name="candidate">First usable line of the .strm file.</param>
    /// <returns><see langword="true"/> when the value is an absolute URI with an upstream scheme.</returns>
    /// <remarks>
    /// The caller must run the character rules first: this method only answers "is this the kind of
    /// URL upstream would accept", not "is this value safe". A line that carries a quote, a shell
    /// metacharacter or a control character is rejected before it ever reaches this check, because
    /// upstream would happily store such a value and let it reach the ffprobe argument string.
    /// </remarks>
    public static bool IsLegitRemote(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return false;
        }

        foreach (var scheme in RemoteSchemes)
        {
            if (string.Equals(uri.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Applies the character rules shared by both lanes (no control characters, no shell or quote
    /// characters).
    /// </summary>
    /// <param name="value">Raw value.</param>
    /// <param name="reason">Machine readable rejection reason, when rejected.</param>
    /// <returns><see langword="true"/> when the value carries no dangerous character.</returns>
    public static bool IsCharacterSafe(string value, out string reason)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                reason = string.Format(CultureInfo.InvariantCulture, "control character U+{0:X4}", (int)ch);
                return false;
            }

            if (Array.IndexOf(ForbiddenChars, ch) >= 0)
            {
                reason = string.Format(CultureInfo.InvariantCulture, "forbidden character '{0}'", ch);
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// Returns the prefixes that are currently in force.
    /// </summary>
    /// <returns>At least one prefix; never empty.</returns>
    /// <remarks>
    /// An empty or missing configuration falls back to <see cref="DefaultPrefix"/>: a wildcard is
    /// never an acceptable default, and silently disabling the plugin is harder to diagnose than a
    /// documented default.
    /// </remarks>
    public static string[] EffectivePrefixes()
    {
        try
        {
            var configured = Plugin.Instance?.Configuration?.AllowedPathPrefixes;
            if (configured is { Length: > 0 })
            {
                var cleaned = new List<string>(configured.Length);
                foreach (var prefix in configured)
                {
                    if (!string.IsNullOrWhiteSpace(prefix))
                    {
                        cleaned.Add(prefix.Trim());
                    }
                }

                if (cleaned.Count > 0)
                {
                    return cleaned.ToArray();
                }
            }
        }
#pragma warning disable CA1031 // A broken configuration must never disable the checks.
        catch (Exception)
#pragma warning restore CA1031
        {
            // fall through to the default
        }

        return new[] { DefaultPrefix };
    }

    /// <summary>
    /// Outcome of <see cref="Classify"/>.
    /// </summary>
    public enum Verdict
    {
        /// <summary>The value must not be used at all.</summary>
        Deny,

        /// <summary>A local absolute path inside the allow-list; publish <c>resolvedPath</c>.</summary>
        LocalFile,

        /// <summary>
        /// A remote URL that stock Jellyfin already supports; skip our patch and let the original
        /// implementation own it.
        /// </summary>
        Remote,
    }

    /// <summary>
    /// Single decision point used by both patches: classifies a raw .strm line.
    /// </summary>
    /// <param name="candidate">First usable line of the .strm file.</param>
    /// <param name="resolvedPath">Normalized absolute path, only set for <see cref="Verdict.LocalFile"/>.</param>
    /// <param name="reason">Machine readable rejection reason, only set for <see cref="Verdict.Deny"/>.</param>
    /// <returns>The verdict.</returns>
    public static Verdict Classify(string? candidate, out string resolvedPath, out string reason)
    {
        resolvedPath = string.Empty;
        reason = string.Empty;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            reason = "empty value";
            return Verdict.Deny;
        }

        // Character rules run first, for both lanes. Upstream Jellyfin stores a remote URL verbatim
        // after only checking Uri.TryCreate + scheme, so a line such as
        // http://host/a" -o "/tmp/x would be accepted by it and reach the ffprobe argument string.
        // Such a value is hostile regardless of scheme and is refused here, before the remote lane.
        if (!IsCharacterSafe(candidate, out reason))
        {
            return Verdict.Deny;
        }

        // Remote lane: exactly the four schemes stock Jellyfin accepts. Hand the item back to the
        // original implementation, which assigns ShortcutPath and builds the http/rtsp media source
        // itself - byte-for-byte native behaviour, no local path ever enters this lane.
        if (IsLegitRemote(candidate))
        {
            return Verdict.Remote;
        }

        // Any remaining "://" is a scheme upstream would not accept either. file:// is the B1
        // primitive, and ftp/udp/rtmp/smb would re-open SSRF or arbitrary read.
        if (candidate.Contains("://", StringComparison.Ordinal))
        {
            reason = "unsupported URI scheme";
            return Verdict.Deny;
        }

        if (!IsAbsoluteLocalPath(candidate))
        {
            reason = "not an absolute local path";
            return Verdict.Deny;
        }

        string normalized;
        try
        {
            // Collapses "..", "." and duplicate separators. Without this a path such as
            // /volume2/CloudNAS/../../etc/passwd would pass the prefix test below.
            normalized = Path.GetFullPath(candidate);
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            reason = "not normalizable";
            return Verdict.Deny;
        }

        // Normalisation can only shorten or keep the value; re-run the character rules on the
        // result so a path that gained a character through normalisation cannot slip through.
        foreach (var ch in normalized)
        {
            if (char.IsControl(ch) || Array.IndexOf(ForbiddenChars, ch) >= 0)
            {
                reason = "normalized value contains a forbidden character";
                return Verdict.Deny;
            }
        }

        foreach (var prefix in EffectivePrefixes())
        {
            string normalizedPrefix;
            try
            {
                normalizedPrefix = Path.GetFullPath(prefix);
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
                continue;
            }

            normalizedPrefix = normalizedPrefix.TrimEnd(Path.DirectorySeparatorChar);
            if (normalizedPrefix.Length == 0)
            {
                continue;
            }

            // Directory boundary: /volume2/CloudNAS must not match /volume2/CloudNASevil.
            if (string.Equals(normalized, normalizedPrefix, StringComparison.Ordinal)
                || (normalized.Length > normalizedPrefix.Length
                    && normalized.StartsWith(normalizedPrefix, StringComparison.Ordinal)
                    && normalized[normalizedPrefix.Length] == Path.DirectorySeparatorChar))
            {
                resolvedPath = normalized;
                return Verdict.LocalFile;
            }
        }

        reason = "outside AllowedPathPrefixes";
        return Verdict.Deny;
    }

    /// <summary>
    /// Convenience wrapper for callers that only care about the local lane.
    /// </summary>
    /// <param name="candidate">First usable line of the .strm file.</param>
    /// <param name="resolvedPath">Normalized absolute path, when accepted.</param>
    /// <param name="reason">Machine readable rejection reason, when rejected.</param>
    /// <returns><see langword="true"/> only for <see cref="Verdict.LocalFile"/>.</returns>
    public static bool TryResolve(string? candidate, out string resolvedPath, out string reason)
    {
        return Classify(candidate, out resolvedPath, out reason) == Verdict.LocalFile;
    }

    /// <summary>
    /// Decides whether a value is an absolute local path (and not a remote URI).
    /// </summary>
    /// <param name="path">Candidate path.</param>
    /// <returns>True when the value looks like a local absolute path.</returns>
    /// <remarks>
    /// <c>Uri.TryCreate("/x", UriKind.Absolute)</c> succeeds on Unix (it parses as a <c>file://</c>
    /// URI) and a Windows drive letter does the same, so the scheme has to be inspected rather than
    /// the parse result alone.
    /// </remarks>
    public static bool IsAbsoluteLocalPath(string path)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && !uri.IsFile)
        {
            return false;
        }

        return Path.IsPathRooted(path) || path.StartsWith('/') || path.StartsWith('\\');
    }

    /// <summary>
    /// Renders a possibly hostile value for a log line: control characters are escaped and the
    /// length is capped, so a crafted .strm line cannot forge additional log entries.
    /// </summary>
    /// <param name="value">Raw value.</param>
    /// <returns>A single-line, bounded representation.</returns>
    public static string DescribeValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "<empty>";
        }

        var builder = new StringBuilder(Math.Min(value.Length, MaxLoggedValueLength) + 8);
        foreach (var ch in value)
        {
            if (builder.Length >= MaxLoggedValueLength)
            {
                builder.Append("...");
                break;
            }

            if (char.IsControl(ch))
            {
                builder.Append(string.Format(CultureInfo.InvariantCulture, "\\u{0:X4}", (int)ch));
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }
}
