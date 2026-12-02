using System;
using System.Reflection;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Providers.MediaInfo;
using Microsoft.Extensions.Logging;

namespace StrmLocalPathFix.Patches;

/// <summary>
/// Repairs stale <c>IsShortcut == false</c> rows for .strm files before
/// <c>FFProbeVideoInfo.GetMediaInfo</c> reads that flag.
/// </summary>
/// <remarks>
/// <para>
/// <b>The bug.</b> Jellyfin only reads the .strm file when the item already carries
/// <c>IsShortcut == true</c>. <c>IsShortcut</c> is assigned in exactly one place,
/// <c>BaseVideoResolver.SetVideoType</c>, and only while an item is being resolved for the first time.
/// <c>Video.RefreshMetadataForOwnedVideo</c> takes a different branch for an item that already exists
/// in the database (<c>GetItemById(id) is Video</c>): it refreshes that row in place and never
/// resolves it again. A row that entered the database without the flag - a library migrated from an
/// older server, or one whose .strm was added after the row was created - therefore keeps
/// <c>IsShortcut == false</c> forever. Its <c>ShortcutPath</c> stays empty,
/// <c>BaseItem.GetVersionInfo</c> never rewrites <c>MediaSourceInfo.Path</c>, and the client is handed
/// the .strm text as if it were a media file.
/// </para>
/// <para>
/// <b>Why additional parts are hit hardest.</b> Additional parts (CD1/CD2/CD3...) are persisted as
/// <see cref="Video"/> rows that hang off the movie through <c>OwnerId</c>. The movie itself is
/// re-resolved by the normal scan and ends up with <c>IsShortcut == true</c>, while the part rows are
/// only ever refreshed in place, so they stay at <c>false</c>. The result is a movie that plays while
/// its second and third discs do not.
/// </para>
/// <para>
/// <b>Why this method, and why a prefix.</b> The flag is consumed inside
/// <c>FFProbeVideoInfo.GetMediaInfo</c> itself, which is the first thing that reads it: the method
/// branches on <c>video.IsShortcut</c> to choose between the probed .strm and the real media file. A
/// prefix therefore runs before that decision and can repair the row in place; the original body then
/// probes the real target file, so the item gains genuine <c>MediaStreams</c>, <c>RunTimeTicks</c> and
/// <c>Size</c> instead of being patched up afterwards. A postfix would be too late, and the
/// neighbouring generic entry points are not usable - see the next paragraph.
/// </para>
/// <para>
/// <b>Why not patch <c>ProbeProvider.FetchVideoInfo&lt;T&gt;</c>.</b> That was the original plan and it
/// does not work on this runtime. Harmony 2.4.3 cannot patch an open generic method definition
/// (<c>PatchClassProcessor.Patch()</c> throws <c>NotSupportedException</c>), and when the closed
/// instantiations are patched instead the binding is broken: a direct call to the patched generic
/// method does not reach the prefix at all, while a reflective call reaches it with every argument
/// <c>null</c>. Both were measured against Jellyfin 13 on .NET 10. The non-generic
/// <c>GetMediaInfo</c> binds correctly - the prefix receives the live <see cref="Video"/> instance and
/// its mutations are visible to the original body - so this patch anchors there.
/// </para>
/// <para>
/// <b>Persistence.</b> <c>IsShortcut</c> and <c>ShortcutPath</c> are plain properties of
/// <see cref="BaseItem"/> - neither is decorated with <c>JsonIgnore</c> - so both are part of the
/// serialized item payload. The metadata refresh saves the very object this prefix mutates
/// (<c>MetadataService.RefreshMetadata</c> runs the providers first and then <c>SaveItemAsync</c> -&gt;
/// <c>BaseItem.UpdateToRepositoryAsync</c> -&gt; <c>IItemPersistenceService.SaveItems</c>), so the
/// repaired values land in the database without an extra write. Adding an explicit
/// <c>UpdateToRepositoryAsync</c> here would be wrong: it would re-enter the metadata refresh from
/// inside it.
/// </para>
/// <para>
/// <b>Safety.</b> This prefix never widens what Jellyfin is willing to play. The line still goes
/// through <see cref="PathPolicy.Classify"/>: a local path must be absolute, carry a media extension
/// and survive the character and symlink checks; a remote URI is left to the stock code; anything
/// else is logged and dropped. The .strm file is only read.
/// </para>
/// </remarks>
[HarmonyPatch]
internal static class StaleShortcutRepairPatch
{
    /// <summary>
    /// The single method this patch attaches to.
    /// </summary>
    /// <returns><c>FFProbeVideoInfo.GetMediaInfo(Video, CancellationToken)</c>, or null when the
    /// running Jellyfin build does not expose it.</returns>
    public static MethodBase? TargetMethod() =>
        AccessTools.Method(
            typeof(FFProbeVideoInfo),
            "GetMediaInfo",
            new[] { typeof(Video), typeof(System.Threading.CancellationToken) });

