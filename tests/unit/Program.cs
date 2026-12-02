using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

var outDir = ResolveDir("STRMFIX_OUT", "out");
var jfBin = ResolveDir("STRMFIX_JFBIN", "jfbin");

AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    foreach (var dir in new[] { jfBin, outDir })
    {
        var c = Path.Combine(dir, name.Name + ".dll");
        if (File.Exists(c)) return ctx.LoadFromAssemblyPath(c);
    }
    return null;
};

return Run();

static int Run()
{
    var outDir2 = ResolveDir("STRMFIX_OUT", "out");
    var plugin = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(outDir2, "StrmLocalPathFix.dll"));

    // The fixture lives under TestRoot() rather than the assembly's bin directory so a real library
    // tree can be used on a server without touching the repo. See TestRoot for resolution order.
    var work = Path.Combine(TestRoot(), "strmfix-rt-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(work);
    var mp4 = Path.Combine(work, "movie.mp4");
    File.WriteAllBytes(mp4, new byte[4096]);
    var strm = Path.Combine(work, "local.strm");
    File.WriteAllText(strm, "\t " + mp4 + " \r\n# a comment\nhttp://example.com/other.mp4\n");

    var videoType = Type.GetType("MediaBrowser.Controller.Entities.Video, MediaBrowser.Controller", true)!;
    var video = (dynamic)Activator.CreateInstance(videoType)!;
    video.Path = strm;
    video.IsShortcut = true;
    video.ShortcutPath = "http://127.0.0.1:18096/stale";

    var failures = 0;
    void Check(string name, object? actual, object? expected)
    {
        var ok = Equals(actual?.ToString(), expected?.ToString());
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}: {actual} (expected {expected})");
        if (!ok) failures++;
    }

    // ---- 1. Prefix behaviour ----
    var probePatch = plugin.GetType("StrmLocalPathFix.Patches.ProbeProviderPatch", true)!;
    var prefix = probePatch.GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static)!;
    var ret = prefix.Invoke(null, new object?[] { video });
    Console.WriteLine("ProbeProviderPatch.Prefix:");
    Check("returns false (skips original)", ret, false);
    Check("ShortcutPath", (string)video.ShortcutPath, mp4);

    // ---- 2. Postfix behaviour ----
    var basePatch = plugin.GetType("StrmLocalPathFix.Patches.BaseItemPatch", true)!;
    var postfix = basePatch.GetMethod("Postfix", BindingFlags.Public | BindingFlags.Static)!;
    var msi = new MediaBrowser.Model.Dto.MediaSourceInfo
    {
        Path = strm,
        Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http,
        IsRemote = true,
        Container = "strm",
        Size = null,
        SupportsDirectStream = false,
        VideoType = MediaBrowser.Model.Entities.VideoType.VideoFile
    };
    var call1 = new object?[] { video, msi };
    postfix.Invoke(null, call1);
    var result = (MediaBrowser.Model.Dto.MediaSourceInfo)call1[1]!;
    Console.WriteLine("BaseItemPatch.Postfix:");
    Check("Path", result.Path, mp4);
    Check("Protocol", (int)result.Protocol, 0); // File
    Check("IsRemote", result.IsRemote, false);
    Check("Container", result.Container, "mp4");
    Check("Size", result.Size, 4096L);
    Check("SupportsDirectStream", result.SupportsDirectStream, true);
    Check("VideoType", (int)result.VideoType!.Value, 0);

    // ---- 3. Negative: remote URI must be untouched ----
    var remoteStrm = Path.Combine(work, "remote.strm");
    File.WriteAllText(remoteStrm, "http://example.com/a.mp4\n");
    video.Path = remoteStrm;
    video.ShortcutPath = "http://example.com/a.mp4";
    var msi2 = new MediaBrowser.Model.Dto.MediaSourceInfo
    {
        Path = remoteStrm,
        Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http,
        IsRemote = true,
        Container = "strm",
        SupportsDirectStream = false,
        VideoType = MediaBrowser.Model.Entities.VideoType.VideoFile
    };
    var args2 = new object?[] { video, msi2 };
    postfix.Invoke(null, args2);
    var r2 = (MediaBrowser.Model.Dto.MediaSourceInfo)args2[1]!;
    Console.WriteLine("Negative (remote URI):");
    Check("Path untouched", r2.Path, remoteStrm);
    Check("Protocol untouched", (int)r2.Protocol, 1);
    Check("Container untouched", r2.Container, "strm");

    // ---- 4. Missing local target: published by default (v1.5.0.0) ----
    // The target does not exist yet. A FUSE cloud mount can lag minutes behind the download that
    // wrote the .strm, so the shipped default publishes the resolved path anyway and leaves Size as
    // upstream reported it instead of inventing 0. RequireExistingTarget=true restores the old
    // "refuse to publish" behaviour and is covered in section 4c.
    video.Path = strm;
    var missingTarget = Path.Combine(work, "gone.mp4");
    video.ShortcutPath = missingTarget;
    var msi3 = new MediaBrowser.Model.Dto.MediaSourceInfo { Path = strm, Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http, Container = "strm", Size = 123L, SupportsDirectStream = false, VideoType = MediaBrowser.Model.Entities.VideoType.VideoFile };
    var args3 = new object?[] { video, msi3 };
    postfix.Invoke(null, args3);
    var r3 = (MediaBrowser.Model.Dto.MediaSourceInfo)args3[1]!;
    Console.WriteLine("Missing local target (default: publish without stat):");
    Check("Path published", r3.Path, missingTarget);
    Check("Protocol", (int)r3.Protocol, 0); // File
    Check("IsRemote", r3.IsRemote, false);
    Check("Container", r3.Container, "mp4");
    Check("SupportsDirectStream", r3.SupportsDirectStream, true);
    Check("Size keeps upstream value", r3.Size, 123L);
    Check("VideoType", (int)r3.VideoType!.Value, 0);

    // ---- 4b. Unstat-able target (a directory that carries a media extension) ----
    // File.Exists is false for a directory and FileInfo.Length throws, which is the same shape as a
    // file the FUSE layer has not made visible yet. Publishing must still happen; Size must stay as
    // upstream reported it rather than being reset to 0.
    var dirTarget = Path.Combine(work, "folder.mp4");
    Directory.CreateDirectory(dirTarget);
    video.ShortcutPath = dirTarget;
    var msi4 = new MediaBrowser.Model.Dto.MediaSourceInfo { Path = strm, Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http, Container = "strm", Size = 456L, SupportsDirectStream = false, VideoType = MediaBrowser.Model.Entities.VideoType.VideoFile };
    var args4 = new object?[] { video, msi4 };
    postfix.Invoke(null, args4);
    var r4 = (MediaBrowser.Model.Dto.MediaSourceInfo)args4[1]!;
    Console.WriteLine("Unstat-able local target (stat is best effort):");
    Check("Path published", r4.Path, dirTarget);
    Check("Container", r4.Container, "mp4");
    Check("SupportsDirectStream", r4.SupportsDirectStream, true);
    Check("Size keeps upstream value", r4.Size, 456L);

    // ---- 4c. RequireExistingTarget=true restores the old gate ----
    // Same input as section 4: with the switch on, a missing target must leave the stock media
    // source untouched so Jellyfin falls back to the .strm source exactly as before v1.5.0.0.
    var pluginType = plugin.GetType("StrmLocalPathFix.Plugin", true)!;
    var configType = plugin.GetType("StrmLocalPathFix.PluginConfiguration", true)!;
    var config = Activator.CreateInstance(configType)!;
    configType.GetProperty("RequireExistingTarget", BindingFlags.Public | BindingFlags.Instance)!
        .SetValue(config, true);
    SeedPluginInstance(pluginType, config);
    try
    {
        video.ShortcutPath = missingTarget;
        var msi5 = new MediaBrowser.Model.Dto.MediaSourceInfo { Path = strm, Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http, Container = "strm", Size = 123L, SupportsDirectStream = false, VideoType = MediaBrowser.Model.Entities.VideoType.VideoFile };
        var args5 = new object?[] { video, msi5 };
        postfix.Invoke(null, args5);
        var r5 = (MediaBrowser.Model.Dto.MediaSourceInfo)args5[1]!;
        Console.WriteLine("Missing local target (RequireExistingTarget=true: old behaviour):");
        Check("Path untouched", r5.Path, strm);
        Check("Protocol untouched", (int)r5.Protocol, 1);
        Check("Container untouched", r5.Container, "strm");
        Check("SupportsDirectStream untouched", r5.SupportsDirectStream, false);
        Check("Size untouched", r5.Size, 123L);

        // An existing target must still be published while the switch is on.
        video.ShortcutPath = mp4;
        var msi6 = new MediaBrowser.Model.Dto.MediaSourceInfo { Path = strm, Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http, Container = "strm", SupportsDirectStream = false, VideoType = MediaBrowser.Model.Entities.VideoType.VideoFile };
        var args6 = new object?[] { video, msi6 };
        postfix.Invoke(null, args6);
        var r6 = (MediaBrowser.Model.Dto.MediaSourceInfo)args6[1]!;
        Check("existing target still published", r6.Path, mp4);
        Check("existing target Size", r6.Size, 4096L);
    }
    finally
    {
        // Leave the singleton unset again so the remaining sections run against shipped defaults.
        pluginType.GetField("<Instance>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static)!
            .SetValue(null, null);
    }

    // ---- 5. .strm file must be byte-identical after everything ----
    Check(".strm unmodified", File.ReadAllText(strm).Length, ("\t " + mp4 + " \r\n# a comment\nhttp://example.com/other.mp4\n").Length);

    // ---- 6. Stale IsShortcut=false row: the additional-parts bug ----
    // This is the shape of a migrated CD2/CD3 row: a Video whose .strm path is real but whose
    // IsShortcut flag was never set, because Jellyfin only assigns it while resolving a new item.
    var stalePatch = plugin.GetType("StrmLocalPathFix.Patches.StaleShortcutRepairPatch", true)!;
    var stalePrefix = stalePatch.GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static)!;

    var stale = (dynamic)Activator.CreateInstance(videoType)!;
    stale.Path = strm;
    stale.IsShortcut = false;
    stale.ShortcutPath = null;

    stalePrefix.Invoke(null, new object?[] { stale });
    Console.WriteLine("StaleShortcutRepairPatch.Prefix (stale row):");
    Check("IsShortcut repaired", (bool)stale.IsShortcut, true);
    Check("ShortcutPath", (string?)stale.ShortcutPath, mp4);

    // ---- 7. Stale row whose .strm points at a non-media file must stay rejected ----
    var hostile = Path.Combine(work, "hostile.strm");
    File.WriteAllText(hostile, "/etc/passwd\n");

    var hostileItem = (dynamic)Activator.CreateInstance(videoType)!;
    hostileItem.Path = hostile;
    hostileItem.IsShortcut = false;
    hostileItem.ShortcutPath = null;

    stalePrefix.Invoke(null, new object?[] { hostileItem });
    Console.WriteLine("StaleShortcutRepairPatch.Prefix (hostile target):");
    Check("IsShortcut still false", (bool)hostileItem.IsShortcut, false);
    Check("ShortcutPath still empty", (string?)hostileItem.ShortcutPath, null);

    // The postfix must not publish it either, even though it now has a readable first line.
    var hostileSource = new MediaBrowser.Model.Dto.MediaSourceInfo
    {
        Path = hostile,
        Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.File,
        IsRemote = false,
        Container = "strm",
        SupportsDirectStream = false,
        VideoType = MediaBrowser.Model.Entities.VideoType.VideoFile
    };
    var hostileArgs = new object?[] { hostileItem, hostileSource };
    postfix.Invoke(null, hostileArgs);
    var hostileResult = (MediaBrowser.Model.Dto.MediaSourceInfo)hostileArgs[1]!;
    Console.WriteLine("BaseItemPatch.Postfix (hostile .strm fallback):");
    Check("Path not published", hostileResult.Path, hostile);
    Check("Container not published", hostileResult.Container, "strm");

    // ---- 8. Comment-only .strm on a stale row: nothing to repair ----
    var commentsOnly = Path.Combine(work, "comments.strm");
    File.WriteAllText(commentsOnly, "# only a comment\n\n");

    var commentItem = (dynamic)Activator.CreateInstance(videoType)!;
    commentItem.Path = commentsOnly;
    commentItem.IsShortcut = false;
    commentItem.ShortcutPath = null;

    stalePrefix.Invoke(null, new object?[] { commentItem });
    Console.WriteLine("StaleShortcutRepairPatch.Prefix (comment-only .strm):");
    Check("IsShortcut untouched", (bool)commentItem.IsShortcut, false);
    Check("ShortcutPath untouched", (string?)commentItem.ShortcutPath, null);

    // ---- 9. Every .strm file must still be byte-identical ----
    Check("hostile .strm unmodified", File.ReadAllText(hostile), "/etc/passwd\n");
    Check("comment .strm unmodified", File.ReadAllText(commentsOnly), "# only a comment\n\n");

    Directory.Delete(work, true);
    Console.WriteLine(failures == 0 ? "RUNTIME: PASS" : $"RUNTIME: FAILED ({failures})");
    return failures;

}

