namespace StrmLocalPathFix;

/// <summary>
/// Exposes whether the patches are actually installed, without touching any Harmony type.
/// </summary>
/// <remarks>
/// <para>
/// This type deliberately has no dependency on <c>HarmonyLib</c> or on the patch classes: it is read
/// by <see cref="Plugin"/> during and after startup, potentially before Harmony is loaded. Keeping
/// the state here means reading the health flag can never trigger an assembly resolution of
/// 0Harmony.
/// </para>
/// <para>
/// The same information is emitted to the log as exactly one of
/// <c>STRMFIX ACTIVE:</c> (healthy) or <c>STRMFIX DEGRADED:</c> (not healthy). The log line is the
/// operational contract; this property exists so a future plugin page / in-process tooling can read
/// the state without parsing text.
/// </para>
/// </remarks>
public static class PluginHealth
{
    /// <summary>
    /// Gets a value indicating whether both patches are installed and the server version is supported.
    /// </summary>
    public static bool IsHealthy { get; private set; }

    /// <summary>
    /// Gets a human readable description of the current state, including the failure reason.
    /// </summary>
    public static string Status { get; private set; } = "not started";

    /// <summary>
    /// Records a new state.
    /// </summary>
    /// <param name="status">Human readable description.</param>
    /// <param name="healthy">Whether the plugin is fully active.</param>
    internal static void Set(string status, bool healthy)
    {
        Status = status;
        IsHealthy = healthy;
    }
}
