using System;
using System.Linq;
using System.Reflection;

namespace StrmLocalPathFix;

/// <summary>
/// Detects the running Jellyfin server version and decides whether the patches may be installed.
/// </summary>
/// <remarks>
/// <para>
/// <c>meta.json</c>'s <c>targetAbi</c> is a <b>minimum</b> version, not a range: Jellyfin loads the
/// plugin on every newer server too. The two patched methods are private implementation details, so
/// a future release can rename or change them and <c>TargetMethod()</c> would silently return null.
/// The plugin therefore refuses to patch anything that is not a 13.x server - doing nothing is safe,
/// a half-applied patch is not.
/// </para>
/// <para>
/// There is no compile-time reference to the server, so the version is read from a loaded assembly
/// by simple name. The candidates are ordered from most to least specific:
/// <c>jellyfin</c> (the entry assembly, simple name is lower case, 13.0.0.0),
/// <c>Jellyfin.Server.Implementations</c> and <c>Emby.Server.Implementations</c> (both share the
/// server version and are always loaded before plugins run).
/// </para>
/// </remarks>
internal static class ServerVersion
{
    /// <summary>
    /// The major version this build of the plugin is written against.
    /// </summary>
    public const int SupportedMajor = 13;

    /// <summary>
    /// Gets or sets a test seam that replaces the detected server version.
    /// </summary>
    /// <remarks>
    /// Always <see langword="null"/> in production; only the regression harness sets it so the
    /// version gate can be exercised without a second Jellyfin build.
    /// </remarks>
    internal static Version? VersionOverride { get; set; }

    /// <summary>
    /// Tries to read the running server version.
    /// </summary>
    /// <param name="version">Detected version, when found.</param>
    /// <param name="source">Assembly the version came from, for the log line.</param>
    /// <returns><see langword="true"/> when a version was detected.</returns>
    public static bool TryGet(out Version? version, out string source)
    {
        if (VersionOverride is not null)
        {
            version = VersionOverride;
            source = "test override";
            return true;
        }

        var assembly = FindAssembly("jellyfin")
            ?? FindAssembly("Jellyfin.Server.Implementations")
            ?? FindAssembly("Emby.Server.Implementations")
            ?? FindAssembly("Jellyfin.Server");

        version = assembly?.GetName().Version;
        source = assembly?.GetName().Name ?? "not found";
        return version is not null;
    }

    /// <summary>
    /// Decides whether the detected version is a supported 13.x server.
    /// </summary>
    /// <param name="version">Detected version.</param>
    /// <returns><see langword="true"/> when the major version matches.</returns>
    public static bool IsSupported(Version? version) => version is not null && version.Major == SupportedMajor;

    private static Assembly? FindAssembly(string simpleName)
    {
        // Loaded assemblies first: this never triggers a load and covers the normal startup path.
        var loaded = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));
        if (loaded is not null)
        {
            return loaded;
        }

        // A plugin can be constructed before every server assembly is touched; try a normal load by
        // name (resolved from the server's own directory) and give up quietly if that fails.
        try
        {
            return Assembly.Load(new AssemblyName(simpleName));
        }
#pragma warning disable CA1031 // Version probing must never break startup.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }
}
