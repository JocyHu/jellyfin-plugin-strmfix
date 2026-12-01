using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;

// Exact production path: PluginManager loads ONLY the whitelisted dll into a collectible
// PluginLoadContext, then the host resolves StrmFixService from DI and calls StartAsync.
// Nothing pre-loads 0Harmony here - we want to know whether the JIT of StrmFixPatcher.Apply
// triggers a collectible resolution of HarmonyLib before HarmonyBootstrap can move it out.

// The reference assemblies live in the repository's jfbin/ on Windows and /jfbin inside the
// Linux build container. STRMFIX_JFBIN overrides both, which is the convention DEV.md documents
// for every harness here.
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

static string RepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir != null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "build.ps1")))
        {
            return dir.FullName;
        }

        dir = dir.Parent;
    }

    return AppContext.BaseDirectory;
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

    Console.WriteLine($"jfbin     = {jfbin}");
    Console.WriteLine($"plugin dir= {dir}");

    var plcType = typeof(Emby.Server.Implementations.Plugins.PluginLoadContext);
    var alc = (AssemblyLoadContext)Activator.CreateInstance(plcType, dir);
    var main = Directory.GetFiles(dir, "*.dll").First(f => Path.GetFileName(f) == "StrmLocalPathFix.dll");
    var plugin = alc.LoadFromAssemblyPath(main);

    // Same guard PluginManager.LoadAssemblies does.
    var types = plugin.GetTypes();
    Check("GetTypes() does not throw", types.Length > 0, true);

    var svcType = plugin.GetType("StrmLocalPathFix.StrmFixService", true);
    var lfType = Type.GetType("Microsoft.Extensions.Logging.ILoggerFactory, Microsoft.Extensions.Logging.Abstractions");
    var consoleLoggerFactory = Activator.CreateInstance(typeof(ConsoleLoggerFactory<>).MakeGenericType(lfType));
    var svc = Activator.CreateInstance(svcType, consoleLoggerFactory);
    Console.WriteLine("  created StrmFixService without touching 0Harmony first");
    var start = svcType.GetMethod("StartAsync");
    try
    {
        var task = (System.Threading.Tasks.Task)start.Invoke(svc, new object[] { CancellationToken.None });
        task.GetAwaiter().GetResult();
    }
    catch (Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException) Console.WriteLine($"  EX {e.GetType().FullName}: {e.Message}");
        failures++;
    }

    var harmonyAlc = AssemblyLoadContext.All
        .SelectMany(a => a.Assemblies.Select(x => (alc: a, asm: x)))
        .Where(p => p.asm.GetName().Name == "0Harmony").ToList();
    foreach (var p in harmonyAlc) Console.WriteLine($"  0Harmony in ALC '{p.alc.Name}' collectible={p.alc.IsCollectible}");
    Check("0Harmony loaded exactly once", harmonyAlc.Count, 1);
    Check("0Harmony NOT in a collectible ALC", harmonyAlc.Any(p => p.alc.IsCollectible), false);

    var names = new List<string>();
    if (harmonyAlc.Count > 0)
    {
        var getAll = harmonyAlc[0].asm.GetType("HarmonyLib.Harmony", true).GetMethod("GetAllPatchedMethods", BindingFlags.Public | BindingFlags.Static);
        names = ((IEnumerable)getAll.Invoke(null, null)).Cast<MethodBase>().Select(m => m.DeclaringType.Name + "." + m.Name).OrderBy(x => x).ToList();
        Console.WriteLine("  patched -> [" + string.Join(", ", names) + "]");
    }
    Check("patched ProbeProvider.FetchShortcutInfo", names.Contains("ProbeProvider.FetchShortcutInfo"), true);
    Check("patched BaseItem.GetVersionInfo", names.Contains("BaseItem.GetVersionInfo"), true);

    Console.WriteLine(failures == 0 ? "LOAD4: PASS" : $"LOAD4: FAILED ({failures})");
    return failures == 0 ? 0 : 1;
}

sealed class ConsoleLoggerFactory<T> : Microsoft.Extensions.Logging.ILoggerFactory
{
    public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider) { }
    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new ConsoleLogger();
    public void Dispose() { }
}

sealed class ConsoleLogger : Microsoft.Extensions.Logging.ILogger
{
    public IDisposable BeginScope<TState>(TState state) => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel l) => true;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel l, Microsoft.Extensions.Logging.EventId id, TState s, Exception e, Func<TState, Exception, string> f)
        => Console.WriteLine($"    [log:{l}] {f(s, e)}");
}
