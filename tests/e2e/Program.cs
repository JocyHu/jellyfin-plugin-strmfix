using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;

// Assemblies resolve relative to the repository (jfbin/) and the build output (out/), so the
// harness runs on any platform instead of only inside the old container mounts.
AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    foreach (var dir in new[] { JfBinDir(), OutDir() })
    {
        var c = Path.Combine(dir, name.Name + ".dll");
        if (File.Exists(c)) return ctx.LoadFromAssemblyPath(c);
    }
    return null;
};

return Run();

/// <summary>
/// Resolves <paramref name="leaf"/> under the repository root, honouring the environment override
/// the other harnesses use so the suite runs on any platform without container mounts.
/// </summary>
static string ResolveDir(string envVar, string leaf)
{
    var overridden = Environment.GetEnvironmentVariable(envVar);
    if (!string.IsNullOrWhiteSpace(overridden) && Directory.Exists(overridden))
    {
        return Path.GetFullPath(overridden);
    }

    return Path.GetFullPath(Path.Combine(RepoRoot(), leaf));
}

static string OutDir() => ResolveDir("STRMFIX_OUT", "out");

static string JfBinDir() => ResolveDir("STRMFIX_JFBIN", "jfbin");

/// <summary>Fixture root: a temp directory by default, or a caller-supplied library tree.</summary>
static string E2eRoot()
{
    var overridden = Environment.GetEnvironmentVariable("STRMFIX_E2E_ROOT");
    if (!string.IsNullOrWhiteSpace(overridden) && Directory.Exists(overridden))
    {
        return Path.GetFullPath(overridden);
    }

    return Path.GetFullPath(Path.Combine(Path.GetTempPath(), "strmfix-e2e"));
}

/// <summary>Walks up from the test binary until it finds the repository root.</summary>
static string RepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (Directory.Exists(Path.Combine(dir.FullName, "src4")) ||
            File.Exists(Path.Combine(dir.FullName, "build.ps1")))
        {
            return dir.FullName;
        }

        dir = dir.Parent;
    }

    return AppContext.BaseDirectory;
}

