using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Providers.MediaInfo;
using Microsoft.Extensions.Logging;

namespace StrmLocalPathFix.Patches;

/// <summary>
/// Replaces <c>ProbeProvider.FetchShortcutInfo(BaseItem)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Jellyfin 13 (GHSA-j2hf-x4q5-47j3) only assigns <see cref="BaseItem.ShortcutPath"/> when the first
/// usable line of a .strm file is an absolute URI with an http/https/rtsp/rtp scheme. Anything else is
/// merely logged, leaving whatever stale value is already in the database untouched. That is why
/// existing libraries keep pointing at a dead http proxy forever.
/// </para>
/// <para>
/// This prefix reads the first usable line and asks <see cref="PathPolicy.Classify"/> what to do:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <see cref="PathPolicy.Verdict.Remote"/> - http/https/rtsp/rtp. The original method is allowed to
/// run, so Jellyfin assigns <c>ShortcutPath</c> and builds the remote media source exactly as it
/// does without this plugin.
/// </description></item>
/// <item><description>
/// <see cref="PathPolicy.Verdict.LocalFile"/> - no URI scheme, no quote/shell/redirection
/// characters, an absolute local path with a whitelisted media extension, and - when the optional
/// <see cref="PluginConfiguration.AllowedPathPrefixes"/> is filled in - inside one of those trees.
/// The normalized path is assigned and the original method is skipped.
/// </description></item>
/// <item><description>
/// <see cref="PathPolicy.Verdict.Deny"/> - everything else (file://, ftp://, udp://, rtmp://,
/// traversal, hostile characters, a non-media extension such as <c>/etc/shadow</c>). Logged as
/// <c>STRMFIX: rejected unsafe strm line</c> (or <c>STRMFIX: rejected non-media extension</c>) and
/// the original method is skipped, so the stale database value is left untouched exactly like stock
/// Jellyfin does.
/// </description></item>
/// </list>
/// <para>
/// The same predicate is applied again in <see cref="BaseItemPatch"/> (defence in depth): if another
/// plugin or a future code path manages to set <c>ShortcutPath</c> to something hostile, the postfix
/// still refuses to publish it. This class never writes to the .strm file - it only reads it.
/// </para>
/// </remarks>
[HarmonyPatch]
internal static class ProbeProviderPatch
{
    /// <summary>
    /// Resolves the patched method. Also used by verify.sh to assert the patch target exists.
    /// </summary>
    /// <returns>The method, or null when the running Jellyfin build does not expose it.</returns>
    public static MethodBase? TargetMethod()
    {
        return AccessTools.Method(typeof(ProbeProvider), "FetchShortcutInfo", new[] { typeof(BaseItem) });
    }

    /// <summary>
    /// Reads the first usable line of the .strm file and stores it, but only when it passes
    /// <see cref="PathPolicy"/>.
    /// </summary>
    /// <param name="item">The shortcut item being probed.</param>
    /// <returns>False to skip the original implementation.</returns>
    [HarmonyPrefix]
    public static bool Prefix(BaseItem item)
    {
        try
        {
            if (!Plugin.IsEnabled)
            {
                return true;
            }

            if (item is null || string.IsNullOrWhiteSpace(item.Path))
            {
                return true;
            }

            var path = item.Path;
            if (!File.Exists(path))
            {
                // Missing file: let the original method reproduce the stock behaviour and logging.
                return true;
            }

            string? shortcutPath = null;
            foreach (var rawLine in File.ReadAllLines(path))
            {
                var line = NormalizeStrmLine(rawLine);
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (line.StartsWith('#'))
                {
                    continue;
                }

                shortcutPath = line;
                break;
            }

            if (shortcutPath is null)
            {
                // Empty/comment-only .strm: fall through so Jellyfin logs it as it always did.
                return true;
            }

            // GHSA-j2hf-x4q5-47j3: the value ends up inside a single ffprobe argument string and,
            // for ?static=true, inside PhysicalFileResult. Never store anything that is not a
            // verified local path under the configured allow-list.
            switch (PathPolicy.Classify(shortcutPath, out var resolvedPath, out var reason))
            {
                case PathPolicy.Verdict.Remote:
                    // http/https/rtsp/rtp: stock Jellyfin supports these natively. Hand the item
                    // back untouched - the original method assigns ShortcutPath and the http/rtsp
                    // media source exactly as it always did. The plugin must not take this away.
                    if (Plugin.Instance?.Configuration?.VerboseLogging == true)
                    {
                        Plugin.Log.LogInformation(
                            "STRMFIX shortcut (remote, handled by Jellyfin): {File} -> {Path}",
                            path,
                            PathPolicy.DescribeValue(shortcutPath));
                    }

                    return true;

                case PathPolicy.Verdict.Deny:
                    if (string.Equals(reason, PathPolicy.NonMediaExtensionReason, StringComparison.Ordinal))
                    {
                        Plugin.Log.LogWarning(
                            "STRMFIX: rejected non-media extension: {File}: {Value}",
                            path,
                            PathPolicy.DescribeValue(shortcutPath));
                    }
                    else
                    {
                        Plugin.Log.LogWarning(
                            "STRMFIX: rejected unsafe strm line: {File}: {Reason}: {Value}",
                            path,
                            reason,
                            PathPolicy.DescribeValue(shortcutPath));
                    }

                    // Skip the original: it would log its own warning and we must not let a stale
                    // value from the database be re-published either. ShortcutPath is left untouched.
                    return false;

                default:
                    item.ShortcutPath = resolvedPath;

                    if (Plugin.Instance?.Configuration?.VerboseLogging == true)
                    {
                        Plugin.Log.LogInformation("STRMFIX shortcut: {File} -> {Path}", path, resolvedPath);
                    }

                    // Skip the original: it would reject everything that is not a remote URI and
                    // would leave ShortcutPath untouched (or, worse, keep the stale http://127.0.0.1
                    // value).
                    return false;
            }
        }
        catch (Exception ex)
        {
            // Falling back to the stock method keeps the server alive and behaves exactly like
            // upstream Jellyfin for this item.
            Plugin.Log.LogError(ex, "STRMFIX FAILED: ProbeProvider.FetchShortcutInfo: {Message}", ex.Message);
            return true;
        }
    }

    /// <summary>
    /// Mirrors <c>ProbeProvider.NormalizeStrmLine</c> (private in Jellyfin): strips tabs, CR, LF and trims.
    /// </summary>
    /// <param name="line">Raw line.</param>
    /// <returns>Normalized line.</returns>
    private static string NormalizeStrmLine(string line)
    {
        return line
            .Replace("\t", string.Empty, StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Trim();
    }
}
