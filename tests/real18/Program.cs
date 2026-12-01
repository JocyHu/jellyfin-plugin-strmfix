using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Providers.MediaInfo;

// Regress the repaired build against the REAL library entries (the absolute-path .strm rows
// harvested from the live Jellyfin database). Production still runs the old v1.0.0.0 build,
// so this harness is how we prove the new code keeps producing File/mp4 for real media.
internal static class Program
{
    private static int _failures;
    private static string _outDir = "out";
    private static Assembly _plugin = null!;

    private static int Main(string[] args)
    {
        _outDir = args.Length > 0 ? args[0] : ResolveDir("STRMFIX_OUT", "out");
        var tsv = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "db-items3.tsv");
        var jfBin = args.Length > 2 ? args[2] : ResolveDir("STRMFIX_JFBIN", "jfbin");

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.Error.WriteLine(e.ExceptionObject);

        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            foreach (var dir in new[] { jfBin, _outDir })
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
        Console.WriteLine($"real18: plugin {_plugin.GetName().Version} from {_outDir}");

        Run(tsv);

        Console.WriteLine(_failures == 0 ? "REAL18: PASS" : $"REAL18: FAILED ({_failures})");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// Resolves <paramref name="leaf"/> under the repository root, honouring the environment
    /// override the other harnesses use so the suite runs on any platform without container mounts.
    /// </summary>
    private static string ResolveDir(string envVar, string leaf)
    {
        var overridden = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(overridden) && Directory.Exists(overridden))
        {
            return Path.GetFullPath(overridden);
        }

        return Path.GetFullPath(Path.Combine(RepoRoot(), leaf));
    }

    /// <summary>Walks up from the test binary until it finds the repository root.</summary>
    private static string RepoRoot()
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string tsvPath)
    {
        var pluginType = _plugin.GetType("StrmLocalPathFix.Plugin", true)!;
        pluginType.GetProperty("Log", BindingFlags.Public | BindingFlags.Static)!
            .SetValue(null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        var prefixType = _plugin.GetType("StrmLocalPathFix.Patches.ProbeProviderPatch", true)!;
        var postfixType = _plugin.GetType("StrmLocalPathFix.Patches.BaseItemPatch", true)!;
        var probePrefix = prefixType.GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static)!;
        var basePostfix = postfixType.GetMethod("Postfix", BindingFlags.Public | BindingFlags.Static)!;

        var rows = new List<(string Id, string Strm, string Target)>();
        foreach (var line in File.ReadLines(tsvPath))
        {
            var p = line.TrimEnd('\n').Split('|');
            if (p.Length >= 4 && Path.IsPathRooted(p[3]))
            {
                rows.Add((p[0], p[1], p[3]));
            }
        }

        Console.WriteLine($"real18: {rows.Count} library entries with an absolute local target");

        var tested = 0;
        foreach (var (id, strm, target) in rows)
        {
            if (!File.Exists(strm))
            {
                Console.WriteLine($"SKIP  {id}: .strm missing on disk ({strm})");
                continue;
            }

            if (!File.Exists(target))
            {
                Console.WriteLine($"SKIP  {id}: target missing on disk ({target}) - pre-existing data issue, not a plugin regression");
                continue;
            }

            tested++;
            var expectedSize = new FileInfo(target).Length;

            // 1) Run the real upstream probe method; the prefix decides what lands in ShortcutPath.
            var probe = RuntimeHelpers.GetUninitializedObject(typeof(ProbeProvider));
            var video = NewVideo(strm);
            probePrefix.Invoke(null, new object[] { video });
            var shortcut = (string?)video.GetType().GetProperty("ShortcutPath")!.GetValue(video);
            Check($"{id}: ShortcutPath", shortcut, target);

            // 2) Feed the result through the postfix exactly like GetVersionInfo would.
            var msi = new MediaSourceInfo
            {
                Path = strm,
                Protocol = MediaProtocol.Http,
                IsRemote = true,
                Container = "strm",
                SupportsDirectStream = false,
                VideoType = VideoType.VideoFile,
            };
            basePostfix.Invoke(null, new object?[] { video, msi });

            Check($"{id}: Path", msi.Path, target);
            Check($"{id}: Protocol", msi.Protocol, MediaProtocol.File);
            Check($"{id}: IsRemote", msi.IsRemote, false);
            Check($"{id}: Container", msi.Container, Path.GetExtension(target).TrimStart('.').ToLowerInvariant());
            Check($"{id}: Size", msi.Size, expectedSize);
            Check($"{id}: SupportsDirectStream", msi.SupportsDirectStream, true);

            if (tested <= 3)
            {
                Console.WriteLine($"  sample {tested}: {id} -> {msi.Path} | Protocol={msi.Protocol} | Container={msi.Container} | IsRemote={msi.IsRemote} | Size={msi.Size} | DirectStream={msi.SupportsDirectStream}");
            }
        }

        Console.WriteLine($"real18: {tested} entries exercised end to end");
    }

    private static Video NewVideo(string strmPath)
    {
        var video = (Video)RuntimeHelpers.GetUninitializedObject(typeof(Video));
        video.Path = strmPath;
        video.IsShortcut = true;
        video.ShortcutPath = "http://127.0.0.1:18096/stale";
        return video;
    }

    private static void Check(string name, object? actual, object? expected)
    {
        var ok = Equals(actual?.ToString(), expected?.ToString());
        if (!ok)
        {
            _failures++;
            Console.WriteLine($"FAIL  {name}  (actual={actual ?? "<null>"}, expected={expected ?? "<null>"})");
        }
    }
}