    /// <summary>
    /// Sets <c>IsShortcut</c> and <c>ShortcutPath</c> on a stale .strm row before the original method
    /// inspects them.
    /// </summary>
    /// <param name="item">The video being probed.</param>
    /// <remarks>
    /// Returns nothing, so the original method always runs. Every decision about what is playable is
    /// left to the stock implementation and to <see cref="PathPolicy"/>; this prefix only repairs the
    /// flag that the stock implementation forgot to maintain.
    /// </remarks>
    [HarmonyPrefix]
    public static void Prefix(Video item)
    {
        try
        {
            if (item is null || !Plugin.IsEnabled)
            {
                return;
            }

            var configuration = Plugin.Instance?.Configuration;
            if (configuration is not null && !configuration.RepairStaleShortcutItems)
            {
                return;
            }

            // Only stale rows: a correctly resolved shortcut is left completely alone, and a non-.strm
            // item has nothing to do with this plugin.
            if (item.IsShortcut || string.IsNullOrWhiteSpace(item.Path))
            {
                return;
            }

            var strmPath = item.Path;
            if (!strmPath.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var line = StrmLine.ReadFirstUsableLine(strmPath);
            if (line is null)
            {
                // Missing, empty or comment-only .strm: leave the row exactly as stock Jellyfin would.
                return;
            }

            switch (PathPolicy.Classify(line, out var resolvedPath, out var reason))
            {
                case PathPolicy.Verdict.LocalFile:
                    item.ShortcutPath = resolvedPath;
                    item.IsShortcut = true;

                    if (configuration?.VerboseLogging == true)
                    {
                        Plugin.Log.LogInformation(
                            "STRMFIX stale shortcut repaired: {File} -> {Path}",
                            strmPath,
                            resolvedPath);
                    }

                    break;

                case PathPolicy.Verdict.Remote:
                    // http/https/rtsp/rtp. Stock Jellyfin handles these itself once IsShortcut is set,
                    // but a remote line is not what this repair exists for: leave the row untouched so
                    // the plugin never changes the behaviour of a working remote entry.
                    return;

                default:
                    // A stale row whose target is hostile or not a media file. Do not flip the flag:
                    // that would let the stock path read the line into ShortcutPath and hand it to
                    // ffprobe. BaseItemPatch would reject it too, but not publishing it at all is
                    // simpler to reason about.
                    Plugin.Log.LogWarning(
                        "STRMFIX: stale .strm row rejected: {File}: {Reason}: {Value}",
                        strmPath,
                        reason,
                        PathPolicy.DescribeValue(line));
                    return;
            }
        }
        catch (Exception ex)
        {
            // Never break the provider chain: an unrepaired row behaves exactly like stock Jellyfin.
            Plugin.Log.LogError(ex, "STRMFIX FAILED: FFProbeVideoInfo.GetMediaInfo: {Message}", ex.Message);
        }
    }
}
