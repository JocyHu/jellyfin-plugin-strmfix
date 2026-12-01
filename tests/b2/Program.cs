using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Providers.MediaInfo;
using Microsoft.Extensions.Logging;

internal static class Program
{
    private const string JfBin = "/jfbin";
    private const string HarmonyId = "com.strmfix.localpath";

    private static int _failures;
    private static readonly List<string> Sink = new();
    private static string _outDir = "/out";
    private static Assembly _plugin = null!;

    private static int Main(string[] args)
    {
        _outDir = args.Length > 0 ? args[0] : "/out";
        var scenario = args.Length > 1 ? args[1] : "version";

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.Error.WriteLine(e.ExceptionObject);

        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            foreach (var dir in new[] { JfBin, _outDir })
            {
                var candidate = Path.Combine(dir, name.Name + ".dll");
                if (File.Exists(candidate))
                {
                    return ctx.LoadFromAssemblyPath(candidate);
                }
            }

            return null;
        };

        _plugin = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(_outDir, "StrmLocalPathFix.dll"));
        Console.WriteLine($"harness: plugin {_plugin.GetName().Version} from {_outDir}, scenario={scenario}");

        Run(scenario);

        Console.WriteLine(_failures == 0 ? $"B2[{scenario}]: PASS" : $"B2[{scenario}]: FAILED ({_failures})");
        return _failures == 0 ? 0 : 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string scenario)
    {
        var pluginType = _plugin.GetType("StrmLocalPathFix.Plugin", true)!;
        var loggerFactory = LoggerFactory.Create(b => b.AddProvider(new ListProvider(Sink)).SetMinimumLevel(LogLevel.Trace));
        pluginType.GetProperty("Log", BindingFlags.Public | BindingFlags.Static)!
            .SetValue(null, loggerFactory.CreateLogger("StrmLocalPathFix"));

        var serverVersion = _plugin.GetType("StrmLocalPathFix.ServerVersion", true)!;
        var versionOverride = serverVersion.GetProperty("VersionOverride", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var healthType = _plugin.GetType("StrmLocalPathFix.PluginHealth", true)!;
        var isHealthy = healthType.GetProperty("IsHealthy", BindingFlags.Public | BindingFlags.Static)!;
        var healthStatus = healthType.GetProperty("Status", BindingFlags.Public | BindingFlags.Static)!;

        var serviceType = _plugin.GetType("StrmLocalPathFix.StrmFixService", true)!;
        var startAsync = serviceType.GetMethod("StartAsync", BindingFlags.Public | BindingFlags.Instance)!;

        var harmonyAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(_outDir, "0Harmony.dll"));
        var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
        var getAllPatched = harmonyType.GetMethod("GetAllPatchedMethods", BindingFlags.Public | BindingFlags.Static)!;

        var probeTarget = typeof(ProbeProvider).GetMethod("FetchShortcutInfo", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(BaseItem) }, null)!;
        var baseItemTarget = typeof(BaseItem).GetMethod("GetVersionInfo", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(bool), typeof(BaseItem), typeof(MediaSourceType), typeof(string) }, null)!;

        var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static)!;
        var patchType = harmonyAsm.GetType("HarmonyLib.Patch", true)!;
        var ownerField = patchType.GetField("owner", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException("HarmonyLib.Patch.owner field not found; members: " + string.Join(",", patchType.GetMembers().Select(m => m.Name)));

        bool IsPatched(MethodBase target)
        {
            // Authoritative check: patch info owned by our Harmony id (same predicate production uses).
            var info = getPatchInfo.Invoke(null, new object[] { target });
            if (info is null)
            {
                return false;
            }

            object? Member(object o, string name)
            {
                var t = o.GetType();
                var pi = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (pi is not null)
                {
                    return pi.GetValue(o);
                }

                var fi = t.GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                return fi?.GetValue(o);
            }

            foreach (var prop in new[] { "Prefixes", "Postfixes", "Transpilers" })
            {
                if (Member(info, prop) is IEnumerable patches
                    && patches.Cast<object>().Any(p => (string?)ownerField.GetValue(p) == HarmonyId))
                {
                    return true;
                }
            }

            return false;
        }

        void DumpPatched(string label)
        {
            var all = ((IEnumerable)getAllPatched.Invoke(null, null)!).Cast<MethodBase>().ToList();
            Console.WriteLine($"   diag[{label}]: GetAllPatchedMethods={all.Count} [{string.Join(", ", all.Select(m => m.DeclaringType?.Name + "." + m.Name))}]");
            var probeInfo = getPatchInfo.Invoke(null, new object[] { probeTarget });
            var baseItemInfo = getPatchInfo.Invoke(null, new object[] { baseItemTarget });
            Console.WriteLine($"   diag[{label}]: GetPatchInfo(probe)={(probeInfo is null ? "null" : "present")}, GetPatchInfo(baseItem)={(baseItemInfo is null ? "null" : "present")}");
            if (probeInfo is not null)
            {
                Console.WriteLine($"   diag[{label}]: PatchInfo members = {string.Join(",", probeInfo.GetType().GetMembers().Select(m => m.Name))}");
                foreach (var prop in new[] { "Prefixes", "Postfixes", "Transpilers" })
                {
                    var value = probeInfo.GetType().GetProperty(prop)?.GetValue(probeInfo);
                    Console.WriteLine($"   diag[{label}]: {prop} = {(value is IEnumerable e ? string.Join("/", e.Cast<object>().Select(o => ownerField.GetValue(o) + "@" + o.GetType().Name)) : "<" + (value?.ToString() ?? "null") + ">")}");
                }
            }
        }

        void Start(Version version)
        {
            versionOverride.SetValue(null, version);
            var service = Activator.CreateInstance(serviceType, new object[] { loggerFactory })!;
            ((System.Threading.Tasks.Task)startAsync.Invoke(service, new object[] { System.Threading.CancellationToken.None })!)
                .GetAwaiter().GetResult();
        }

        void UnpatchEverything()
        {
            var cleaner = Activator.CreateInstance(harmonyType, new object[] { "strmfix.b2.harness" })!;
            harmonyType.GetMethod("UnpatchAll", new[] { typeof(string) })!.Invoke(cleaner, new object[] { HarmonyId });
        }

        UnpatchEverything();
        Sink.Clear();

        if (scenario == "version")
        {
            Console.WriteLine("--- version gate: Jellyfin 14.x must be refused before any patching ---");
            Start(new Version(14, 0, 0, 0));
            Check("14.x: ProbeProvider not patched", IsPatched(probeTarget), false);
            Check("14.x: BaseItem not patched", IsPatched(baseItemTarget), false);
            Check("14.x: logged DEGRADED unsupported server version",
                Sink.Any(s => s.Contains("STRMFIX DEGRADED:", StringComparison.Ordinal)
                              && s.Contains("unsupported server version 14.0.0.0", StringComparison.Ordinal)), true);
            Check("14.x: PluginHealth.IsHealthy == false", isHealthy.GetValue(null), false);
            Check("14.x: PluginHealth.Status mentions unsupported server version",
                (healthStatus.GetValue(null) as string ?? "").Contains("unsupported server version 14.0.0.0", StringComparison.Ordinal), true);
            Console.WriteLine("   log: " + Sink.FirstOrDefault(s => s.Contains("STRMFIX DEGRADED")));

            Console.WriteLine("--- version gate: Jellyfin 13.x must still install both patches ---");
            Sink.Clear();
            Start(new Version(13, 0, 0, 0));
            Check("13.x: ProbeProvider patched", IsPatched(probeTarget), true);
            Check("13.x: BaseItem patched", IsPatched(baseItemTarget), true);
            Check("13.x: logged ACTIVE", Sink.Any(s => s.Contains("STRMFIX ACTIVE:", StringComparison.Ordinal)), true);
            Check("13.x: PluginHealth.IsHealthy == true", isHealthy.GetValue(null), true);
            Check("13.x: no DEGRADED logged", Sink.Any(s => s.Contains("STRMFIX DEGRADED", StringComparison.Ordinal)), false);
            Console.WriteLine("   log: " + Sink.FirstOrDefault(s => s.Contains("STRMFIX ACTIVE")));
        }
        else if (scenario == "rollback")
        {
            Console.WriteLine("--- atomicity: second patch fails -> first must be rolled back ---");
            Check("precondition: STRMFIX_B2_BREAK=1", Environment.GetEnvironmentVariable("STRMFIX_B2_BREAK"), "1");
            Start(new Version(13, 0, 0, 0));
            DumpPatched("after-failed-start");
            Check("rollback: first patch was installed (proof it was then undone)",
                Sink.Any(s => s.Contains("STRMFIX patched: ProbeProvider.FetchShortcutInfo", StringComparison.Ordinal)), true);
            Check("rollback: ProbeProvider patched state removed", IsPatched(probeTarget), false);
            Check("rollback: BaseItem never patched", IsPatched(baseItemTarget), false);
            Check("rollback: logged DEGRADED with rollback wording",
                Sink.Any(s => s.Contains("STRMFIX DEGRADED: patches rolled back, plugin inactive", StringComparison.Ordinal)), true);
            Check("rollback: PluginHealth.IsHealthy == false", isHealthy.GetValue(null), false);
            Console.WriteLine("   log: " + Sink.LastOrDefault(s => s.Contains("STRMFIX DEGRADED")));

            Console.WriteLine("--- recovery: failure removed -> both patches install again ---");
            Environment.SetEnvironmentVariable("STRMFIX_B2_BREAK", null);
            Sink.Clear();
            Start(new Version(13, 0, 0, 0));
            Check("recovery: ProbeProvider patched", IsPatched(probeTarget), true);
            Check("recovery: BaseItem patched", IsPatched(baseItemTarget), true);
            Check("recovery: PluginHealth.IsHealthy == true", isHealthy.GetValue(null), true);
            Check("recovery: logged ACTIVE", Sink.Any(s => s.Contains("STRMFIX ACTIVE:", StringComparison.Ordinal)), true);
        }
        else
        {
            throw new ArgumentException("unknown scenario: " + scenario);
        }
    }

    private static MethodBase AccessToolsMethod(Assembly harmonyAsm, string signature)
    {
        var accessTools = harmonyAsm.GetType("HarmonyLib.AccessTools", true)!;
        var method = accessTools.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == "Method" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(string));
        return (MethodBase)method.Invoke(null, method.GetParameters().Length == 1
            ? new object[] { signature }
            : new object?[] { signature, null, null })!;
    }

    private static void Check(string name, object? actual, object? expected)
    {
        var ok = Equals(actual?.ToString(), expected?.ToString());
        Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name + "  (actual=" + (actual ?? "<null>") + ", expected=" + (expected ?? "<null>") + ")");
        if (!ok)
        {
            _failures++;
        }
    }

    private sealed class ListProvider : ILoggerProvider
    {
        private readonly List<string> _sink;

        public ListProvider(List<string> sink) => _sink = sink;

        public ILogger CreateLogger(string categoryName) => new L(categoryName, _sink);

        public void Dispose()
        {
        }

        private sealed class L : ILogger
        {
            private readonly string _category;
            private readonly List<string> _sink;

            public L(string category, List<string> sink)
            {
                _category = category;
                _sink = sink;
            }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (_sink)
                {
                    _sink.Add($"{logLevel}|{_category}|{formatter(state, exception)}");
                }
            }
        }
    }
}
