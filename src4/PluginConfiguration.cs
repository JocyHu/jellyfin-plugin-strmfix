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
