using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Microsoft.Extensions.Logging;
using StrmLocalPathFix.Patches;

namespace StrmLocalPathFix;

/// <summary>
/// Applies the Harmony patches atomically: either both are installed, or neither is.
/// </summary>
/// <remarks>
/// <para>
/// <c>Harmony.PatchAll(Assembly)</c> aborts on the first exception and would silently skip every
/// patch class after it, so each class is processed individually. Each class is also checked against
/// <c>Harmony.GetPatchInfo</c> so a repeated call is harmless while an explicit <c>UnpatchAll</c> is
/// repaired instead of being reported as "already installed".
/// </para>
/// <para>
/// <b>Atomicity is a correctness requirement, not a nicety.</b> With only
/// <see cref="ProbeProviderPatch"/> installed, <c>ShortcutPath</c> is rewritten to a local .mp4 but
/// upstream still refuses to rewrite <c>MediaSourceInfo.Path</c> for a File protocol target, so the
/// client is handed the .strm text instead of a playable source - strictly worse than stock Jellyfin
/// and very hard to diagnose. Therefore: patch the first, patch the second, and on any failure call
/// <c>UnpatchAll</c> so the process is left in a fully stock state, then emit exactly one
/// <c>STRMFIX DEGRADED:</c> error line.
/// </para>
/// <para>
/// <c>STRMFIX DEGRADED:</c> is the single greppable signal that the plugin is not doing anything;
/// <c>STRMFIX ACTIVE:</c> is its counterpart.
/// </para>
/// </remarks>
internal static class StrmFixPatcher
{
    private const string HarmonyId = "com.strmfix.localpath";

    private static Harmony? _harmony;

    /// <summary>
    /// Installs both patches or none. Never throws.
    /// </summary>
    /// <param name="log">Logger to use.</param>
    /// <remarks>
    /// This method references HarmonyLib types in its body, so the runtime resolves 0Harmony while
    /// JIT-compiling it. Callers MUST have run <see cref="HarmonyBootstrap.EnsureLoaded"/> first;
    /// the check below is only a safety net and cannot rescue a compile-time resolution failure.
    /// The server-version gate lives in <see cref="StrmFixService.StartAsync"/> so that this method
    /// stays callable from the test harness without a Jellyfin host.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Apply(ILogger log)
    {
        Plugin.Log = log;

        // Harmony must live outside Jellyfin's collectible plugin load context; see HarmonyBootstrap.
        if (!HarmonyBootstrap.EnsureLoaded())
        {
            Degrade(log, "0Harmony could not be loaded into a non-collectible context (" + HarmonyBootstrap.Describe() + ")", null);
            return;
        }

        // StartAsync already reported this at Information level; here it is only a safety net.
        log.LogDebug("STRMFIX bootstrap: 0Harmony {State}", HarmonyBootstrap.Describe());

        try
        {
            _harmony ??= new Harmony(HarmonyId);
        }
        catch (Exception ex)
        {
            Degrade(log, "Harmony init: " + ex.Message, ex);
            return;
        }

        // Order matters: ProbeProviderPatch fills ShortcutPath, BaseItemPatch consumes it. If the
        // consumer cannot be installed, the producer must not stay installed either.
        if (!PatchOne(_harmony, typeof(ProbeProviderPatch), log))
        {
            Degrade(log, "patches rolled back, plugin inactive: ProbeProvider.FetchShortcutInfo could not be patched", null);
            return;
        }

        if (!PatchOne(_harmony, typeof(BaseItemPatch), log))
        {
            Degrade(log, "patches rolled back, plugin inactive: BaseItem.GetVersionInfo could not be patched", null);
            return;
        }

        const string Status = "active: both patches installed";
        PluginHealth.Set(Status, true);
        log.LogInformation("STRMFIX ACTIVE: {Status}", Status);
    }

    /// <summary>
    /// Removes every patch owned by this plugin and records the degraded state.
    /// </summary>
    /// <param name="log">Logger to use.</param>
    /// <param name="status">Human readable reason, stored on the plugin configuration.</param>
    /// <param name="exception">Optional underlying exception.</param>
    private static void Degrade(ILogger log, string status, Exception? exception)
    {
        if (_harmony is not null)
        {
            try
            {
                // UnpatchAll is idempotent and also cleans up a patch class that failed halfway
                // through PatchClassProcessor.Patch(), which is exactly the half-applied state this
                // method exists to prevent.
                _harmony.UnpatchAll(HarmonyId);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "STRMFIX FAILED: rollback: {Message}", ex.Message);
            }
        }

        PluginHealth.Set(status, false);

        if (exception is null)
        {
            log.LogError("STRMFIX DEGRADED: {Status}", status);
        }
        else
        {
            log.LogError(exception, "STRMFIX DEGRADED: {Status}", status);
        }
    }

    /// <summary>
    /// Installs one patch class.
    /// </summary>
    /// <param name="harmony">Harmony instance owning the patch.</param>
    /// <param name="patchType">Patch class to install.</param>
    /// <param name="log">Logger to use.</param>
    /// <returns><see langword="true"/> when the patch is installed (now or previously).</returns>
    private static bool PatchOne(Harmony harmony, Type patchType, ILogger log)
    {
        var label = Label(patchType);

        try
        {
            // Resolve the target first: this turns a missing/renamed method into the single
            // actionable "STRMFIX FAILED" line instead of an opaque HarmonyException.
            var target = patchType
                .GetMethod("TargetMethod", BindingFlags.Public | BindingFlags.Static)
                ?.Invoke(null, null) as MethodBase;

            if (target is null)
            {
                log.LogError("STRMFIX FAILED: {Target}: TargetMethod() returned null", label);
                return false;
            }

            if (IsAlreadyPatched(harmony, target))
            {
                log.LogInformation("STRMFIX patched: {Target} (already present)", label);
                return true;
            }

            var patched = new PatchClassProcessor(harmony, patchType).Patch();
            if (patched is null || patched.Count == 0)
            {
                log.LogError("STRMFIX FAILED: {Target}: Harmony patched 0 methods", label);
                return false;
            }

            log.LogInformation("STRMFIX patched: {Target}", label);
            return true;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "STRMFIX FAILED: {Target}: {Message}", label, ex.Message);
            return false;
        }
    }

    private static string Label(Type patchType)
    {
        if (patchType == typeof(ProbeProviderPatch))
        {
            return "ProbeProvider.FetchShortcutInfo";
        }

        if (patchType == typeof(BaseItemPatch))
        {
            return "BaseItem.GetVersionInfo";
        }

        return patchType.FullName ?? patchType.Name;
    }

    private static bool IsAlreadyPatched(Harmony harmony, MethodBase target)
    {
        var info = Harmony.GetPatchInfo(target);
        if (info is null)
        {
            return false;
        }

        return info.Prefixes.Any(IsOurs)
            || info.Postfixes.Any(IsOurs)
            || info.Transpilers.Any(IsOurs);

        bool IsOurs(Patch patch) => string.Equals(patch.owner, harmony.Id, StringComparison.Ordinal);
    }
}
