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
    /// Gets a value indicating whether both Harmony patches are installed and the running server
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
