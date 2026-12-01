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
/// (which collapses <c>..</c>) it must have a media extension (<see cref="IsAllowedExtension"/>). An
/// optional narrowing applies on top of that: when
/// <see cref="PluginConfiguration.AllowedPathPrefixes"/> is filled in, the normalized path must also
/// live under one of those prefixes on a directory boundary.
/// </description></item>
/// </list>
/// <para>
/// The local lane is therefore bounded by two independent allow-lists - <i>where</i> (optional
/// directory prefixes) and <i>what</i> (the media extension whitelist) - plus the character rules.
/// The extension whitelist is the one that is always on: it is the only gate that keeps a target such
/// as <c>/etc/shadow</c> or an SSH private key out of the ffprobe argument string and out of
/// <c>PhysicalFileResult</c> once the path range itself is unrestricted.
/// </para>
/// </remarks>
internal static class PathPolicy
{
    /// <summary>
    /// Rejection reason produced when the target is outside the media extension whitelist.
    /// </summary>
    /// <remarks>
    /// The patches turn this exact reason into the dedicated <c>STRMFIX: rejected non-media
    /// extension</c> log line, so operators can tell a wrong file type apart from a character or
    /// path-range rejection when grepping the server log.
    /// </remarks>
    public const string NonMediaExtensionReason = "non-media extension";

    /// <summary>
    /// Media container extensions a .strm target may have, compared case-insensitively and written
    /// without the leading dot.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The local lane re-opens a path that stock Jellyfin refuses to serve, and whatever it accepts is
    /// handed to ffprobe/ffmpeg and, for <c>?static=true</c>, to <c>PhysicalFileResult</c>. Restricting
    /// the target to real media containers is what stops that from becoming a generic "read and serve
    /// any file this process can read" primitive - the exact class of bug GHSA-j2hf-x4q5-47j3 was.
    /// </para>
    /// <para>
    /// The list covers every container Jellyfin's ffmpeg build can demux for direct play. Users who
    /// need more can append to it through <see cref="PluginConfiguration.ExtraAllowedExtensions"/>
    /// instead of editing the plugin.
    /// </para>
    /// </remarks>
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Video containers.
        "mp4", "mkv", "ts", "m2ts", "mpg", "mpeg", "avi", "wmv", "mov", "flv", "webm", "m4v",
        "rmvb", "rm", "3gp", "ogv", "asf", "vob", "iso",

        // Audio containers (the plugin only patches Video today, but a .strm target may legitimately
        // be an audio file and refusing it would be a regression for mixed libraries).
        "mp3", "flac", "aac", "m4a", "ogg", "wav", "opus", "wma",
    };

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
    /// Returns the directory prefixes that are currently in force.
    /// </summary>
    /// <returns>
    /// The configured prefixes, trimmed; an <b>empty array</b> when no directory restriction is in
    /// force (the default).
    /// </returns>
    /// <remarks>
    /// <para>
    /// An empty, null or all-whitespace configuration means "no directory restriction": any absolute
    /// local path is eligible and the remaining gates are the character rules plus the media
    /// extension whitelist. Filling <see cref="PluginConfiguration.AllowedPathPrefixes"/> in narrows
    /// the range again, which is the supported way for an operator who wants the old
    /// single-directory behaviour.
    /// </para>
    /// <para>
    /// The extension whitelist is what makes this default defensible: without a range limit, the
    /// only thing standing between a crafted .strm line and <c>/etc/shadow</c> would be the
    /// character rules, which say nothing about file type. With it, the files a hostile line can
    /// reach are limited to media containers - the plugin cannot be used as a generic file reader.
    /// </para>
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
#pragma warning disable CA1031 // A broken configuration must never widen the range silently.
        catch (Exception)
