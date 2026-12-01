using System;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Runtime.Loader;
using System.Text.Json;
using System.Xml.Serialization;

// Verifies that the new configuration surface round-trips through XmlSerializer exactly the way
// Jellyfin's BasePlugin<T>.LoadConfiguration/SaveConfiguration does. A serialization failure here
// would make the plugin fail to load in production, so it is checked before shipping.
internal static class Program
{
    private static int _failures;

    public static int Main(string[] args)
    {
        var outDir = args.Length > 0 ? args[0] : ResolveDir("STRMFIX_OUT", "out");
        var jfBin = args.Length > 1 ? args[1] : ResolveDir("STRMFIX_JFBIN", "jfbin");

        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            foreach (var dir in new[] { jfBin, outDir })
            {
                var candidate = Path.Combine(dir, name.Name + ".dll");
                if (File.Exists(candidate))
                {
                    return context.LoadFromAssemblyPath(candidate);
                }
            }

            return null;
        };

        var plugin = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(outDir, "StrmLocalPathFix.dll"));
        var configType = plugin.GetType("StrmLocalPathFix.PluginConfiguration", throwOnError: true)!;
        Console.WriteLine($"config: {configType.FullName} from {plugin.GetName().Version}");

        var serializer = new XmlSerializer(configType);

        // 1. A brand new configuration must serialize the array as repeated <string> elements.
        var fresh = Activator.CreateInstance(configType)!;
        string xml;
        using (var writer = new StringWriter())
        {
            serializer.Serialize(writer, fresh);
            xml = writer.ToString();
        }

        Console.WriteLine("--- serialized (fresh) ---");
        Console.WriteLine(xml.Trim());

        Check("serializes AllowedPathPrefixes element", Regex.IsMatch(xml, @"<AllowedPathPrefixes\s*/?>"), true);
        Check("default has no prefixes (no directory restriction)", xml.Contains("<string>/mnt/media</string>"), false);
        Check("serializes ExtraAllowedExtensions element", Regex.IsMatch(xml, @"<ExtraAllowedExtensions\s*/?>"), true);
        Check("does not serialize IsHealthy", xml.Contains("IsHealthy"), false);
        Check("does not serialize HealthStatus", xml.Contains("HealthStatus"), false);

        // 2. Round-trip keeps the value.
        using (var reader = new StringReader(xml))
        {
            var restored = serializer.Deserialize(reader)!;
            var value = Read(restored, "AllowedPathPrefixes");
            Check("round-trip keeps prefix count", ((Array)value!).Length, 0);
            Check("round-trip keeps extended suffix count", ((Array)Read(restored, "ExtraAllowedExtensions")!).Length, 0);
            Check("round-trip keeps Enabled", Read(restored, "Enabled"), true);
        }

        // 3. The XML Jellyfin has on disk today (only Enabled/VerboseLogging) must still load. The
        //    absent array means "no directory restriction", which is the shipped default.
        const string LegacyXml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
            "  <Enabled>true</Enabled>\n" +
            "  <VerboseLogging>false</VerboseLogging>\n" +
            "</PluginConfiguration>\n";

        using (var reader = new StringReader(LegacyXml))
        {
            var legacy = serializer.Deserialize(reader)!;
            var value = Read(legacy, "AllowedPathPrefixes");
            Check("legacy xml: prefix array not null", value is not null, true);
            Check("legacy xml: empty means unrestricted", ((Array)value!).Length, 0);
            Check("legacy xml: extensions default empty", ((Array)Read(legacy, "ExtraAllowedExtensions")!).Length, 0);
        }

        // 4. A custom two-prefix configuration must survive a save/load cycle.
        var custom = Activator.CreateInstance(configType)!;
        Set(custom, "AllowedPathPrefixes", new[] { "/mnt/media", "/media/library" });
        Set(custom, "ExtraAllowedExtensions", new[] { "qsv", ".m2ts" });
        string customXml;
        using (var writer = new StringWriter())
        {
            serializer.Serialize(writer, custom);
            customXml = writer.ToString();
        }

        using (var reader = new StringReader(customXml))
        {
            var restored = serializer.Deserialize(reader)!;
            var value = (Array)Read(restored, "AllowedPathPrefixes")!;
            Check("custom: prefix count", value.Length, 2);
            Check("custom: first prefix", value.GetValue(0), "/mnt/media");
            Check("custom: second prefix", value.GetValue(1), "/media/library");
            var extras = (Array)Read(restored, "ExtraAllowedExtensions")!;
            Check("custom: extra suffix count", extras.Length, 2);
            Check("custom: extra suffix value", extras.GetValue(0), "qsv");
        }

        // 5. The REST endpoint GET /Plugins/{guid}/Configuration serializes this object with
        //    System.Text.Json. Read-only computed properties must not break it.
        var jsonOptions = new JsonSerializerOptions();
        string json;
        try
        {
            json = JsonSerializer.Serialize(fresh, jsonOptions);
            Check("json serialize does not throw", true, true);
        }
        catch (Exception ex)
        {
            json = string.Empty;
            Check("json serialize does not throw: " + ex.Message, false, true);
        }

        Console.WriteLine($"json: {json}");

        // Round-trip the JSON the way a config POST would (extra read-only members must be ignored,
        // not rejected).
        try
        {
            var fromJson = JsonSerializer.Deserialize(json, configType, jsonOptions)!;
            var value = (Array)Read(fromJson, "AllowedPathPrefixes")!;
            Check("json round-trip keeps empty prefix array", value.Length, 0);
        }
        catch (Exception ex)
        {
            Check("json round-trip does not throw: " + ex.Message, false, true);
        }

        Console.WriteLine(_failures == 0 ? "CONFIG: PASS" : $"CONFIG: FAILED ({_failures})");
        return _failures;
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

    private static object? Read(object instance, string property)
        => instance.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance)!.GetValue(instance);

    private static void Set(object instance, string property, object value)
        => instance.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance)!.SetValue(instance, value);

    private static void Check(string name, object? actual, object? expected)
    {
        var ok = Equals(actual?.ToString(), expected?.ToString());
        if (!ok)
        {
            _failures++;
        }

        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}: actual='{actual}' expected='{expected}'");
    }
}
