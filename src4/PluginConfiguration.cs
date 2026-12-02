using System.Xml.Serialization;
using MediaBrowser.Model.Plugins;

namespace StrmLocalPathFix;

/// <summary>
/// Configuration for <see cref="Plugin"/>.
/// </summary>
public sealed class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether the patch is active.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether every accepted .strm path is logged.
    /// </summary>
    public bool VerboseLogging { get; set; }

    /// <summary>
    /// Optional narrowing of the local lane: when filled in, only absolute paths that live under one
    /// of these directory prefixes (on a directory boundary) are accepted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Empty by default, which means <b>no directory restriction</b>: any absolute local path is
    /// eligible as long as it passes the character rules and carries a media extension. This is the
    /// documented default because the common .strm layout of a NAS library has no single root, and a
    /// hard-coded default root silently produced "silent no video" for every other layout.
    /// </para>
    /// <para>
    /// What keeps that default safe is the extension whitelist (sixth gate in
    /// <see cref="PathPolicy.Classify"/>), not the directory range: a crafted line can only reach a
    /// file whose name ends in a media extension, so the plugin cannot be turned into a generic
    /// file reader. Operators who want the range bounded as well can list their roots here.
    /// </para>
    /// </remarks>
    public string[] AllowedPathPrefixes { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Extra media extensions to accept on top of the built-in whitelist.
    /// </summary>
    /// <remarks>
    /// Entries are case-insensitive and may be written as <c>m2ts</c>, <c>.m2ts</c> or <c>*.m2ts</c>.
    /// The built-in list already covers every container Jellyfin's ffmpeg build can demux, so this is
    /// only needed for an exotic container in a specific library.
    /// </remarks>
    public string[] ExtraAllowedExtensions { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Gets or sets a value indicating whether stale <c>IsShortcut == false</c> rows for .strm files are
    /// repaired while they are being probed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Jellyfin 13 only sets <c>IsShortcut</c> while an item is first resolved, so a row that entered the
    /// database without it (a library migrated from an older server, or an additional part such as
    /// CD2/CD3 that is only ever refreshed in place) keeps the flag unset forever. Such a row is never
    /// treated as a shortcut: its .strm text is handed to the client instead of the target file, and the
    /// item has no media streams, no run time and no size. This switch enables the repair that runs
    /// before the media probe.
    /// </para>
    /// <para>
    /// On by default because a stale row is never playable without it, and the repair can only ever
    /// turn a row into the item its own .strm file already describes. Turning it off restores the
    /// previous behaviour exactly: the plugin then only fixes rows that already carry the flag.
    /// </para>
    /// </remarks>
    public bool RepairStaleShortcutItems { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether a resolved local target must already exist on disk
    /// before the plugin publishes it as the media source. Off by default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Off by default because the target normally lives on a network filesystem. A FUSE mount backed
    /// by a cloud drive (CloudFS / clouddrive2 and similar) can take minutes before a freshly
    /// downloaded file becomes visible to the kernel, and the .strm file is often written by the very
    /// tool that is still moving the file into place. Refusing to publish the path during that window
    /// leaves the item on the .strm text: no container, no streams, no size, so the library lists a
    /// .strm entry and playback fails until Jellyfin re-probes the item. Publishing the path as soon
    /// as it resolves keeps the item correct from the first scan, and playback works the moment the
    /// file appears — no forced refresh required.
    /// </para>
    /// <para>
    /// The cost of the default: when the target is genuinely missing (deleted, renamed, or a typo in
    /// the .strm text) the item still shows the real local path and fails at playback time instead of
    /// falling back to the .strm source. That is a display trade-off, not a security one — the path
    /// must still pass the extension whitelist, the allowed path prefixes and the symbolic link check.
    /// Turn this on to restore the previous behaviour and publish only targets that exist.
    /// </para>
    /// </remarks>
    public bool RequireExistingTarget { get; set; }

    /// <summary>
    /// Gets a value indicating whether every Harmony patch is installed and the running server
    /// version is supported. Exposed for operational checks; not persisted.
    /// </summary>
    [XmlIgnore]
    public bool IsHealthy => PluginHealth.IsHealthy;

    /// <summary>
    /// Gets a human readable status including the failure reason. Exposed for operational checks;
    /// not persisted.
    /// </summary>
    [XmlIgnore]
    public string HealthStatus => PluginHealth.Status;
}