static int Run()
{
    var failures = 0;
    void Check(string name, object actual, object expected)
    {
        var ok = Equals(actual?.ToString(), expected?.ToString());
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}: {actual} (expected {expected})");
        if (!ok) failures++;
    }

    // Capturing logger so we can assert the stock "Ignoring invalid or non-remote .strm path" warning.
    var sink = new List<string>();
    var lf = LoggerFactory.Create(b => b.AddProvider(new ListProvider(sink)).SetMinimumLevel(LogLevel.Trace));

    var plugin = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(OutDir(), "StrmLocalPathFix.dll"));
    var harmonyType = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("0Harmony"))
        .GetType("HarmonyLib.Harmony", true);

    // The shipped default restricts nothing by directory, only by extension, so the fixture can
    // live in a normal writable temp directory. STRMFIX_E2E_ROOT still lets it run against a real
    // library tree when a full end-to-end check is wanted.
    var work = Path.Combine(E2eRoot(), "strmfix-e2e-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(work);
    var mp4 = Path.Combine(work, "movie.mp4");
    File.WriteAllBytes(mp4, new byte[8192]);
    var strm = Path.Combine(work, "local.strm");
    File.WriteAllText(strm, "  \t" + mp4 + "\r\n# comment line\nhttp://example.com/other.mp4\n");

    var probeType = typeof(MediaBrowser.Providers.MediaInfo.ProbeProvider);
    var fetch = probeType.GetMethod("FetchShortcutInfo", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(MediaBrowser.Controller.Entities.BaseItem) }, null);
    Console.WriteLine($"target: {fetch}");

    // A ProbeProvider that never ran its constructor: FetchShortcutInfo only touches _logger,
    // which we inject below. Fine because our prefix short-circuits the body anyway.
    object probe = RuntimeHelpers.GetUninitializedObject(probeType);
    probeType.GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(probe, lf.CreateLogger<MediaBrowser.Providers.MediaInfo.ProbeProvider>());

    var videoType = typeof(MediaBrowser.Controller.Entities.Video);
    MediaBrowser.Controller.Entities.Video NewStrmItem()
    {
        var v = (MediaBrowser.Controller.Entities.Video)Activator.CreateInstance(videoType);
        v.Path = strm;
        v.IsShortcut = true;
        v.ShortcutPath = "http://127.0.0.1:18096/stale";
        return v;
    }

    // ---------- 1. Production patching path ----------
    Console.WriteLine("StrmFixPatcher.Apply:");
    var patcher = plugin.GetType("StrmLocalPathFix.StrmFixPatcher", true);
    patcher.GetMethod("Apply", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { lf.CreateLogger("StrmLocalPathFix") });
    Check("logged 'STRMFIX patched: ProbeProvider.FetchShortcutInfo'", sink.Exists(s => s.Contains("STRMFIX patched: ProbeProvider.FetchShortcutInfo")), true);
    Check("logged 'STRMFIX patched: BaseItem.GetVersionInfo'", sink.Exists(s => s.Contains("STRMFIX patched: BaseItem.GetVersionInfo")), true);
    Check("no STRMFIX FAILED line", sink.Exists(s => s.Contains("STRMFIX FAILED")), false);

    // ---- diagnostics: does GetPatchInfo see our patches? ----
    var gi = harmonyType.GetMethod("GetPatchInfo", new[] { typeof(MethodBase) });
    Console.WriteLine("GetPatchInfo method: " + gi + " static=" + gi.IsStatic);
    var probeTarget = typeof(MediaBrowser.Providers.MediaInfo.ProbeProvider).GetMethod("FetchShortcutInfo", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(MediaBrowser.Controller.Entities.BaseItem) }, null);
    var pi = gi.Invoke(null, new object[] { probeTarget });
    Console.WriteLine("PatchInfo null? " + (pi is null));
    if (pi is not null)
    {
        foreach (var pr in pi.GetType().GetProperties()) Console.WriteLine($"   prop {pr.Name} = {pr.GetValue(pi)}");
    }
    var all = harmonyType.GetMethod("GetAllPatchedMethods");
    var methods = (System.Collections.IEnumerable)all.Invoke(null, null);
    int n = 0;
    foreach (var m in methods) { n++; Console.WriteLine("   patched: " + m); }
    Console.WriteLine("patched method count = " + n);

    // ---------- 2. Real private method now honours a local path ----------
    sink.Clear();
    var v1 = NewStrmItem();
    fetch.Invoke(probe, new object[] { v1 });
    Console.WriteLine("real ProbeProvider.FetchShortcutInfo on a local .strm:");
    Check("ShortcutPath", v1.ShortcutPath, mp4);
    Check("stock 'Ignoring invalid' warning suppressed", sink.Exists(s => s.Contains("Ignoring invalid or non-remote")), false);

    // ---------- 3. Stock Jellyfin still owns the remote schemes (v1.2 fast lane) ----------
    // The strm file now carries an http URL. Our prefix must return true, so the original
    // FetchShortcutInfo body runs and assigns ShortcutPath itself - exactly like stock.
    var remoteStrm = Path.Combine(work, "remote.strm");
    const string RemoteUrl = "http://127.0.0.1:18096/Example%20Studio/EXAMPLE-001/EXAMPLE-001.mp4";
    File.WriteAllText(remoteStrm, RemoteUrl + "\n");
    MediaBrowser.Controller.Entities.Video NewRemoteItem()
    {
        var v = (MediaBrowser.Controller.Entities.Video)Activator.CreateInstance(videoType);
        v.Path = remoteStrm;
        v.IsShortcut = true;
        v.ShortcutPath = "http://127.0.0.1:18096/stale";
        return v;
    }

    sink.Clear();
    var r1 = NewRemoteItem();
    fetch.Invoke(probe, new object[] { r1 });
    Check("remote http: stock code assigned ShortcutPath", r1.ShortcutPath, RemoteUrl);
    Check("remote http: no stock 'Ignoring invalid' warning", sink.Exists(s => s.Contains("Ignoring invalid or non-remote")), false);
    Check("remote http: no STRMFIX rejection", sink.Exists(s => s.Contains("rejected unsafe")), false);

    // A scheme Jellyfin does not support must be refused by us and never reach the stock body.
    var ftpStrm = Path.Combine(work, "remote-ftp.strm");
    File.WriteAllText(ftpStrm, "ftp://x/a.mp4\n");
    sink.Clear();
    var r2 = (MediaBrowser.Controller.Entities.Video)Activator.CreateInstance(videoType);
    r2.Path = ftpStrm;
    r2.IsShortcut = true;
    r2.ShortcutPath = "http://127.0.0.1:18096/stale";
    fetch.Invoke(probe, new object[] { r2 });
    Check("ftp: ShortcutPath untouched", r2.ShortcutPath, "http://127.0.0.1:18096/stale");
    Check("ftp: STRMFIX rejection logged", sink.Exists(s => s.Contains("rejected unsafe strm line")), true);

    // ---------- 4. Unpatched behaviour for contrast ----------
    var harmony = Activator.CreateInstance(harmonyType, "com.strmfix.e2e.unpatch");
    harmonyType.GetMethod("UnpatchAll", new[] { typeof(string) }).Invoke(harmony, new object[] { "com.strmfix.localpath" });
    sink.Clear();
    var v2 = NewStrmItem();
    fetch.Invoke(probe, new object[] { v2 });
    Console.WriteLine("after UnpatchAll (stock Jellyfin 13 behaviour):");
    Check("stale ShortcutPath left untouched", v2.ShortcutPath, "http://127.0.0.1:18096/stale");
    Check("stock warning emitted", sink.Exists(s => s.Contains("Ignoring invalid or non-remote")), true);

    // ---------- 4. Re-patch is idempotent and still works ----------
    patcher.GetMethod("Apply", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { lf.CreateLogger("StrmLocalPathFix") });
    var v3 = NewStrmItem();
    fetch.Invoke(probe, new object[] { v3 });
    Check("after re-patch, ShortcutPath", v3.ShortcutPath, mp4);

    File.WriteAllText(strm, "  \t" + mp4 + "\r\n# comment line\nhttp://example.com/other.mp4\n");
    Check("3rd call still fine", NewStrmItem().ShortcutPath, "http://127.0.0.1:18096/stale");

    Directory.Delete(work, true);
    Console.WriteLine(failures == 0 ? "E2E: PASS" : $"E2E: FAILED ({failures})");
    return failures == 0 ? 0 : 1;
}

sealed class ListProvider : ILoggerProvider
{
    private readonly List<string> _sink;
    public ListProvider(List<string> sink) => _sink = sink;
    public ILogger CreateLogger(string categoryName) => new L(_sink, categoryName);
    public void Dispose() { }

    private sealed class L : ILogger
    {
        private readonly List<string> _sink;
        private readonly string _cat;
        public L(List<string> sink, string cat) { _sink = sink; _cat = cat; }
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel lvl, EventId id, TState state, Exception ex, Func<TState, Exception, string> fmt)
            => _sink.Add($"{lvl}|{_cat}|{fmt(state, ex)}");
    }
}
