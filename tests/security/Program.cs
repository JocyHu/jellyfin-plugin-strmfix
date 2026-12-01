using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

internal static class Program
{
    private const string JfBin = "/jfbin";
    private const string SelfTestDir = "/volume2/CloudNAS/115/Emby/.strmfix-selftest";
    private const string RealMp4 = "/volume2/CloudNAS/115/Emby/エスワン ナンバーワンスタイル/SSNI-520/SSNI-520.mp4";
    private const string Payload = "file:///etc/hostname\" -o \"/tmp/injtest2/out.txt";

    private static int _failures;
    private static readonly List<string> Sink = new();
    private static string _outDir = "/out";
    private static Assembly _plugin = null!;
    private static Type _patchType = null!;
    private static MethodInfo _prefix = null!;
    private static MethodInfo _postfix = null!;

    private static int Main(string[] args)
    {
        _outDir = args.Length > 0 ? args[0] : "/out";
        var mode = args.Length > 1 ? args[1] : "after";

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
        Console.WriteLine($"harness: plugin {_plugin.GetName().Version} from {_outDir}, mode={mode}");

        var pluginType = _plugin.GetType("StrmLocalPathFix.Plugin", true)!;
        var loggerFactory = LoggerFactory.Create(b => b.AddProvider(new ListProvider(Sink)).SetMinimumLevel(LogLevel.Trace));
        pluginType.GetProperty("Log", BindingFlags.Public | BindingFlags.Static)!
            .SetValue(null, loggerFactory.CreateLogger("StrmLocalPathFix"));

        _patchType = _plugin.GetType("StrmLocalPathFix.Patches.ProbeProviderPatch", true)!;
        _prefix = _patchType.GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static)!;
        _postfix = _plugin.GetType("StrmLocalPathFix.Patches.BaseItemPatch", true)!
            .GetMethod("Postfix", BindingFlags.Public | BindingFlags.Static)!;

        Directory.CreateDirectory(SelfTestDir);
        var injStrm = Path.Combine(SelfTestDir, "inj.strm");
        var passwdStrm = Path.Combine(SelfTestDir, "passwd.strm");
        var travStrm = Path.Combine(SelfTestDir, "traversal.strm");
        var evilStrm = Path.Combine(SelfTestDir, "evil-prefix.strm");
        var normalStrm = Path.Combine(SelfTestDir, "normal.strm");
        var normalMp4 = Path.Combine(SelfTestDir, "normal.mp4");

        File.WriteAllText(injStrm, Payload + "\n");
        File.WriteAllText(passwdStrm, "/etc/passwd\n");
        File.WriteAllText(travStrm, "/volume2/CloudNAS/../../etc/passwd\n");
        File.WriteAllText(evilStrm, "/volume2/CloudNASevil/x.mp4\n");
        File.WriteAllText(normalStrm, "\t " + normalMp4 + " \r\n# comment\nhttp://example.com/other.mp4\n");
        File.WriteAllBytes(normalMp4, new byte[4096]);

        try
        {
            if (mode == "before")
            {
                RunBefore(injStrm, passwdStrm);
            }
            else
            {
                RunAfter(injStrm, passwdStrm, travStrm, evilStrm, normalStrm, normalMp4);
            }
        }
        finally
        {
            try { Directory.Delete(SelfTestDir, true); } catch (Exception ex) { Console.WriteLine("cleanup: " + ex.Message); }
        }