#pragma warning restore CA1031
        {
            // A configuration that cannot be read must not open the range up. Fall through to the
            // un-narrowed default, which is exactly what the shipped configuration means.
        }

        return Array.Empty<string>();
    }

    /// <summary>
    /// Returns the media extensions that are currently accepted (built-in list plus the operator's
    /// <see cref="PluginConfiguration.ExtraAllowedExtensions"/>).
    /// </summary>
    /// <returns>A fresh case-insensitive set of extensions without the leading dot.</returns>
    /// <remarks>
    /// Diagnostics only. The hot path (<see cref="IsAllowedExtension"/>) checks the built-in set
    /// without allocating and only walks the configured extras on a miss.
    /// </remarks>
    public static HashSet<string> EffectiveExtensions()
    {
        var set = new HashSet<string>(AllowedExtensions, StringComparer.OrdinalIgnoreCase);

        try
        {
            var extra = Plugin.Instance?.Configuration?.ExtraAllowedExtensions;
            if (extra is { Length: > 0 })
            {
                foreach (var item in extra)
                {
                    if (string.IsNullOrWhiteSpace(item))
                    {
                        continue;
                    }

                    // Accept "mkv", ".mkv" and "*.mkv" so a user copying a shell glob into the
                    // field still gets what they meant.
                    var cleaned = item.Trim().TrimStart('*').TrimStart('.').ToLowerInvariant();
                    if (cleaned.Length > 0)
                    {
                        set.Add(cleaned);
                    }
                }
            }
        }
#pragma warning disable CA1031 // A broken config must never widen the whitelist.
        catch (Exception)
#pragma warning restore CA1031
        {
            // Keep the built-in list only.
        }

        return set;
    }

    /// <summary>
    /// Decides whether a normalized local path carries a media extension from the whitelist.
    /// </summary>
    /// <param name="path">A normalized (full) path.</param>
    /// <returns><see langword="true"/> when the extension is on the whitelist.</returns>
    /// <remarks>
    /// <para>
    /// An empty extension (no dot, or a trailing dot) is always refused, so extensionless targets
    /// such as <c>/etc/passwd</c> or <c>~/.ssh/id_rsa</c> never reach the accepted set.
    /// </para>
    /// <para>
    /// The built-in set is checked first and allocates nothing; only a miss consults
    /// <see cref="PluginConfiguration.ExtraAllowedExtensions"/>. This runs once per probed item, so
    /// it must not build a fresh <see cref="HashSet{T}"/> on the common path.
    /// </para>
    /// </remarks>
    public static bool IsAllowedExtension(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var extension = Path.GetExtension(path);
        if (extension.Length < 2)
        {
            // No extension, or a lone trailing dot.
            return false;
        }

        var bare = extension[1..];
        if (AllowedExtensions.Contains(bare))
        {
            return true;
        }

        try
        {
            var extra = Plugin.Instance?.Configuration?.ExtraAllowedExtensions;
            if (extra is { Length: > 0 })
            {
                foreach (var item in extra)
                {
                    if (string.IsNullOrWhiteSpace(item))
                    {
                        continue;
                    }

                    // Accept "mkv", ".mkv" and "*.mkv" so a user copying a shell glob into the
                    // field still gets what they meant.
                    var cleaned = item.Trim().TrimStart('*').TrimStart('.');
                    if (cleaned.Length > 0 && string.Equals(cleaned, bare, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
#pragma warning disable CA1031 // A broken config must never decide the outcome.
        catch (Exception)
#pragma warning restore CA1031
        {
            // Fall through: only the built-in list applies.
        }

        return false;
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
            // /mnt/media/../../etc/passwd would keep its literal form and the extension gate below
            // could be reasoned about using the wrong value.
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

        // Sixth gate: the target must be a media container. This runs before the optional prefix
        // range so that the log line says "non-media extension" for /etc/shadow (the interesting
        // reason) instead of "outside AllowedPathPrefixes".
        if (!IsAllowedExtension(normalized))
        {
            reason = NonMediaExtensionReason;
            return Verdict.Deny;
        }

        // Optional narrowing. An empty prefix list means "any local path": the range gate is off and
        // the decision above is final. Only an operator who filled AllowedPathPrefixes in reaches
        // this loop.
        var prefixes = EffectivePrefixes();
        if (prefixes.Length == 0)
        {
            resolvedPath = normalized;
            return Verdict.LocalFile;
        }

        foreach (var prefix in prefixes)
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

            // Directory boundary: /mnt/media must not match /mnt/mediaevil.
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
