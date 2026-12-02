using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace StrmLocalPathFix;

/// <summary>
/// Hosted service that installs the Harmony patches once the server host starts.
/// </summary>
public sealed class StrmFixService : IHostedService
{
    private readonly ILoggerFactory _loggerFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="StrmFixService"/> class.
    /// </summary>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    public StrmFixService(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var log = _loggerFactory.CreateLogger("StrmLocalPathFix");

            // targetAbi in meta.json is a *minimum* version: Jellyfin 14.x will still load this
            // assembly. Every patched method is a private implementation detail that a future
            // release may rename, and a partially applied patch set is worse than no patch at all,
            // so refuse anything that is not the supported major version - and refuse it before
            // 0Harmony is even loaded, so an unsupported server is left completely untouched.
            // Nothing reachable from here references a HarmonyLib type.
            if (!CheckServerVersion(log))
            {
                return Task.CompletedTask;
            }

            // This MUST run before StrmFixPatcher.Apply is JIT-compiled. Apply's method body
            // references HarmonyLib types, so the JIT resolves 0Harmony the moment Apply is
            // compiled - which happens before any line inside it could bootstrap Harmony.
            // This method references no Harmony type, so calling it first is safe.
            if (!HarmonyBootstrap.EnsureLoaded())
            {
                const string BootstrapStatus = "patches rolled back, plugin inactive: "
                    + "0Harmony could not be loaded into a non-collectible context";
                PluginHealth.Set(BootstrapStatus, false);
                log.LogError("STRMFIX DEGRADED: {Status} ({State})", BootstrapStatus, HarmonyBootstrap.Describe());
                return Task.CompletedTask;
            }

            log.LogInformation("STRMFIX bootstrap: 0Harmony {State}", HarmonyBootstrap.Describe());

            StrmFixPatcher.Apply(log);
        }
        catch (Exception ex)
        {
            // A patch failure must degrade to stock Jellyfin behaviour, never block startup.
            try
            {
                PluginHealth.Set("patches rolled back, plugin inactive: " + ex.Message, false);
                _loggerFactory.CreateLogger("StrmLocalPathFix")
                    .LogError(ex, "STRMFIX DEGRADED: {Status}", "patches rolled back, plugin inactive: " + ex.Message);
            }
            catch (Exception)
            {
                // ignored
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        // Patches are permanent for the lifetime of the process; nothing to unwind.
        return Task.CompletedTask;
    }

    /// <summary>
    /// Refuses to patch an unsupported Jellyfin major version.
    /// </summary>
    /// <param name="log">Logger to use.</param>
    /// <returns><see langword="true"/> when the running server is supported.</returns>
    private static bool CheckServerVersion(ILogger log)
    {
        if (!ServerVersion.TryGet(out var version, out var source))
        {
            // Unknown is treated as unsupported: without a version there is no evidence that the
            // private methods this plugin patches still exist.
            const string UnknownStatus = "patches rolled back, plugin inactive: unsupported server version unknown (server assembly not found)";
            PluginHealth.Set(UnknownStatus, false);
            log.LogError("STRMFIX DEGRADED: {Status}", UnknownStatus);
            return false;
        }

        if (!ServerVersion.IsSupported(version))
        {
            var status = "patches rolled back, plugin inactive: unsupported server version " + version
                + " (from " + source + "; this build supports " + ServerVersion.SupportedMajor + ".x)";
            PluginHealth.Set(status, false);
            log.LogError("STRMFIX DEGRADED: {Status}", status);
            return false;
        }

        log.LogInformation("STRMFIX server version: {Version} ({Assembly})", version, source);
        return true;
    }
}
