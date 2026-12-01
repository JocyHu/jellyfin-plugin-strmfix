using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace StrmLocalPathFix;

/// <summary>
/// Loads <c>0Harmony.dll</c> into the default (non-collectible) load context.
/// </summary>
/// <remarks>
/// <para>
/// Jellyfin loads every plugin assembly into <c>Emby.Server.Implementations.Plugins.PluginLoadContext</c>,
/// which is created with <c>base(isCollectible: true)</c>. Harmony's runtime IL generation resolves
/// its own types by name via <see cref="Assembly.GetType(string)"/>; the CLR refuses to resolve a name
/// to a collectible assembly, so patching fails with
/// <c>NotSupportedException: Resolving to a collectible assembly is not supported</c> when Harmony
/// itself lives inside that context.
/// </para>
/// <para>
/// Two things therefore have to be true: Harmony must not be listed in the plugin manifest's
/// <c>assemblies</c> whitelist (so Jellyfin never loads it into the collectible context), and the
/// plugin must load it into <see cref="AssemblyLoadContext.Default"/> itself, which this type does.
/// </para>
/// <para>
/// This type deliberately references no Harmony type: it has to run before anything JITs a method
/// body that touches <c>HarmonyLib</c>.
/// </para>
/// </remarks>
internal static class HarmonyBootstrap
{
    private const string HarmonyAssemblyName = "0Harmony";

    private static int _initialized;

    /// <summary>
    /// Ensures a non-collectible copy of Harmony is loaded. Never throws.
    /// </summary>
    /// <returns><see langword="true"/> when a usable Harmony assembly is available.</returns>
    public static bool EnsureLoaded()
    {
        try
        {
            if (FindUsable() is not null)
            {
                return true;
            }

            var pluginDirectory = Path.GetDirectoryName(typeof(HarmonyBootstrap).Assembly.Location);
            if (string.IsNullOrEmpty(pluginDirectory))
            {
                return false;
            }

            // Belt and braces: any later resolution of "0Harmony" falls back to the plugin folder.
            if (System.Threading.Interlocked.Exchange(ref _initialized, 1) == 0)
            {
                AssemblyLoadContext.Default.Resolving += (context, name) =>
                {
                    if (!string.Equals(name.Name, HarmonyAssemblyName, StringComparison.Ordinal))
                    {
                        return null;
                    }

                    var probe = FindHarmonyFile(pluginDirectory);
                    return probe is null ? null : context.LoadFromAssemblyPath(probe);
                };
            }

            var file = FindHarmonyFile(pluginDirectory);
            if (file is null)
            {
                return false;
            }

            AssemblyLoadContext.Default.LoadFromAssemblyPath(file);
            return FindUsable() is not null;
        }
#pragma warning disable CA1031 // Bootstrap must never take the server down.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the path of the Harmony assembly shipped next to this plugin, if any.
    /// </summary>
    /// <param name="pluginDirectory">The plugin directory.</param>
    /// <returns>The assembly path, or <see langword="null"/>.</returns>
    public static string? FindHarmonyFile(string pluginDirectory)
    {
        var direct = Path.Combine(pluginDirectory, HarmonyAssemblyName + ".dll");
        if (File.Exists(direct))
        {
            return direct;
        }

        // Some packagings nest it one level down; the manifest whitelist keeps it out of Jellyfin's
        // own loader either way.
        try
        {
            return Directory
                .GetFiles(pluginDirectory, HarmonyAssemblyName + ".dll", SearchOption.AllDirectories)
                .FirstOrDefault();
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// Describes where Harmony ended up, for startup diagnostics.
    /// </summary>
    /// <returns>A human readable description.</returns>
    public static string Describe()
    {
        var harmony = FindLoaded();
        if (harmony is null)
        {
            return "not loaded";
        }

        return harmony.IsCollectible
            ? "loaded in a collectible context (patching will fail)"
            : "loaded in a non-collectible context";
    }

    private static Assembly? FindUsable()
    {
        var harmony = FindLoaded();
        return harmony is not null && !harmony.IsCollectible ? harmony : null;
    }

    private static Assembly? FindLoaded()
    {
        return AppDomain.CurrentDomain
            .GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, HarmonyAssemblyName, StringComparison.Ordinal));
    }
}