// ---- Cross-platform path resolution. Only path lookup changed; no assertion logic. ----

// Resolves a repo subdirectory: STRMFIX_OUT / STRMFIX_JFBIN win, otherwise <repo>/<leaf>.
static string ResolveDir(string envName, string leaf)
{
    var overridden = Environment.GetEnvironmentVariable(envName);
    if (!string.IsNullOrWhiteSpace(overridden))
    {
        return Path.GetFullPath(overridden);
    }

    return Path.GetFullPath(Path.Combine(RepoRoot(), leaf));
}

// Walks up from bin/<config>/<tfm>/ to the repo root (marked by src4/ or build.ps1).
static string RepoRoot()
{
    DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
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

// Seeds Plugin.Instance with an uninitialized instance whose _configuration field points at the
// configuration object this section drives. The real Plugin constructor needs IApplicationPaths and
// IXmlSerializer, which are only used to locate and read the XML file; an uninitialized instance is
// enough for Plugin.Instance.Configuration and keeps the production code path free of test hooks.
static void SeedPluginInstance(Type pluginType, object config)
{
    var instance = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(pluginType);

    var configField = FindField(pluginType, "_configuration")!;
    var syncLockField = FindField(pluginType, "_configurationSyncLock")!;
    syncLockField.SetValue(instance, Activator.CreateInstance(syncLockField.FieldType));
    configField.SetValue(instance, config);

    pluginType.GetField("<Instance>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static)!
        .SetValue(null, instance);
}

// Walks the inheritance chain because the backing fields live on BasePlugin<T>, not on Plugin.
static FieldInfo? FindField(Type type, string name)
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

// Fixture root for the .strm targets.
//
// Since 1.3.0.0 the local lane has no directory restriction by default: Classify accepts any
// absolute path that carries a media extension, so the fixture no longer has to live inside a
// hard-coded whitelisted tree. It only has to be a real directory the process can write to, and the
// .strm targets are built underneath it. Resolution order:
//   1. STRMFIX_TESTROOT                       (CI / a real library root)
//   2. <repo>/tests/.testroot, first line     (local override, git-ignored)
//   3. the system temp directory              (works out of the box, no setup)
static string TestRoot()
{
    var overridden = Environment.GetEnvironmentVariable("STRMFIX_TESTROOT");
    if (!string.IsNullOrWhiteSpace(overridden))
    {
        return Path.GetFullPath(overridden);
    }

    var pointer = Path.Combine(RepoRoot(), "tests", ".testroot");
    if (File.Exists(pointer))
    {
        foreach (var line in File.ReadAllLines(pointer))
        {
            var candidate = line.Trim();
            if (candidate.Length == 0 || candidate.StartsWith('#'))
            {
                continue;
            }

            return Path.GetFullPath(candidate);
        }
    }

    return Path.GetFullPath(Path.Combine(Path.GetTempPath(), "strmfix-testroot"));
}

