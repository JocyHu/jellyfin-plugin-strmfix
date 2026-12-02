using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

// The reference assemblies live in the repository's jfbin/ on Windows and /jfbin inside the Linux
// build container. STRMFIX_JFBIN overrides both, which is the convention DEV.md documents for every
// harness here. Hard-coding "/jfbin" made this test unrunnable on Windows: the resolving hook found
// nothing, and the first MediaBrowser.Common reference failed with FileNotFoundException.
var jfbin = Environment.GetEnvironmentVariable("STRMFIX_JFBIN");
if (string.IsNullOrWhiteSpace(jfbin))
{
    jfbin = Directory.Exists("/jfbin") ? "/jfbin" : Path.Combine(RepoRoot(), "jfbin");
}

jfbin = Path.GetFullPath(jfbin);

AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    var c = Path.Combine(jfbin, name.Name + ".dll");
    return File.Exists(c) ? ctx.LoadFromAssemblyPath(c) : null;
};

return Run(jfbin);

// Walks up from bin/<config>/<tfm>/ to the repo root (marked by src4/ or build.ps1).
static string RepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    for (var i = 0; i < 8; i++)
    {
        if (dir is null)
        {
            break;
        }

        if (Directory.Exists(Path.Combine(dir.FullName, "src4"))
            || File.Exists(Path.Combine(dir.FullName, "build.ps1")))
        {
            return dir.FullName;
        }

        dir = dir.Parent;
    }

    return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
}

static int Run(string jfbin)
{
    var dir = Environment.GetEnvironmentVariable("PLUGIN_DIR");
    var failures = 0;
    void Check(string n, object a, object e)
    {
        var ok = Equals(a?.ToString(), e?.ToString());
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {n}: {a} (expected {e})");
        if (!ok) failures++;
    }

    Console.WriteLine($"jfbin      = {jfbin}");
    Console.WriteLine($"plugin dir = {dir}");
    Console.WriteLine("  files: " + string.Join(", ", Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories).Select(f => f.Substring(dir.Length + 1))));

    // mirror PluginManager.TryGetPluginDlls whitelist intersect
    var common = typeof(MediaBrowser.Common.Plugins.BasePlugin).Assembly;
    var manifestType = common.GetType("MediaBrowser.Common.Plugins.PluginManifest", true);
    var jfExt = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(jfbin, "Jellyfin.Extensions.dll"));
    var jsonDefaults = jfExt.GetType("Jellyfin.Extensions.Json.JsonDefaults", true);
    var options = new System.Text.Json.JsonSerializerOptions((System.Text.Json.JsonSerializerOptions)jsonDefaults.GetProperty("Options", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!) { WriteIndented = true };
    var manifest = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(dir, "meta.json")), manifestType, options);
    var declared = (IReadOnlyList<string>)manifestType.GetProperty("Assemblies").GetValue(manifest);
    Console.WriteLine("  meta.assemblies = [" + string.Join(", ", declared) + "]");
    var all = Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories);
    var dllFiles = declared.Count == 0 ? all : all.Where(f => declared.Contains(Path.GetFileName(f))).ToArray();
    Console.WriteLine("  PluginManager would load: " + string.Join(", ", dllFiles.Select(Path.GetFileName)));
    Check("0Harmony.dll NOT in PluginManager load set", dllFiles.Any(f => Path.GetFileName(f) == "0Harmony.dll"), false);

    var plcType = typeof(Emby.Server.Implementations.Plugins.PluginLoadContext);
    var alc = (AssemblyLoadContext)Activator.CreateInstance(plcType, dir);
    Console.WriteLine($"  ALC collectible={alc.IsCollectible}");
    Assembly plugin = null;
    foreach (var f in dllFiles) plugin ??= alc.LoadFromAssemblyPath(f);
    var types = plugin.GetTypes();
    Console.WriteLine($"  GetTypes() -> {types.Length}");
    Check("GetTypes has HarmonyBootstrap", types.Any(t => t.Name == "HarmonyBootstrap"), true);

    // resolve the plugin's own IPluginServiceRegistrator through the collectible ALC
    var regType = plugin.GetType("StrmLocalPathFix.PluginServiceRegistrator", true);
    Check("registrator is IPluginServiceRegistrator", typeof(MediaBrowser.Controller.Plugins.IPluginServiceRegistrator).IsAssignableFrom(regType), true);

    // now run the real entry point the way IHostedService.StartAsync would
    var svcType = plugin.GetType("StrmLocalPathFix.StrmFixService", true);
    var patcherType = plugin.GetType("StrmLocalPathFix.StrmFixPatcher", true);
    var logger = new ConsoleLogger();
    try
    {
        var bootstrapType = plugin.GetType("StrmLocalPathFix.HarmonyBootstrap", true);
        var ok = (bool)bootstrapType.GetMethod("EnsureLoaded", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
        Console.WriteLine("  HarmonyBootstrap.EnsureLoaded -> " + ok + " / " + bootstrapType.GetMethod("Describe", BindingFlags.Public | BindingFlags.Static).Invoke(null, null));
        Check("bootstrap loaded 0Harmony", ok, true);
        patcherType.GetMethod("Apply", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { logger });

        var alcOfHarmony = AssemblyLoadContext.All
            .SelectMany(a => a.Assemblies.Select(x => (alc: a, asm: x)))
            .Where(p => p.asm.GetName().Name == "0Harmony").Select(p => p.alc).ToList();
        foreach (var a in alcOfHarmony) Console.WriteLine($"  0Harmony in ALC '{a.Name}' collectible={a.IsCollectible}");
        Check("0Harmony NOT in a collectible ALC", alcOfHarmony.Any(a => a.IsCollectible), false);

        var harmonyAsm = alcOfHarmony.Select(a => a.Assemblies.First(x => x.GetName().Name == "0Harmony")).First();
        var getAll = harmonyAsm.GetType("HarmonyLib.Harmony", true).GetMethod("GetAllPatchedMethods", BindingFlags.Public | BindingFlags.Static);
        var names = ((System.Collections.IEnumerable)getAll.Invoke(null, null)).Cast<MethodBase>().Select(m => m.DeclaringType.Name + "." + m.Name).OrderBy(x => x).ToList();
        Console.WriteLine("  patched -> [" + string.Join(", ", names) + "]");
        Check("patched FFProbeVideoInfo.GetMediaInfo", names.Contains("FFProbeVideoInfo.GetMediaInfo"), true);
        Check("patched ProbeProvider.FetchShortcutInfo", names.Contains("ProbeProvider.FetchShortcutInfo"), true);
        Check("patched BaseItem.GetVersionInfo", names.Contains("BaseItem.GetVersionInfo"), true);
        Check("exactly three patches", names.Count, 3);
    }
    catch (Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            Console.WriteLine($"  EX {e.GetType().FullName}: {e.Message}");
        failures++;
    }

    Console.WriteLine(failures == 0 ? "LOAD3: PASS" : $"LOAD3: FAILED ({failures})");
    return failures == 0 ? 0 : 1;
}

sealed class ConsoleLogger : Microsoft.Extensions.Logging.ILogger
{
    public IDisposable BeginScope<TState>(TState state) => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel l) => true;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel l, Microsoft.Extensions.Logging.EventId id, TState s, Exception e, Func<TState, Exception, string> f)
        => Console.WriteLine($"    [log:{l}] {f(s, e)}");
}
