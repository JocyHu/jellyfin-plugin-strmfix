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
    // Sanitised fixture tree. The corpus below exercises the same three properties the original
    // private-path corpus did - directory boundary, traversal, prefix spoofing - against the
    // documented example roots, so the assertions keep their exact meaning:
    //   /mnt/media        the documented example library root (AllowedPathPrefixes example)
    //   /media/library    a second example root, used for the "outside the range" cases
    // These are corpus *strings*: they are fed to PathPolicy and never need to exist on disk.
    private const string ExampleRoot = "/mnt/media";
    private const string ExampleRoot2 = "/media/library";
    private const string ExampleStudio = "Example Studio";
    private const string ExampleCode = "EXAMPLE-001";
    private const string RealMp4 = ExampleRoot + "/" + ExampleStudio + "/" + ExampleCode + "/" + ExampleCode + ".mp4";
    private const string Payload = "file:///etc/hostname\" -o \"/tmp/injtest2/out.txt";

    // The .strm files the suite actually creates live in a real writable directory; only the corpus
    // above is a path literal. Override with STRMFIX_SELFTEST to run against a specific tree.
    private static readonly string SelfTestDir =
        Environment.GetEnvironmentVariable("STRMFIX_SELFTEST") is { Length: > 0 } overridden
            ? Path.GetFullPath(overridden)
            : Path.Combine(Path.GetTempPath(), ".strmfix-selftest");

    private static int _failures;
    private static readonly List<string> Sink = new();
    private static string _outDir = "/out";
    private static Assembly _plugin = null!;
    private static Type _patchType = null!;
    private static MethodInfo _prefix = null!;
    private static MethodInfo _postfix = null!;
    private static Type _configType = null!;
    private static object _config = null!;

    private static int Main(string[] args)
    {
        _outDir = args.Length > 0 ? args[0] : ResolveDir("STRMFIX_OUT", "out");
        var mode = args.Length > 1 ? args[1] : "after";

        // The Jellyfin assemblies and the built plugin live next to the repo on every platform the
        // suite runs on, so resolve them relative to the repo root instead of the old container
        // mounts (/jfbin, /out). An explicit argument or STRMFIX_JFBIN still wins.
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
        Console.WriteLine($"harness: plugin {_plugin.GetName().Version} from {_outDir}, mode={mode}");

        var pluginType = _plugin.GetType("StrmLocalPathFix.Plugin", true)!;
        var loggerFactory = LoggerFactory.Create(b => b.AddProvider(new ListProvider(Sink)).SetMinimumLevel(LogLevel.Trace));
        pluginType.GetProperty("Log", BindingFlags.Public | BindingFlags.Static)!
            .SetValue(null, loggerFactory.CreateLogger("StrmLocalPathFix"));

        // PathPolicy reads AllowedPathPrefixes / ExtraAllowedExtensions through Plugin.Instance. The
        // real Plugin ctor needs IApplicationPaths + IXmlSerializer, so seed the singleton the way
        // the runtime would: an uninitialized Plugin instance with its _configuration field filled.
        // This is what lets the suite drive the *configuration* surface (the new default, the
        // optional narrowing, the extra extensions) instead of only the compiled-in defaults.
        _configType = _plugin.GetType("StrmLocalPathFix.PluginConfiguration", true)!;
        _config = Activator.CreateInstance(_configType)!;
        SeedPluginInstance(pluginType, _config);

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

        // Traversal: starting inside the example root, climbing out of it. On Unix this normalizes
        // to /etc/passwd; on Windows to C:\etc\passwd. Either way the point is that ".." is collapsed
        // before the range test, which is exactly what the private-path original asserted.
        File.WriteAllText(travStrm, ExampleRoot + "/../../etc/passwd\n");

        // Prefix spoofing: a sibling directory that merely *starts with* the allowed prefix string.
        File.WriteAllText(evilStrm, ExampleRoot + "evil/x.mp4\n");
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
        Console.WriteLine("--- AFTER (v1.3.0.0, PathPolicy enforced: 5 character/path gates + media extension whitelist) ---");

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

        // A remote-lane rejection: the value is a well-formed URL for one of the four schemes, but
        // it carries a character the ffprobe quoting cannot contain. Asserting the reason keeps the
        // two lanes distinguishable - a "not an absolute local path" here would mean the character
        // gate silently stopped running first.
        void RemoteDeny(string label, string input, string expectReasonPart)
        {
            Check($"remote-deny {label}: Classify == Deny", VerdictOf(input), "Deny");
            var a = new object?[] { input, null, null };
            classify.Invoke(null, a);
            var reason = a[2] as string ?? "";
            Check($"remote-deny {label}: reason contains '{expectReasonPart}'",
                reason.Contains(expectReasonPart, StringComparison.Ordinal), true);
        }

        // v1.2: the four schemes stock Jellyfin accepts must take the remote fast lane.
        Remote("http", "http://127.0.0.1:18096/Example%20Studio/EXAMPLE-001/EXAMPLE-001.mp4");
        Remote("https", "https://example.com/a.mp4");
        Remote("rtsp", "rtsp://example.com:554/stream");
        Remote("rtp", "rtp://example.com:5004/stream");
        Remote("HTTP uppercase", "HTTP://127.0.0.1:18096/Example%20Studio/EXAMPLE-002/EXAMPLE-002.mp4");
        Remote("RTSP mixed case", "RtSp://example.com:554/stream");

        // v1.2: every other scheme must still be denied (B1 defence line).
        DenyScheme("file", "file:///etc/passwd");
        DenyScheme("ftp", "ftp://x/a.mp4");
        DenyScheme("udp", "udp://x/a.mp4");
        DenyScheme("rtmp", "rtmp://x/a.mp4");

        // v1.3: a dangerous character after a valid scheme must still lose to the character rules.
        Check("remote lane cannot smuggle quotes: Classify == Deny",
            VerdictOf("http://127.0.0.1:18096/a.mp4\" -o \"/tmp/injtest3/out.txt"), "Deny");

        // The semicolon is inert inside the ffmpeg quote, so the remote lane keeps it. This used to
        // assert Deny when the two lanes shared one character list; the list was split in v1.3 and
        // the narrow (remote) one deliberately allows the shell metacharacters, because refusing
        // them only rejects URLs native Jellyfin plays fine. The value still never becomes a local
        // path: Classify returns Remote, which means "hand the item back to the stock
        // implementation", and stock Jellyfin re-validates it with Uri.TryCreate + scheme check.
        Check("remote lane keeps semicolons (inert inside the ffmpeg quote): Classify == Remote",
            VerdictOf("http://127.0.0.1:18096/a.mp4;id"), "Remote");

        // ---- v1.3 remote lane: what it must still ACCEPT ----
        // These are the URLs the narrow rule set exists for. Each one is a real-world shape that the
        // old shared (strict) character list refused, which made the plugin reject .strm files that
        // native Jellyfin plays. `&`, `'`, `|` and `;` are inert between the quotes that
        // EncodingUtils.GetFileInputArgument adds.
        Remote("signed S3 query string", "https://cdn.example.com/a.m3u8?X-Amz-Signature=abc&X-Amz-Credential=def");
        Remote("RTSP credentials in query", "rtsp://cam.local/stream?user=admin&pass=pw");
        Remote("apostrophe in the path", "http://h/a.mp4?x=it's");
        Remote("pipe in the query", "http://h/a.mp4|b");
        Remote("semicolon in the query", "http://h/a.mp4;id");

        // ---- v1.3 remote lane: what it must still DENY ----
        // Only the characters that actually escape the quoting are refused here: `"` closes it, a
        // backtick or `$` starts a command substitution on any shell that later sees the argument,
        // and a control character terminates the argument string itself.
        RemoteDeny("embedded double quote", "http://host/a\" -o \"/tmp/x", "forbidden character");
        RemoteDeny("backtick", "http://h/a`b.mp4", "forbidden character");
        RemoteDeny("dollar", "http://h/a$b.mp4", "forbidden character");
        RemoteDeny("newline", "http://h/a\nb.mp4", "control character");
        RemoteDeny("carriage return", "http://h/a\rb.mp4", "control character");
        RemoteDeny("NUL", "http://h/a\0b.mp4", "control character");

        var effectivePrefixes = policy.GetMethod("EffectivePrefixes", BindingFlags.Public | BindingFlags.Static)!;
        var configPrefixes = _configType.GetProperty("AllowedPathPrefixes")!;
        var configExtra = _configType.GetProperty("ExtraAllowedExtensions")!;

        void WithConfig(string[]? prefixes, string[]? extra, Action body)
        {
            var savedPrefixes = (string[])configPrefixes.GetValue(_config)!;
            var savedExtra = (string[])configExtra.GetValue(_config)!;
            try
            {
                configPrefixes.SetValue(_config, prefixes ?? Array.Empty<string>());
                configExtra.SetValue(_config, extra ?? Array.Empty<string>());
                body();
            }
            finally
            {
                configPrefixes.SetValue(_config, savedPrefixes);
                configExtra.SetValue(_config, savedExtra);
            }
        }

        // ---- 1. Shipped default: no directory restriction, the media whitelist is the gate ----
        Check("default: EffectivePrefixes empty => no directory restriction",
            ((string[])effectivePrefixes.Invoke(null, null)!).Length, 0);

        Policy("normal fixture", normalMp4, true);
        Policy("real library entry", RealMp4, true);

        // 1a. Whitelisted containers are accepted, case-insensitively.
        foreach (var ext in new[] { "mp4", "mkv", "ts", "m2ts", "mpg", "mpeg", "avi", "wmv", "mov", "flv", "webm", "m4v", "rmvb", "rm", "3gp", "ogv", "asf", "vob", "iso", "mp3", "flac", "aac", "m4a", "ogg", "wav", "opus", "wma" })
        {
            Policy($"media .{ext}", ExampleRoot + "/x." + ext, true);
        }

        Policy("media .MP4 uppercase", ExampleRoot + "/x.MP4", true);
        Policy("media .MkV mixed case", ExampleRoot + "/x.MkV", true);
        Policy("media in a dotted directory name", ExampleRoot + "/Movie.2024/x.mkv", true);

        // 1b. Everything else is refused by the extension gate, before the optional range gate.
        Policy("absolute /etc/passwd", "/etc/passwd", false, "non-media extension");
        Policy("absolute /etc/shadow", "/etc/shadow", false, "non-media extension");
        Policy("ssh private key", "/home/jellyfin/.ssh/id_rsa", false, "non-media extension");
        Policy("ssh private key (root)", "/root/.ssh/id_rsa", false, "non-media extension");
        Policy("extensionless file", ExampleRoot + "/movie", false, "non-media extension");
        Policy("extensionless in library", ExampleRoot + "/Example Studio/EXAMPLE-001/EXAMPLE-001", false, "non-media extension");
        Policy(".txt file", ExampleRoot + "/notes.txt", false, "non-media extension");
        Policy(".txt beside real media", ExampleRoot + "/Example Studio/notes.txt", false, "non-media extension");
        Policy(".json file", ExampleRoot + "/library.json", false, "non-media extension");
        Policy(".pem file", ExampleRoot + "/server.pem", false, "non-media extension");
        Policy("trailing dot", ExampleRoot + "/movie.", false, "non-media extension");

        // 1c. Character gates still run first, on sanitised equivalents of the original corpus.
        Policy("injection", Payload, false, "forbidden character");
        Policy("double quote only", ExampleRoot + "/a\"b.mp4", false, "forbidden character");
        Policy("single quote", ExampleRoot + "/a'b.mp4", false, "forbidden character");
        Policy("backtick", ExampleRoot + "/a`b.mp4", false, "forbidden character");
        Policy("semicolon", ExampleRoot + "/a;b.mp4", false, "forbidden character");
        Policy("pipe", ExampleRoot + "/a|b.mp4", false, "forbidden character");
        Policy("dollar", ExampleRoot + "/a$b.mp4", false, "forbidden character");
        Policy("newline", ExampleRoot + "/a\nb.mp4", false, "control character");
        Policy("carriage return", ExampleRoot + "/a\rb.mp4", false, "control character");
        Policy("NUL", ExampleRoot + "/a\0b.mp4", false, "control character");
        Policy("relative", "media/x.mp4", false, "not an absolute local path");
        Policy("relative bare filename", "x.mp4", false, "not an absolute local path");

        // ---- 1d. Symbolic links (B1) ----
        // Path.GetFullPath is string arithmetic and never touches the filesystem, while
        // Path.GetExtension reads the *link name*. So before B1 was fixed, a link called evil.mp4
        // pointing at any file on the box satisfied every gate and was published as a local media
        // source: the extension whitelist was being applied to a name that says nothing about the
        // target. Classify now canonicalises the path (following links component by component) and
        // re-applies the character, extension and range gates to the REAL target.
        //
        // Each scenario below asserts both halves of that: what the old gates saw (so the case is
        // genuinely a regression and not a trivially-denied input), and what Classify answers now.
        RunSymbolicLinkRegression(classify, tryResolve);

        // ---- 2. Optional narrowing: AllowedPathPrefixes restores the v1.2 range behaviour ----
        // This block carries the semantics of the three original private-path cases:
        //   directory boundary, traversal, and prefix spoofing.
        WithConfig(new[] { ExampleRoot }, null, () =>
        {
            Policy("narrowed: inside the root", ExampleRoot + "/x.mp4", true);
            Policy("narrowed: inside a subdirectory", ExampleRoot + "/Example Studio/EXAMPLE-001/EXAMPLE-001.mp4", true);
            Policy("narrowed: other example root now out of range", ExampleRoot2 + "/x.mp4", false, "outside AllowedPathPrefixes");

            // Prefix spoofing: a sibling whose name *starts with* the prefix string.
            Policy("narrowed: prefix boundary (sibling dir)", ExampleRoot + "evil/x.mp4", false, "outside AllowedPathPrefixes");

            // Traversal out of the root. Two shapes, because the two gates fire in a fixed order:
            // a non-media target loses at the extension gate...
            Policy("narrowed: traversal to /etc/passwd", ExampleRoot + "/../../etc/passwd", false, "non-media extension");

            // ...and a media target gets past it and is then caught by the range gate, which is the
            // assertion the original test was really about (".." must be collapsed before the range
            // test). /library/a.mp4 is the normalized result of /mnt/media/../library/a.mp4.
            Policy("narrowed: traversal to a media file outside", ExampleRoot + "/../library/a.mp4", false, "outside AllowedPathPrefixes");
            Policy("narrowed: traversal escaping and returning", ExampleRoot + "/sub/../../library/a.mp4", false, "outside AllowedPathPrefixes");
        });

        // ---- 3. ExtraAllowedExtensions widens the whitelist without touching the code ----
        WithConfig(null, new[] { "xyz", "*.qsv", ".qtx" }, () =>
        {
            Policy("extra ext: xyz", ExampleRoot + "/a.xyz", true);
            Policy("extra ext: qsv (glob form)", ExampleRoot + "/a.QSV", true);
            Policy("extra ext: qtx (dotted form)", ExampleRoot + "/a.qtx", true);
            Policy("extra ext: .txt still refused", ExampleRoot + "/a.txt", false, "non-media extension");
            Policy("extra ext: no directory restriction still in force", "/srv/other/a.xyz", true);
        });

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
        Check("absolute /etc/passwd: extension rejection logged",
            Sink.Any(s => s.Contains("STRMFIX: rejected non-media extension", StringComparison.Ordinal)), true);

        // The dedicated log line is what lets an operator tell "wrong file type" apart from
        // "hostile characters" / "out of range" when grepping the server log.
        Sink.Clear();
        var vShadow = NewVideo(Path.Combine(SelfTestDir, "shadow.strm"));
        File.WriteAllText(Path.Combine(SelfTestDir, "shadow.strm"), "/etc/shadow\n");
        var staleShadow = vShadow.ShortcutPath;
        _prefix.Invoke(null, new object[] { vShadow });
        Check("/etc/shadow: ShortcutPath untouched", vShadow.ShortcutPath, staleShadow);
        Check("/etc/shadow: logged as non-media extension",
            Sink.Any(s => s.Contains("STRMFIX: rejected non-media extension", StringComparison.Ordinal)), true);

        // A real media file outside any library root must be accepted under the shipped default,
        // which is the whole point of dropping the hard-coded prefix.
        Sink.Clear();
        var elsewhereMp4 = Path.Combine(SelfTestDir, "elsewhere.mp4");
        File.WriteAllBytes(elsewhereMp4, new byte[512]);
        var elsewhereStrm = Path.Combine(SelfTestDir, "elsewhere.strm");
        File.WriteAllText(elsewhereStrm, elsewhereMp4 + "\n");
        var vElsewhere = NewVideo(elsewhereStrm);
        _prefix.Invoke(null, new object[] { vElsewhere });
        Check("default policy: media file outside any prefix accepted", vElsewhere.ShortcutPath, Path.GetFullPath(elsewhereMp4));

        Sink.Clear();
        var vTrav = NewVideo(travStrm);
        var staleTrav = vTrav.ShortcutPath;
        _prefix.Invoke(null, new object[] { vTrav });
        Check("traversal: ShortcutPath untouched", vTrav.ShortcutPath, staleTrav);
        Check("traversal: rejected before any path is published", Sink.Any(s => s.Contains("STRMFIX: rejected")), true);

        // Prefix spoofing only has meaning while a range is configured. Under the shipped default
        // (no AllowedPathPrefixes) a sibling directory is a legitimate location for a media file, so
        // the assertion is made with the narrowing turned on - that is what the boundary test is
        // about, not the literal spelling of the directory.
        WithConfig(new[] { ExampleRoot }, null, () =>
        {
            Sink.Clear();
            var vEvil = NewVideo(evilStrm);
            var staleEvil = vEvil.ShortcutPath;
            _prefix.Invoke(null, new object[] { vEvil });
            Check("prefix boundary: ShortcutPath untouched", vEvil.ShortcutPath, staleEvil);
            Check("prefix boundary: logged as out of range",
                Sink.Any(s => s.Contains("outside AllowedPathPrefixes", StringComparison.Ordinal)), true);
        });

        // ---- Prefix: the four remote schemes must be handed back to stock Jellyfin (return true) ----
        var remoteStrm = Path.Combine(SelfTestDir, "remote-http.strm");
        const string RemoteUrl = "http://127.0.0.1:18096/Example%20Studio/EXAMPLE-001/EXAMPLE-001.mp4";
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
        // Points at the sanitised example entry (Example Studio / EXAMPLE-001). It only runs when
        // that layout happens to exist on the machine executing the suite.
        var realStrm = ExampleRoot2 + "/" + ExampleStudio + "/" + ExampleCode + "/" + ExampleCode + ".strm";
        if (File.Exists(realStrm))
        {
            var vReal = NewVideo(realStrm);
            _prefix.Invoke(null, new object[] { vReal });
            Check("real entry: ShortcutPath == real mp4", vReal.ShortcutPath, RealMp4);
        }

        // ---- Postfix: defence in depth ----
        void PostfixRejects(string label, string shortcutPath, bool expectNonMedia = false)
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
            if (expectNonMedia)
            {
                Check($"postfix {label}: size not published", msi.Size, null);
            }
        }

        // ---- Postfix: defence in depth ----
        Sink.Clear();
        PostfixRejects("injection", Payload);
        PostfixRejects("absolute /etc/passwd", "/etc/passwd", expectNonMedia: true);
        PostfixRejects("absolute /etc/shadow", "/etc/shadow", expectNonMedia: true);
        PostfixRejects("ssh private key", "/home/jellyfin/.ssh/id_rsa", expectNonMedia: true);
        PostfixRejects("extensionless", ExampleRoot + "/movie", expectNonMedia: true);
        PostfixRejects(".txt", ExampleRoot + "/notes.txt", expectNonMedia: true);
        Check("postfix: rejected unsafe shortcut path logged",
            Sink.Any(s => s.Contains("STRMFIX: rejected unsafe shortcut path", StringComparison.Ordinal)), true);
        Check("postfix: non-media extension logged",
            Sink.Any(s => s.Contains("STRMFIX: rejected non-media extension", StringComparison.Ordinal)), true);

        // Traversal and prefix spoofing are range questions, so they are asserted with the narrowing
        // on - under the shipped default neither of those paths is out of range by definition.
        WithConfig(new[] { ExampleRoot }, null, () =>
        {
            Sink.Clear();
            var travVideo = NewVideo(normalStrm);
            travVideo.ShortcutPath = ExampleRoot + "/../library/a.mp4";
            var travMsi = new MediaSourceInfo
            {
                Path = normalStrm,
                Protocol = MediaProtocol.Http,
                IsRemote = true,
                Container = "strm",
                SupportsDirectStream = false,
                VideoType = VideoType.VideoFile,
            };
            _postfix.Invoke(null, new object[] { travVideo, travMsi });
            Check("postfix traversal: Path untouched", travMsi.Path, normalStrm);

            Sink.Clear();
            var evilVideo = NewVideo(normalStrm);
            evilVideo.ShortcutPath = ExampleRoot + "evil/x.mp4";
            var evilMsi = new MediaSourceInfo
            {
                Path = normalStrm,
                Protocol = MediaProtocol.Http,
                IsRemote = true,
                Container = "strm",
                SupportsDirectStream = false,
                VideoType = VideoType.VideoFile,
            };
            _postfix.Invoke(null, new object[] { evilVideo, evilMsi });
            Check("postfix prefix boundary: Path untouched", evilMsi.Path, normalStrm);
            Check("postfix prefix boundary: logged as out of range",
                Sink.Any(s => s.Contains("outside AllowedPathPrefixes", StringComparison.Ordinal)), true);
        });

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
            var realStrmPath = ExampleRoot2 + "/" + ExampleStudio + "/" + ExampleCode + "/" + ExampleCode + ".strm";
            var realVideo = NewVideo(realStrmPath);
            realVideo.ShortcutPath = RealMp4;
            var realMsi = new MediaSourceInfo
            {
                Path = realStrmPath,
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

    /// <summary>
    /// B1 regression: a symbolic link whose <i>name</i> satisfies the extension whitelist but whose
    /// <i>target</i> is not a media file must be denied.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The suite cannot assume it may create symbolic links: on Windows that needs
    /// <c>SeCreateSymbolicLinkPrivilege</c> (administrator, or Developer Mode). When the OS refuses,
    /// the scenario is reported as an explicit <c>SKIP</c> line with the reason - it must never be
    /// counted as a pass, because that would turn "we could not check" into "we checked and it is
    /// fine".
    /// </para>
    /// <para>
    /// The assertions are shaped so they would fail on the pre-B1 code and pass on the current one.
    /// Before B1, <c>Classify</c> stopped at <see cref="Path.GetExtension(string)"/> of the link name,
    /// so <c>evil.mp4 -&gt; secret.txt</c> answered <c>LocalFile</c>. The "old gates saw" assertion
    /// below pins that down explicitly: the resolved target must still be rejected by the extension
    /// gate on its own, i.e. the deny comes from looking at the target, not from the input being
    /// invalid for some unrelated reason.
    /// </para>
    /// </remarks>
    private static void RunSymbolicLinkRegression(MethodInfo classify, MethodInfo tryResolve)
    {
        // Everything lives under one scratch directory so cleanup is a single recursive delete.
        var root = Path.Combine(SelfTestDir, "symlinks");
        var mediaDir = Path.Combine(root, "media");
        var outsideDir = Path.Combine(root, "outside");

        try
        {
            Directory.CreateDirectory(mediaDir);
            Directory.CreateDirectory(outsideDir);
        }
        catch (Exception ex)
        {
            Skip("symbolic-link regression", "scratch directory could not be created: " + ex.Message);
            return;
        }

        // The non-media target. A .txt file is the realistic shape (a key, a config, /etc/shadow on
        // Unix); the point is that it is NOT in the media whitelist.
        var secret = Path.Combine(outsideDir, "secret.txt");
        var realMedia = Path.Combine(outsideDir, "real.mp4");
        File.WriteAllText(secret, "not a media file\n");
        File.WriteAllBytes(realMedia, new byte[512]);

        var evilLink = Path.Combine(mediaDir, "evil.mp4");        // link name passes, target does not
        var honestLink = Path.Combine(mediaDir, "honest.mp4");    // link name and target both media
        var danglingLink = Path.Combine(mediaDir, "dangling.mp4"); // target does not exist
        var linkDir = Path.Combine(root, "linkdir");              // directory link used as a path component
        var viaDirLink = Path.Combine(linkDir, "real.mp4");       // media reached *through* a dir link

        var created = new List<string>();
        var setupFailure = string.Empty;
        foreach (var (link, target, _) in new[]
                 {
                     (evilLink, secret, "file link to a non-media file"),
                     (honestLink, realMedia, "file link to a media file"),
                     (danglingLink, Path.Combine(outsideDir, "does-not-exist.mp4"), "dangling file link"),
                     (linkDir, outsideDir, "directory link"),
                 })
        {
            if (!TryCreateSymbolicLink(link, target, out var reason))
            {
                // One refusal is enough to make the whole scenario unrunnable: report it once, with
                // the OS reason, instead of silently skipping individual assertions.
                setupFailure = reason;
                break;
            }

            created.Add(link);
        }

        try
        {
            if (setupFailure.Length > 0)
            {
                Skip("symbolic-link regression", setupFailure);
                return;
            }

            // --- The vulnerability this test exists for ---
            // Old gates: the link name ends in .mp4, so the extension whitelist was satisfied and the
            // path was published as a local media source. Prove the target really is non-media so the
            // deny below can only come from resolving the link.
            Check("symlink: target itself is non-media (so a name-only gate would pass)",
                Path.GetExtension(secret).ToLowerInvariant(), ".txt");

            Check("symlink: evil.mp4 -> secret.txt is denied", VerdictOf(classify, evilLink), "Deny");
            var evilReason = ReasonOf(classify, evilLink);
            Check("symlink: deny reason names the link", evilReason.Contains("symbolic link", StringComparison.Ordinal), true);
            Check("symlink: deny reason names the non-media target",
                evilReason.Contains("non-media extension", StringComparison.Ordinal), true);
            Check("symlink: evil.mp4 -> secret.txt is not a local file",
                (bool)tryResolve.Invoke(null, new object?[] { evilLink, null, null })!, false);

            // The link name must not leak out as an accepted path either.
            var evilArgs = new object?[] { evilLink, null, null };
            classify.Invoke(null, evilArgs);
            Check("symlink: no resolved path published on deny", (string?)evilArgs[1], "");

            // --- Soft-linked libraries must keep working ---
            // Following the link and re-checking the target (rather than refusing links outright) is
            // what lets a media file behind a link through.
            Check("symlink: honest.mp4 -> real.mp4 is accepted", VerdictOf(classify, honestLink), "LocalFile");
            var honestArgs = new object?[] { honestLink, null, null };
            classify.Invoke(null, honestArgs);
            Check("symlink: accepted path is the resolved target, not the link",
                (string?)honestArgs[1], Path.GetFullPath(realMedia));

            // A link on a *directory* in the middle of the path redirects the leaf just as
            // effectively, so it has to be resolved as well.
            Check("symlink: media reached through a directory link is accepted",
                VerdictOf(classify, viaDirLink), "LocalFile");

            // --- A link whose target cannot be resolved is a deny, not a pass ---
            // The value's meaning would otherwise be settled later, outside this gate.
            Check("symlink: dangling link is denied", VerdictOf(classify, danglingLink), "Deny");
            Check("symlink: dangling link reason names the link",
                ReasonOf(classify, danglingLink).Contains("symbolic link", StringComparison.Ordinal), true);

            // --- Range gate runs against the target ---
            // A link that sits inside the allowed tree but points outside it is the escape the range
            // gate exists to stop, so the comparison uses the resolved path.
            WithConfigStatic(new[] { mediaDir }, () =>
            {
                Check("symlink: honest link inside range accepted (target outside is a deliberate tightening)",
                    VerdictOf(classify, honestLink), "Deny");
                Check("symlink: range deny reason names the link",
                    ReasonOf(classify, honestLink).Contains("symbolic link", StringComparison.Ordinal), true);
            });
        }
        finally
        {
            foreach (var link in created)
            {
                try
                {
                    // Remove the link itself; Directory.Delete on a symlink to a directory must not
                    // recurse into the target.
                    if (Directory.Exists(link) && new DirectoryInfo(link).LinkTarget is not null)
                    {
                        Directory.Delete(link, recursive: false);
                    }
                    else if (File.Exists(link) || new FileInfo(link).LinkTarget is not null)
                    {
                        File.Delete(link);
                    }
                }
#pragma warning disable CA1031 // Cleanup must never mask a test result.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
        }
    }

    /// <summary>
    /// Creates a symbolic link, reporting the OS refusal instead of throwing.
    /// </summary>
    /// <remarks>
    /// Windows needs <c>SeCreateSymbolicLinkPrivilege</c>: an elevated process, or Developer Mode
    /// enabled. The caller turns a <see langword="false"/> into a printed SKIP with this reason, so
    /// the run never looks like it verified the link gate when it did not.
    /// </remarks>
    private static bool TryCreateSymbolicLink(string linkPath, string targetPath, out string reason)
    {
        reason = string.Empty;

        try
        {
            // Directory.CreateSymbolicLink / File.CreateSymbolicLink pick the right kind, so a
            // directory target does not need a separate branch here.
            if (Directory.Exists(targetPath))
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
            }
            else
            {
                File.CreateSymbolicLink(linkPath, targetPath);
            }

            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            reason = "SeCreateSymbolicLinkPrivilege unavailable (run elevated or enable Windows " +
                     "Developer Mode): " + ex.Message;
        }
        catch (IOException ex)
        {
            reason = "the filesystem refused the link (does it support reparse points?): " + ex.Message;
        }
        catch (PlatformNotSupportedException ex)
        {
            reason = "symbolic links are not supported on this platform: " + ex.Message;
        }
#pragma warning disable CA1031 // Any other refusal is still a skip with a reason, never a pass.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            reason = ex.GetType().Name + ": " + ex.Message;
        }

        return false;
    }

    /// <summary>
    /// Prints a SKIP line for a scenario the OS would not let the suite set up.
    /// </summary>
    /// <remarks>
    /// Deliberately <b>not</b> counted in <c>_failures</c> and deliberately loud: the exit code stays
    /// 0 for the rest of the suite, but the line is impossible to mistake for a pass. A silent skip
    /// would let a broken link gate ship.
    /// </remarks>
    private static void Skip(string scenario, string reason)
    {
        Console.WriteLine($"SKIP  {scenario}: {reason}");
    }

    /// <summary>Classifies a value and returns the verdict name.</summary>
    private static string VerdictOf(MethodInfo classify, string input)
        => classify.Invoke(null, new object?[] { input, null, null })!.ToString()!;

    /// <summary>Classifies a value and returns the rejection reason.</summary>
    private static string ReasonOf(MethodInfo classify, string input)
    {
        var args = new object?[] { input, null, null };
        classify.Invoke(null, args);
        return args[2] as string ?? string.Empty;
    }

    /// <summary>
    /// Applies <c>AllowedPathPrefixes</c> for the duration of <paramref name="body"/>.
    /// </summary>
    /// <remarks>
    /// The instance-based <c>WithConfig</c> lives inside <c>RunAfter</c> because it closes over the
    /// reflection handles resolved there; the link regression needs the same thing but runs from a
    /// separate method, so it gets a static helper over the same fields.
    /// </remarks>
    private static void WithConfigStatic(string[]? prefixes, Action body)
    {
        var configPrefixes = _configType.GetProperty("AllowedPathPrefixes")!;
        var configExtra = _configType.GetProperty("ExtraAllowedExtensions")!;
        var savedPrefixes = (string[])configPrefixes.GetValue(_config)!;
        var savedExtra = (string[])configExtra.GetValue(_config)!;
        try
        {
            configPrefixes.SetValue(_config, prefixes ?? Array.Empty<string>());
            configExtra.SetValue(_config, Array.Empty<string>());
            body();
        }
        finally
        {
            configPrefixes.SetValue(_config, savedPrefixes);
            configExtra.SetValue(_config, savedExtra);
        }
    }

    private static Video NewVideo(string strmPath)
    {
        var video = (Video)Activator.CreateInstance(typeof(Video))!;
        video.Path = strmPath;
        video.IsShortcut = true;
        video.ShortcutPath = "http://127.0.0.1:18096/stale";
        return video;
    }

    /// <summary>
    /// Seeds <c>Plugin.Instance</c> so PathPolicy reads the configuration object this suite drives.
    /// </summary>
    /// <remarks>
    /// The real Plugin constructor needs IApplicationPaths + IXmlSerializer; both are only used to
    /// locate and read the XML file, which this harness does not want. An uninitialized instance with
    /// its <c>_configuration</c> field filled is enough for <c>Plugin.Instance.Configuration</c> and
    /// keeps the production code path (no test hooks in the plugin) intact.
    /// </remarks>
    private static void SeedPluginInstance(Type pluginType, object config)
    {
        var instance = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(pluginType);

        var configField = FindField(pluginType, "_configuration")!;
        var syncLockField = FindField(pluginType, "_configurationSyncLock")!;
        syncLockField.SetValue(instance, Activator.CreateInstance(syncLockField.FieldType));
        configField.SetValue(instance, config);

        pluginType.GetField("<Instance>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static)!
            .SetValue(null, instance);
    }

    private static FieldInfo? FindField(Type type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            var field = current.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            if (field is not null)
            {
                return field;
            }
        }

        return null;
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
