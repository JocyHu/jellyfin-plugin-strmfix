using System;
using System.IO;
using System.Reflection;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace StrmLocalPathFix.Patches;

/// <summary>
/// Postfixes <c>BaseItem.GetVersionInfo(bool, BaseItem, MediaSourceType, string)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Even with a correct <see cref="BaseItem.ShortcutPath"/>, Jellyfin 13 refuses to surface a local file
/// as a shortcut source: it computes the protocol of the shortcut target and only rewrites the media
/// source when that protocol is NOT <see cref="MediaProtocol.File"/>. This postfix restores the old
/// behaviour for targets that really are local absolute paths.
/// </para>
/// <para>
/// The postfix only acts on <see cref="PathPolicy.Verdict.LocalFile"/> values. A
/// <see cref="PathPolicy.Verdict.Remote"/> shortcut (http/https/rtsp/rtp) is left completely alone:
/// upstream already produced the correct remote media source for it, and the 8 legacy
/// <c>http://127.0.0.1:18096/...</c> entries must keep working.
/// </para>
/// <para>
/// Defence in depth: the same <see cref="PathPolicy"/> predicate used by
/// <see cref="ProbeProviderPatch"/> is applied here again. If the prefix is bypassed, disabled, or
/// another plugin writes a hostile <c>ShortcutPath</c>, this postfix still refuses to publish it, so
/// nothing dangerous can reach ffprobe or <c>PhysicalFileResult</c> through this path.
/// </para>
/// </remarks>
[HarmonyPatch]
internal static class BaseItemPatch
{
    /// <summary>
    /// Resolves the patched method. Also used by verify.sh to assert the patch target exists.
    /// </summary>
    /// <returns>The method, or null when the running Jellyfin build does not expose it.</returns>
    public static MethodBase? TargetMethod()
    {
        return AccessTools.Method(
            typeof(BaseItem),
            "GetVersionInfo",
            new[] { typeof(bool), typeof(BaseItem), typeof(MediaSourceType), typeof(string) });
    }

    /// <summary>
    /// Rewrites the produced media source so the .strm resolves to its local target file.
    /// </summary>
    /// <param name="item">The item the media source was built for.</param>
    /// <param name="__result">The media source produced by the original method.</param>
    [HarmonyPostfix]
    public static void Postfix(BaseItem item, ref MediaSourceInfo? __result)
    {
        try
        {
            if (!Plugin.IsEnabled)
            {
                return;
            }

            if (__result is null || item is not Video video)
            {
                return;
            }

            var shortcutPath = video.ShortcutPath;
            if (string.IsNullOrWhiteSpace(shortcutPath))
            {
                // Fallback for a stale row whose IsShortcut never got repaired: ProbeProvider's prefix
                // is the primary fix, but a refresh path that skips FetchVideoInfo (or a plugin that
                // ran before this one) can still hand us a .strm item with the flag unset. Reading the
                // file once more here keeps the .strm text from being published as a media source,
                // which is the one outcome this plugin must never allow.
                if (!video.IsShortcut && IsStrmPath(video.Path))
                {
                    shortcutPath = StrmLine.ReadFirstUsableLine(video.Path);
                }

                if (string.IsNullOrWhiteSpace(shortcutPath))
                {
                    return;
                }
            }
            else if (!video.IsShortcut)
            {
                // A stale ShortcutPath on an item that stock Jellyfin considers "not a shortcut": it
                // is never consumed by the original method, so it cannot be published from here
                // either. Leave it alone.
                return;
            }

            switch (PathPolicy.Classify(shortcutPath, out var resolvedPath, out var reason))
            {
                case PathPolicy.Verdict.Remote:
                    // http/https/rtsp/rtp: upstream already rewrote the media source correctly
                    // (Protocol != File, IsRemote). Interfering here would turn a working remote
                    // stream into a local file lookup, so do nothing at all - no log noise either,
                    // because this is a supported, expected case for the 8 legacy .strm entries.
                    return;

                case PathPolicy.Verdict.Deny:
                    // Defence in depth: the prefix normally guarantees this, but a different plugin
                    // (or a future Jellyfin code path) could set ShortcutPath directly. Never
                    // publish it.
                    if (string.Equals(reason, PathPolicy.NonMediaExtensionReason, StringComparison.Ordinal))
                    {
                        Plugin.Log.LogWarning(
                            "STRMFIX: rejected non-media extension: {File}: {Value}",
                            item.Path,
                            PathPolicy.DescribeValue(shortcutPath));
                    }
                    else
                    {
                        Plugin.Log.LogWarning(
                            "STRMFIX: rejected unsafe shortcut path: {File}: {Reason}: {Value}",
                            item.Path,
                            reason,
                            PathPolicy.DescribeValue(shortcutPath));
                    }

                    return;
            }

            // Existence is a display concern, not a security one: the path already passed the
            // extension whitelist, the allowed prefixes and the symbolic link check above. Waiting
            // for the file to appear (a FUSE cloud mount can lag minutes behind the download) would
            // leave the item on the .strm text with no container, no streams and no size.
            if (Plugin.Instance?.Configuration?.RequireExistingTarget == true && !File.Exists(resolvedPath))
            {
                return;
            }

            var extension = Path.GetExtension(resolvedPath);

            // Best effort only. A target that is not stat-able right now (not yet visible, a
            // directory, a permission problem) still gets its path published; the size is simply
            // left as upstream reported it instead of being invented as 0.
            long? size = null;
            try
            {
                size = new FileInfo(resolvedPath).Length;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug(ex, "STRMFIX: stat failed, publishing path without size: {Path}", resolvedPath);
            }

            __result.Path = resolvedPath;
            __result.Protocol = MediaProtocol.File;
            __result.IsRemote = false;

            if (size.HasValue)
            {
                __result.Size = size.Value;
            }

            // The stock code derives Container from item.Path, which for a shortcut is "strm".
            if (extension.Length > 1)
            {
                __result.Container = extension.TrimStart('.').ToLowerInvariant();
            }

            // The original method ended with two overwrites:
            //   info.SupportsDirectStream = MediaSourceManager.SupportsDirectStream(info.Path, info.Protocol);
            //   if (video.VideoType != VideoType.VideoFile) info.SupportsDirectStream = false;
            // Both ran against the .strm path, so their result is meaningless here. The postfix runs
            // last, so setting the flags afterwards is sufficient.
            __result.SupportsDirectStream = true;

            if (__result.VideoType is null)
            {
                __result.VideoType = VideoType.VideoFile;
            }

            if (Plugin.Instance?.Configuration?.VerboseLogging == true)
            {
                Plugin.Log.LogInformation(
                    "STRMFIX media source: {File} -> {Path} ({Size} bytes)",
                    item.Path,
                    resolvedPath,
                    size?.ToString() ?? "unknown");
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError(ex, "STRMFIX FAILED: BaseItem.GetVersionInfo: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Returns whether a path names a .strm file.
    /// </summary>
    /// <param name="path">Item path, possibly null.</param>
    /// <returns><see langword="true"/> for a .strm path.</returns>
    private static bool IsStrmPath(string? path)
    {
        return !string.IsNullOrWhiteSpace(path)
            && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase);
    }
}
