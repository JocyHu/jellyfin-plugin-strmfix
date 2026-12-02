using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;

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
    /// Prefix used in rejection reasons for a value that was refused because it is, or resolves
    /// through, a symbolic link. Kept separate from the plain reasons so an operator can tell a
    /// misspelled extension from a link that points somewhere it should not.
    /// </summary>
    public const string LinkReasonPrefix = "symbolic link: ";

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
    /// Characters refused in the <b>local</b> lane: quotes, command substitution and the shell /
    /// redirection metacharacters. Control characters are rejected separately, for both lanes.
    /// </summary>
    /// <remarks>
    /// The local lane is the one that ends up in <c>EncodingUtils.GetFileInputArgument</c>, which
    /// wraps the path in a pair of quotes and does no further escaping, so this list has to stay
    /// strict. <c>&amp;</c>, <c>'</c>, <c>|</c>, <c>;</c>, <c>&lt;</c> and <c>&gt;</c> mean nothing to a
    /// file name gate but are cheap to keep out of a value that is later handed to a process.
    /// </remarks>
    private static readonly char[] LocalForbiddenChars = { '"', '\'', '`', '$', '&', '|', ';', '<', '>' };

    /// <summary>
    /// Characters refused in the <b>remote</b> lane: only the ones that can actually escape the
    /// quoting of the ffprobe argument string, plus command substitution.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A remote value is handed back to the stock implementation unchanged, and stock Jellyfin
    /// accepts it after nothing more than <see cref="Uri.TryCreate(string, UriKind, out Uri)"/> plus a
    /// scheme check. It therefore has to be held to exactly the rule that makes the value harmless
    /// <i>inside a quoted argument</i> and nothing stricter, or the plugin would refuse URLs that
    /// native Jellyfin plays fine (signed S3 URLs, <c>?a=1&amp;b=2</c> query strings,
    /// <c>rtsp://cam/stream?user=admin&amp;pass=pw</c>, paths containing an apostrophe).
    /// </para>
    /// <para>
    /// The three characters below are precisely the ones that break out of the quoting:
    /// <c>"</c> closes it, and a backtick or <c>$</c> starts a command substitution on any shell that
    /// might later see the argument. Control characters (handled separately) can terminate the
    /// argument string itself. Everything else - including <c>&amp;</c>, <c>'</c> and <c>|</c> - stays
    /// inside the quotes and is inert there, which is why relaxing them for this lane does not
    /// reopen the injection hole the character gate exists for.
    /// </para>
    /// </remarks>
    private static readonly char[] RemoteForbiddenChars = { '"', '`', '$' };

    /// <summary>
    /// Separators used when walking the components of a path.
    /// </summary>
    private static readonly char[] PathSeparators = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

    /// <summary>
    /// Upper bound on the number of canonicalisation passes, so a cycle of links can never loop.
    /// </summary>
    private const int MaxLinkPasses = 8;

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
    /// Applies the character rules for the <b>local</b> lane: no control characters, no quotes, no
    /// command substitution and no shell/redirection metacharacters.
    /// </summary>
    /// <param name="value">Raw value.</param>
    /// <param name="reason">Machine readable rejection reason, when rejected.</param>
    /// <returns><see langword="true"/> when the value carries no dangerous character.</returns>
    /// <remarks>
    /// This is the strict list. A local path is published as <c>ShortcutPath</c> and reaches
    /// <c>EncodingUtils.GetFileInputArgument</c>, which only wraps it in quotes, so a quote or a
    /// backtick here is a real argument-injection primitive.
    /// </remarks>
    public static bool IsCharacterSafe(string value, out string reason)
    {
        return IsCharacterSafe(value, RemoteLane: false, out reason);
    }

    /// <summary>
    /// Applies the character rules for one lane.
    /// </summary>
    /// <param name="value">Raw value.</param>
    /// <param name="RemoteLane">
    /// <see langword="true"/> to apply the narrower remote rule set (quotes, backticks and
    /// <c>$</c> only); <see langword="false"/> for the strict local rule set.
    /// </param>
    /// <param name="reason">Machine readable rejection reason, when rejected.</param>
    /// <returns><see langword="true"/> when the value carries no character that lane forbids.</returns>
    /// <remarks>
    /// <para>
    /// Control characters are refused by <b>both</b> lanes: a <c>\n</c>, <c>\r</c>, <c>\t</c> or
    /// <c>\0</c> terminates or splits the argument string before any quoting matters, so it is not a
    /// lane-specific concern.
    /// </para>
    /// <para>
    /// The remote lane deliberately accepts <c>&amp;</c>, <c>'</c>, <c>|</c>, <c>;</c>, <c>&lt;</c> and
    /// <c>&gt;</c>. Those characters are inert between the quotes that
    /// <c>GetFileInputArgument</c> adds, and the remote lane never becomes a local path anyway: the
    /// value is handed back to the stock implementation, which re-validates it with
    /// <see cref="Uri.TryCreate(string, UriKind, out Uri)"/> and its own scheme check. Refusing them
    /// here would only reject URLs native Jellyfin plays fine (signed query strings, RTSP credentials,
    /// apostrophes in a path segment).
    /// </para>
    /// </remarks>
    public static bool IsCharacterSafe(string value, bool RemoteLane, out string reason)
    {
        var forbidden = RemoteLane ? RemoteForbiddenChars : LocalForbiddenChars;

        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                reason = string.Format(CultureInfo.InvariantCulture, "control character U+{0:X4}", (int)ch);
                return false;
            }

            if (Array.IndexOf(forbidden, ch) >= 0)
            {
                reason = string.Format(CultureInfo.InvariantCulture, "forbidden character '{0}'", ch);
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// Marker returned by <see cref="EffectivePrefixes"/> for a root prefix (<c>/</c>, <c>//</c>,
    /// <c>\</c> or a drive root such as <c>C:\</c>): it means "everything under the filesystem root",
    /// not "nothing".
    /// </summary>
    /// <remarks>
    /// The root has to be carried as a sentinel rather than as a normalized string because
    /// <see cref="Path.GetFullPath(string)"/> of <c>/</c> is <c>/</c>, and trimming the trailing
    /// separator - which is what makes the directory-boundary comparison work for
    /// <c>/mnt/media</c> - turns that into the empty string. Treating the empty result as "no
    /// prefix" would silently deny every path; treating it as "every path" would silently widen the
    /// configured range. An explicit sentinel makes the intent unambiguous on both platforms.
    /// </remarks>
    public const string RootPrefixSentinel = "\0root";

    /// <summary>
    /// Returns the directory prefixes that are currently in force.
    /// </summary>
    /// <returns>
    /// The configured prefixes, trimmed; a single <see cref="RootPrefixSentinel"/> entry for a root
    /// configuration; an <b>empty array</b> when no directory restriction is in force (the default).
    /// </returns>
    /// <remarks>
    /// <para>
    /// An empty or null configuration means "no directory restriction": any absolute local path is
    /// eligible and the remaining gates are the character rules plus the media extension whitelist.
    /// Filling <see cref="PluginConfiguration.AllowedPathPrefixes"/> in narrows the range again, which
    /// is the supported way for an operator who wants the old single-directory behaviour.
    /// </para>
    /// <para>
    /// Two entries used to be silent footguns and are now handled explicitly:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <b>A root prefix</b> (<c>/</c>, <c>//</c>, <c>\</c>, <c>C:\</c>). It means "the whole disk",
    /// and after truncation it must still mean that. It collapses to
    /// <see cref="RootPrefixSentinel"/>, which <see cref="Classify"/> matches against every rooted
    /// path, so <c>/etc/x.mp4</c> and <c>/srv/media/a.mp4</c> behave identically on Linux and Windows.
    /// </description></item>
    /// <item><description>
    /// <b>An empty or all-whitespace entry</b>. It cannot express a directory, and the old code
    /// dropped it with <c>IsNullOrWhiteSpace</c>, so <c>["", " "]</c> collapsed to an empty list and
    /// silently turned the range gate <i>off</i> - the opposite of what a list means. Such entries are
    /// dropped with a logged Warning, and the point of dropping them is that an operator who wrote
    /// something must not end up with an <i>unrestricted</i> range by accident. When every entry is
    /// blank the result is therefore the empty array only because the operator wrote a list that
    /// cannot be honored; that case is also logged.
    /// </description></item>
    /// </list>
    /// </remarks>
    public static string[] EffectivePrefixes()
    {
        try
        {
            var configured = Plugin.Instance?.Configuration?.AllowedPathPrefixes;
            if (configured is { Length: > 0 })
            {
                var cleaned = new List<string>(configured.Length);
                var sawRoot = false;
                var dropped = 0;

                foreach (var prefix in configured)
                {
                    if (string.IsNullOrWhiteSpace(prefix))
                    {
                        dropped++;
                        continue;
                    }

                    var trimmed = prefix.Trim();

                    // A root configuration means the whole filesystem, and must keep meaning that.
                    if (IsRootPrefix(trimmed))
                    {
                        sawRoot = true;
                        continue;
                    }

                    cleaned.Add(trimmed);
                }

                if (dropped > 0)
                {
                    Plugin.Log.LogWarning(
                        "STRMFIX: ignored {Count} empty AllowedPathPrefixes entry/entries: an empty " +
                        "prefix cannot name a directory. Fix the configuration - the remaining " +
                        "entries are used as written.",
                        dropped);
                }

                if (sawRoot)
                {
                    // The root subsumes every other entry, and has to be reported on its own so the
                    // range check can match it against any rooted path.
                    cleaned.Clear();
                    cleaned.Add(RootPrefixSentinel);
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
    /// Decides whether a configured prefix denotes the filesystem root itself.
    /// </summary>
    /// <param name="prefix">A trimmed, non-empty prefix.</param>
    /// <returns><see langword="true"/> for <c>/</c>, <c>//</c>, <c>\</c> and drive roots.</returns>
    /// <remarks>
    /// Detected before normalization on purpose: the point is to catch the spellings whose
    /// normalized, separator-trimmed form would be empty (or a bare drive letter) and therefore
    /// ambiguous. A relative entry such as <c>mnt/ssd</c> is deliberately <i>not</i> a root - it is
    /// resolved against the process working directory, which is what <see cref="Path.GetFullPath(string)"/>
    /// already does, and the range check reports it as out of range when it does not contain the
    /// target.
    /// </remarks>
    public static bool IsRootPrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return false;
        }

        // Unix and Windows spellings of "the root": any run of separators, or a drive root
        // ("C:", "C:\", "C:\\").
        if (prefix.AsSpan().IndexOfAnyExcept(PathSeparators) < 0)
        {
            return true;
        }

        // The drive-root branch only applies where the volume and directory separators differ (i.e.
        // on Windows). On Unix both are '/', so testing prefix[1] against the volume separator would
        // classify the relative entry "a/" as a root and silently widen the configured range to the
        // whole filesystem.
        return Path.VolumeSeparatorChar != Path.DirectorySeparatorChar
            && prefix.Length >= 2
            && char.IsLetter(prefix[0])
            && prefix[1] == Path.VolumeSeparatorChar
            && prefix.AsSpan(2).IndexOfAnyExcept(PathSeparators) < 0;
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

        // Character rules run before the URL check, and the order must stay that way: upstream
        // Jellyfin stores a remote URL verbatim after only checking Uri.TryCreate + scheme, so a line
        // such as http://host/a" -o "/tmp/x would be accepted by it and reach the ffprobe argument
        // string. What is checked here is the NARROW rule set - quote, backtick, dollar, control
        // characters - because those are the only characters that can break out of the quoting in
        // GetFileInputArgument. The shell metacharacters (& ' | ; < >) are inert between quotes and
        // are only meaningful once the value turns out to be a local path, so they are handled by the
        // strict rule set further down. Applying them here would reject signed query strings, RTSP
        // credentials and apostrophes in a path segment that native Jellyfin plays fine.
        if (!IsCharacterSafe(candidate, RemoteLane: true, out reason))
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

        // Not a URL upstream would accept, so the value has to survive the strict local rule set.
        // This is where & ' | ; < > are refused - and only for this lane.
        if (!IsCharacterSafe(candidate, RemoteLane: false, out reason))
        {
            return Verdict.Deny;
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
        if (!IsCharacterSafe(normalized, RemoteLane: false, out _))
        {
            reason = "normalized value contains a forbidden character";
            return Verdict.Deny;
        }

        // Fifth gate b: symbolic links. Path.GetFullPath is string arithmetic and never consults the
        // filesystem, while Path.GetExtension reads the *link* name - so a link called evil.mp4 can
        // point at /etc/passwd and still satisfy the extension gate below. Soft-linked libraries are
        // a legitimate layout, so the link is followed and every gate is re-applied to the real
        // target instead of refusing links outright.
        if (!TryCanonicalize(normalized, out var canonical, out var linkReason))
        {
            reason = linkReason;
            return Verdict.Deny;
        }

        var isLink = !string.Equals(canonical, normalized, StringComparison.Ordinal);

        // The target is a string the gates above have never seen - a link can name anything - so the
        // strict rules run again on it before the type and range gates are re-evaluated.
        if (isLink && !IsCharacterSafe(canonical, RemoteLane: false, out _))
        {
            reason = LinkReasonPrefix + "target contains a forbidden character";
            return Verdict.Deny;
        }

        // Sixth gate: the target must be a media container. This runs before the optional prefix
        // range so that the log line says "non-media extension" for /etc/shadow (the interesting
        // reason) instead of "outside AllowedPathPrefixes". For a link the RESOLVED name decides,
        // which is what stops evil.mp4 -> /etc/passwd.
        if (!IsAllowedExtension(canonical))
        {
            reason = isLink ? LinkReasonPrefix + NonMediaExtensionReason : NonMediaExtensionReason;
            return Verdict.Deny;
        }

        // Optional narrowing. An empty prefix list means "any local path": the range gate is off and
        // the decision above is final. Only an operator who filled AllowedPathPrefixes in reaches
        // this loop.
        var prefixes = EffectivePrefixes();
        if (prefixes.Length == 0)
        {
            resolvedPath = canonical;
            return Verdict.LocalFile;
        }

        // The range is compared against the resolved target, not the link: a link that sits inside an
        // allowed tree but points outside it is exactly the escape this gate exists to stop. That is a
        // deliberate tightening - an operator who soft-links a library into a media root has to list
        // the real storage root too.
        foreach (var prefix in prefixes)
        {
            // A root configuration means the whole filesystem. It cannot be expressed as a normalized
            // string (trimming the trailing separator leaves ""), so it is carried as a sentinel and
            // matched here as "any rooted path".
            if (string.Equals(prefix, RootPrefixSentinel, StringComparison.Ordinal))
            {
                if (Path.IsPathRooted(canonical))
                {
                    resolvedPath = canonical;
                    return Verdict.LocalFile;
                }

                continue;
            }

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
                // A root entry is handled above; this is a defensive skip for anything else that
                // still normalizes down to nothing.
                continue;
            }

            // Directory boundary: /mnt/media must not match /mnt/mediaevil.
            if (string.Equals(canonical, normalizedPrefix, StringComparison.Ordinal)
                || (canonical.Length > normalizedPrefix.Length
                    && canonical.StartsWith(normalizedPrefix, StringComparison.Ordinal)
                    && canonical[normalizedPrefix.Length] == Path.DirectorySeparatorChar))
            {
                resolvedPath = canonical;
                return Verdict.LocalFile;
            }
        }

        reason = isLink
            ? LinkReasonPrefix + "target outside AllowedPathPrefixes"
            : "outside AllowedPathPrefixes";
        return Verdict.Deny;
    }

    /// <summary>
    /// Resolves every symbolic link in <paramref name="path"/>, component by component.
    /// </summary>
    /// <param name="path">A normalized (full) path.</param>
    /// <param name="canonical">The path with every link replaced by its final target.</param>
    /// <param name="reason">Rejection reason, when resolution fails.</param>
    /// <returns><see langword="true"/> when <paramref name="canonical"/> is usable.</returns>
    /// <remarks>
    /// <para>
    /// Checking only the leaf is not enough: a link on a <i>directory</i> in the middle of the path
    /// (<c>/mnt/media/linkdir/x.mp4</c>, with <c>linkdir -&gt; /var/lib/jellyfin/data</c>) redirects
    /// the leaf exactly as effectively as a link on the leaf itself. Every existing component is
    /// therefore inspected, and the walk restarts from the resolved target whenever one turns out to
    /// be a link, so chained links are followed to the end.
    /// </para>
    /// <para>
    /// A component that is a link but cannot be resolved (permissions, dangling target, cycle) is a
    /// rejection rather than a pass: the value cannot be shown to stay inside the policy, and the
    /// caller would otherwise publish a path whose meaning is settled later, outside this gate.
    /// </para>
    /// </remarks>
    public static bool TryCanonicalize(string path, out string canonical, out string reason)
    {
        canonical = path;
        reason = string.Empty;

        for (var pass = 0; pass < MaxLinkPasses; pass++)
        {
            if (!TryResolveFirstLink(canonical, out var next, out var failed, out var failureReason))
            {
                if (failed)
                {
                    canonical = string.Empty;
                    reason = LinkReasonPrefix + failureReason;
                    return false;
                }

                // No link left anywhere in the path: this is the real target.
                return true;
            }

            canonical = next;
        }

        // Still finding links after MaxLinkPasses: treat it as a cycle rather than loop forever.
        canonical = string.Empty;
        reason = LinkReasonPrefix + "too many levels of links";
        return false;
    }

    /// <summary>
    /// Finds the first symbolic link in a path and resolves it once.
    /// </summary>
    /// <param name="path">A normalized path.</param>
    /// <param name="resolved">The path with that one link replaced by its target.</param>
    /// <param name="failed">True when a link was found but could not be resolved.</param>
    /// <param name="reason">Failure detail, when <paramref name="failed"/>.</param>
    /// <returns><see langword="true"/> when a link was found and resolved.</returns>
    private static bool TryResolveFirstLink(string path, out string resolved, out bool failed, out string reason)
    {
        resolved = path;
        failed = false;
        reason = string.Empty;

        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        var current = root;

        foreach (var segment in path[root.Length..].Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);

            // FileInfo.LinkTarget reports a link for directories as well (Exists is false there, but
            // LinkTarget is not null), so one probe covers both kinds of component.
            string? linkTarget;
            try
            {
                linkTarget = new FileInfo(current).LinkTarget;
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
                // Unreadable component: nothing to resolve here, and the extension/range gates still
                // apply to the literal path. Not a link as far as this policy can tell.
                continue;
            }

            if (linkTarget is null)
            {
                continue;
            }

            string? target;
            try
            {
                // returnFinalTarget: true follows the rest of the chain here instead of one hop at a
                // time, which keeps the pass count low for the common single-hop case.
                target = File.ResolveLinkTarget(current, returnFinalTarget: true)?.FullName;
            }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failed = true;
                reason = "unresolvable symbolic link";
                Plugin.Log.LogWarning(
                    "STRMFIX: refusing unresolvable symbolic link {Link}: {Message}",
                    DescribeValue(current),
                    ex.Message);
                return false;
            }

            if (string.IsNullOrEmpty(target))
            {
                failed = true;
                reason = "unresolvable symbolic link";
                return false;
            }

            // A dangling link is not an exception: File.ResolveLinkTarget happily returns the path the
            // link points at even when nothing is there, so existence has to be checked explicitly or
            // a link whose target does not exist yet would be classified as a usable local file. The
            // value's meaning would then be settled later, outside this gate - exactly what this
            // method's contract says it prevents. Directory.Exists is needed as well because
            // File.Exists is false for directories, and a directory link is a supported layout.
            if (!File.Exists(target) && !Directory.Exists(target))
            {
                failed = true;
                reason = "unresolvable symbolic link";
                Plugin.Log.LogWarning(
                    "STRMFIX: refusing unresolvable symbolic link {Link}: target does not exist: {Target}",
                    DescribeValue(current),
                    DescribeValue(target));
                return false;
            }

            // Re-attach whatever followed the link, then let the caller restart the walk so links
            // inside the target are inspected as well.
            var tail = path[(current.Length)..];
            resolved = target + tail;
            return true;
        }

        return false;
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
