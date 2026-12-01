using System;
using System.Collections.Generic;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace StrmLocalPathFix;

/// <summary>
/// The plugin entry point. Implements <see cref="IHasWebPages"/> so the dashboard can host the
/// configuration page (<c>Configuration/config.html</c>) the same way an official plugin does.
/// </summary>
public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// The fixed plugin id. Must never change, or Jellyfin will treat upgrades as a different plugin.
    /// </summary>
    public static readonly Guid PluginId = new("9b0f4a52-1c6d-4f7e-9a3b-2d8c5e71b4a6");

    private static ILogger _log = NullLogger.Instance;

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Instance of the <see cref="IApplicationPaths"/> interface.</param>
    /// <param name="xmlSerializer">Instance of the <see cref="IXmlSerializer"/> interface.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>
    /// Gets the current plugin instance, if it has been constructed yet.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "StrmLocalPathFix";

    /// <inheritdoc />
    public override Guid Id => PluginId;

    /// <inheritdoc />
    public override string Description =>
        "Strm local path support: allows .strm files to point at local absolute paths and exposes " +
        "them as File:// media sources again (Jellyfin 13 hardened this away in GHSA-j2hf-x4q5-47j3).";

    /// <summary>
    /// Declares the dashboard configuration page served at
    /// <c>GET /web/ConfigurationPage?name=StrmLocalPathFix</c>.
    /// </summary>
    /// <remarks>
    /// <c>EmbeddedResourcePath</c> is the manifest resource name, which is the project root namespace
    /// plus the item path, not the path on disk. Use the namespace rather than a literal so a rename
    /// cannot silently 404 the page.
    /// </remarks>
    /// <returns>The pages contributed by this plugin.</returns>
    public IEnumerable<PluginPageInfo> GetPages() =>
        new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.config.html",
            },
        };

    /// <summary>
    /// Gets or sets the logger shared with the Harmony patches. Set by <see cref="StrmFixService"/>
    /// once the host starts; falls back to a no-op logger so the patches never throw on logging.
    /// </summary>
    public static ILogger Log
    {
        get => _log;
        set => _log = value ?? NullLogger.Instance;
    }

    /// <summary>
    /// Gets a value indicating whether patching is currently enabled by configuration.
    /// </summary>
    public static bool IsEnabled
    {
        get
        {
            try
            {
                return Instance?.Configuration?.Enabled ?? true;
            }
            catch (Exception)
            {
                // A broken/missing config file must never disable the fix or crash the server.
                return true;
            }
        }
    }
}