        Console.WriteLine(_failures == 0 ? $"SECURITY[{mode}]: PASS" : $"SECURITY[{mode}]: FAILED ({_failures})");
        return _failures == 0 ? 0 : 1;
    }

    private static void RunBefore(string injStrm, string passwdStrm)
    {
        Console.WriteLine("--- BEFORE (v1.0.0.0, no validation) ---");

        var v = NewVideo(injStrm);
        var ret = _prefix.Invoke(null, new object[] { v });
        Check("Prefix returns false", ret, false);
        Check("ShortcutPath == raw injected line (vulnerable)", v.ShortcutPath, Payload);

        // Second chain: a plain absolute path becomes a served file.
        var v2 = NewVideo(passwdStrm);
        _prefix.Invoke(null, new object[] { v2 });
        var msi = new MediaSourceInfo { Path = passwdStrm, Protocol = MediaProtocol.Http, IsRemote = true, Container = "strm", SupportsDirectStream = false, VideoType = VideoType.VideoFile };
        _postfix.Invoke(null, new object[] { v2, msi });
        Check("Postfix repoints MediaSourceInfo.Path to /etc/passwd (vulnerable)", msi.Path, "/etc/passwd");
        Check("Postfix switches Protocol to File (vulnerable)", msi.Protocol, MediaProtocol.File);

        Directory.CreateDirectory("/tmp/poc-result");
        File.WriteAllText("/tmp/poc-result/before-shortcut.txt", v.ShortcutPath ?? string.Empty);
        Console.WriteLine("before ShortcutPath written to /tmp/poc-result/before-shortcut.txt");
    }

    private static void RunAfter(string injStrm, string passwdStrm, string travStrm, string evilStrm, string normalStrm, string normalMp4)
    {
        Console.WriteLine("--- AFTER (v1.2.0.0, PathPolicy enforced + remote scheme fast lane) ---");

        var policy = _plugin.GetType("StrmLocalPathFix.PathPolicy", true)!;
        var tryResolve = policy.GetMethod("TryResolve", BindingFlags.Public | BindingFlags.Static)!;
        var classify = policy.GetMethod("Classify", BindingFlags.Public | BindingFlags.Static)!;

        string VerdictOf(string input)
        {
            var a = new object?[] { input, null, null };
            var v = classify.Invoke(null, a)!;
            return v.ToString()!;
        }

        void Policy(string label, string input, bool expectAccept, string expectReasonPart = null!)
        {
            var a = new object?[] { input, null, null };
            var ok = (bool)tryResolve.Invoke(null, a)!;
            var reason = a[2] as string ?? "";
            Check($"policy {label}: accepted", ok, expectAccept);
            if (!expectAccept && expectReasonPart is not null)
            {
                Check($"policy {label}: reason contains '{expectReasonPart}'", reason.Contains(expectReasonPart, StringComparison.Ordinal), true);
            }
        }

        void Remote(string label, string input)
        {
            Check($"remote {label}: Classify == Remote", VerdictOf(input), "Remote");
            Check($"remote {label}: TryResolve stays false (local lane only)", (bool)tryResolve.Invoke(null, new object?[] { input, null, null })!, false);
        }

        void DenyScheme(string label, string input)
        {
            Check($"denied {label}: Classify == Deny", VerdictOf(input), "Deny");
            var a = new object?[] { input, null, null };
            tryResolve.Invoke(null, a);
            Check($"denied {label}: reason == 'unsupported URI scheme'", (string?)a[2], "unsupported URI scheme");
        }

        // v1.2: the four schemes stock Jellyfin accepts must take the remote fast lane.
        Remote("http", "http://127.0.0.1:18096/S1%20NO.1%20STYLE/SNIS-110/SNIS-110-C.mp4");
        Remote("https", "https://example.com/a.mp4");
        Remote("rtsp", "rtsp://example.com:554/stream");
        Remote("rtp", "rtp://example.com:5004/stream");
        Remote("HTTP uppercase", "HTTP://127.0.0.1:18096/S1%20NO.1%20STYLE/SNIS-129/SNIS-129-C.mp4");
        Remote("RTSP mixed case", "RtSp://example.com:554/stream");

        // v1.2: every other scheme must still be denied (B1 defence line).
        DenyScheme("file", "file:///etc/passwd");
        DenyScheme("ftp", "ftp://x/a.mp4");
        DenyScheme("udp", "udp://x/a.mp4");
        DenyScheme("rtmp", "rtmp://x/a.mp4");

        // v1.2: a dangerous character after a valid scheme must still lose to the character rules.
        Check("remote lane cannot smuggle quotes: Classify == Deny",
            VerdictOf("http://127.0.0.1:18096/a.mp4\" -o \"/tmp/injtest3/out.txt"), "Deny");
        Check("remote lane cannot smuggle semicolons: Classify == Deny",
            VerdictOf("http://127.0.0.1:18096/a.mp4;id"), "Deny");

        Policy("injection", Payload, false, "forbidden character");
        Policy("absolute /etc/passwd", "/etc/passwd", false, "outside AllowedPathPrefixes");
        Policy("traversal", "/volume2/CloudNAS/../../etc/passwd", false, "outside AllowedPathPrefixes");
        Policy("prefix boundary", "/volume2/CloudNASevil/x.mp4", false, "outside AllowedPathPrefixes");
        Policy("double quote only", "/volume2/CloudNAS/a\"b.mp4", false, "forbidden character");
        Policy("semicolon", "/volume2/CloudNAS/a;b.mp4", false, "forbidden character");
        Policy("newline", "/volume2/CloudNAS/a\nb.mp4", false, "control character");
        Policy("relative", "115/Emby/x.mp4", false, "not an absolute local path");
        Policy("normal fixture", normalMp4, true);
        Policy("real library entry", RealMp4, true);

        // ---- Prefix: injection must be rejected and must not publish anything ----
        Sink.Clear();
        var v = NewVideo(injStrm);
        var stale = v.ShortcutPath;
        var ret = _prefix.Invoke(null, new object[] { v });
        Check("injection: Prefix returns false (skips original)", ret, false);
        Check("injection: ShortcutPath left untouched", v.ShortcutPath, stale);
        Check("injection: logged 'STRMFIX: rejected unsafe strm line'",
            Sink.Any(s => s.Contains("STRMFIX: rejected unsafe strm line", StringComparison.Ordinal)), true);

        Directory.CreateDirectory("/tmp/poc-result");
        File.WriteAllText("/tmp/poc-result/after-shortcut.txt", v.ShortcutPath ?? string.Empty);

        Sink.Clear();
        var vPasswd = NewVideo(passwdStrm);
        var stalePasswd = vPasswd.ShortcutPath;
        _prefix.Invoke(null, new object[] { vPasswd });
        Check("absolute /etc/passwd: ShortcutPath untouched", vPasswd.ShortcutPath, stalePasswd);
        Check("absolute /etc/passwd: rejected log", Sink.Any(s => s.Contains("rejected unsafe strm line")), true);

        Sink.Clear();
        var vTrav = NewVideo(travStrm);
        var staleTrav = vTrav.ShortcutPath;
        _prefix.Invoke(null, new object[] { vTrav });
        Check("traversal: ShortcutPath untouched", vTrav.ShortcutPath, staleTrav);

        Sink.Clear();
        var vEvil = NewVideo(evilStrm);
        var staleEvil = vEvil.ShortcutPath;
        _prefix.Invoke(null, new object[] { vEvil });
        Check("prefix boundary: ShortcutPath untouched", vEvil.ShortcutPath, staleEvil);

        // ---- Prefix: the four remote schemes must be handed back to stock Jellyfin (return true) ----
        var remoteStrm = Path.Combine(SelfTestDir, "remote-http.strm");
        const string RemoteUrl = "http://127.0.0.1:18096/S1%20NO.1%20STYLE/SNIS-110/SNIS-110-C.mp4";
        File.WriteAllText(remoteStrm, RemoteUrl + "\n");

        Sink.Clear();
        var vRemote = NewVideo(remoteStrm);
        var staleRemote = vRemote.ShortcutPath;
        var remoteRet = _prefix.Invoke(null, new object[] { vRemote });
        Check("remote http: Prefix returns true (stock Jellyfin handles it)", remoteRet, true);
        Check("remote http: ShortcutPath left to the original implementation", vRemote.ShortcutPath, staleRemote);
        Check("remote http: no rejection logged", Sink.Any(s => s.Contains("rejected unsafe")), false);

        var remoteUpperStrm = Path.Combine(SelfTestDir, "remote-http-upper.strm");
        File.WriteAllText(remoteUpperStrm, "HTTP://127.0.0.1:18096/a.mp4\n");
        Sink.Clear();
        var vUpper = NewVideo(remoteUpperStrm);
        var staleUpper = vUpper.ShortcutPath;
        Check("remote HTTP://: Prefix returns true", _prefix.Invoke(null, new object[] { vUpper }), true);
        Check("remote HTTP://: ShortcutPath untouched", vUpper.ShortcutPath, staleUpper);

        var remoteFtpHrm = Path.Combine(SelfTestDir, "remote-ftp.strm");
        File.WriteAllText(remoteFtpHrm, "ftp://x/a.mp4\n");
        Sink.Clear();
        var vFtp = NewVideo(remoteFtpHrm);
        var staleFtp = vFtp.ShortcutPath;
        Check("ftp: Prefix returns false", _prefix.Invoke(null, new object[] { vFtp }), false);
        Check("ftp: ShortcutPath untouched", vFtp.ShortcutPath, staleFtp);
        Check("ftp: rejection logged", Sink.Any(s => s.Contains("rejected unsafe strm line")), true);

        // ---- Prefix: normal path still works ----
        Sink.Clear();
        var vOk = NewVideo(normalStrm);
        var okRet = _prefix.Invoke(null, new object[] { vOk });
        Check("normal: Prefix returns false (handled)", okRet, false);
        Check("normal: ShortcutPath is the normalized media path", vOk.ShortcutPath, Path.GetFullPath(normalMp4));
        Check("normal: no rejection logged", Sink.Any(s => s.Contains("rejected unsafe")), false);

        // ---- Prefix: real library entry ----
        var realStrm = "/mnt/ssd/STRM/エスワン ナンバーワンスタイル/SSNI-520/SSNI-520.strm";
        if (File.Exists(realStrm))
        {
            var vReal = NewVideo(realStrm);
            _prefix.Invoke(null, new object[] { vReal });
            Check("real entry: ShortcutPath == real mp4", vReal.ShortcutPath, RealMp4);
        }

        // ---- Postfix: defence in depth ----
        void PostfixRejects(string label, string shortcutPath)
        {
            var video = NewVideo(normalStrm);
            video.ShortcutPath = shortcutPath;
            var msi = new MediaSourceInfo
            {
                Path = normalStrm,
                Protocol = MediaProtocol.Http,
                IsRemote = true,
                Container = "strm",
                SupportsDirectStream = false,
                VideoType = VideoType.VideoFile,
            };
            _postfix.Invoke(null, new object[] { video, msi });
            Check($"postfix {label}: Path untouched", msi.Path, normalStrm);
            Check($"postfix {label}: Protocol untouched", msi.Protocol, MediaProtocol.Http);
            Check($"postfix {label}: SupportsDirectStream untouched", msi.SupportsDirectStream, false);
            Check($"postfix {label}: Container untouched", msi.Container, "strm");
        }

        Sink.Clear();
        PostfixRejects("injection", Payload);
        PostfixRejects("/etc/passwd", "/etc/passwd");
        PostfixRejects("traversal", "/volume2/CloudNAS/../../etc/passwd");
        PostfixRejects("prefix boundary", "/volume2/CloudNASevil/x.mp4");
        Check("postfix: rejected unsafe shortcut path logged",
            Sink.Any(s => s.Contains("STRMFIX: rejected unsafe shortcut path", StringComparison.Ordinal)), true);

        // ---- Postfix: a remote ShortcutPath must be left completely alone and logged as nothing ----
        Sink.Clear();
        var remVideo = NewVideo(normalStrm);
        remVideo.ShortcutPath = RemoteUrl;
        var remMsi = new MediaSourceInfo
        {
            Path = RemoteUrl,
            Protocol = MediaProtocol.Http,
            IsRemote = true,
            Container = "mp4",
            SupportsDirectStream = false,
            VideoType = VideoType.VideoFile,
        };
        _postfix.Invoke(null, new object[] { remVideo, remMsi });
        Check("postfix remote: Path untouched", remMsi.Path, RemoteUrl);
        Check("postfix remote: Protocol stays Http", remMsi.Protocol, MediaProtocol.Http);
        Check("postfix remote: IsRemote stays true", remMsi.IsRemote, true);
        Check("postfix remote: SupportsDirectStream untouched", remMsi.SupportsDirectStream, false);
        Check("postfix remote: Container untouched", remMsi.Container, "mp4");
        Check("postfix remote: no rejection warning (legacy http entries must stay quiet)",
            Sink.Any(s => s.Contains("rejected unsafe", StringComparison.Ordinal)), false);

        // ---- Postfix: normal path still produces File/mp4 ----
        var goodVideo = NewVideo(normalStrm);
        goodVideo.ShortcutPath = Path.GetFullPath(normalMp4);
        var goodMsi = new MediaSourceInfo
        {
            Path = normalStrm,
            Protocol = MediaProtocol.Http,
            IsRemote = true,
            Container = "strm",
            Size = null,
            SupportsDirectStream = false,
            VideoType = VideoType.VideoFile,
        };
        _postfix.Invoke(null, new object[] { goodVideo, goodMsi });
        Check("postfix normal: Path", goodMsi.Path, Path.GetFullPath(normalMp4));
        Check("postfix normal: Protocol == File", goodMsi.Protocol, MediaProtocol.File);
        Check("postfix normal: IsRemote", goodMsi.IsRemote, false);
        Check("postfix normal: Container", goodMsi.Container, "mp4");
        Check("postfix normal: Size", goodMsi.Size, 4096L);
        Check("postfix normal: SupportsDirectStream", goodMsi.SupportsDirectStream, true);
        Check("postfix normal: VideoType", goodMsi.VideoType, VideoType.VideoFile);

        // ---- Postfix: real library entry (the regression that matters) ----
        if (File.Exists(RealMp4))
        {
            var realVideo = NewVideo("/mnt/ssd/STRM/エスワン ナンバーワンスタイル/SSNI-520/SSNI-520.strm");
            realVideo.ShortcutPath = RealMp4;
            var realMsi = new MediaSourceInfo
            {
                Path = "/mnt/ssd/STRM/エスワン ナンバーワンスタイル/SSNI-520/SSNI-520.strm",
                Protocol = MediaProtocol.File,
                IsRemote = false,
                Container = "strm",
                SupportsDirectStream = false,
                VideoType = VideoType.VideoFile,
            };
            _postfix.Invoke(null, new object[] { realVideo, realMsi });
            Check("postfix real: Path == real mp4", realMsi.Path, RealMp4);
            Check("postfix real: Protocol == File", realMsi.Protocol, MediaProtocol.File);
            Check("postfix real: Container == mp4", realMsi.Container, "mp4");
            Check("postfix real: Size == real length", realMsi.Size, new FileInfo(RealMp4).Length);
            Check("postfix real: SupportsDirectStream", realMsi.SupportsDirectStream, true);
        }

        Check("/tmp/injtest2/out.txt was not created", File.Exists("/tmp/injtest2/out.txt"), false);
    }

    private static Video NewVideo(string strmPath)
    {
        var video = (Video)Activator.CreateInstance(typeof(Video))!;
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
        }

        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}: actual={Fmt(actual)} expected={Fmt(expected)}");
    }

    private static string Fmt(object? v) => v is null ? "<null>" : "'" + v + "'";

    private sealed class ListProvider : ILoggerProvider
    {
        private readonly List<string> _sink;
        public ListProvider(List<string> sink) => _sink = sink;
        public ILogger CreateLogger(string categoryName) => new L(_sink);
        public void Dispose() { }

        private sealed class L : ILogger
        {
            private readonly List<string> _sink;
            public L(List<string> sink) => _sink = sink;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel lvl, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> fmt)
                => _sink.Add($"{lvl}|{fmt(state, ex)}");
        }
    }
}
