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
    /// Gets or sets the only directory trees a .strm file may point at.
    /// </summary>
    /// <remarks>
    /// A value is accepted only when, after <see cref="System.IO.Path.GetFullPath(string)"/> (which
    /// collapses <c>..</c>), it equals one of these prefixes or lives below it on a directory
    /// boundary. The default matches the only tree used by this deployment; an empty or missing
    /// value falls back to the same default rather than allowing everything. This is the allow-list
    /// that replaces Jellyfin's removed "remote URI only" restriction (GHSA-j2hf-x4q5-47j3), so it
    /// must stay narrow.
    /// </remarks>
    public string[] AllowedPathPrefixes { get; set; } = { PathPolicy.DefaultPrefix };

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
