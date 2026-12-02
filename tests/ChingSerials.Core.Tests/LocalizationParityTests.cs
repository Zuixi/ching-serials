using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace ChingSerials.Core.Tests;

public sealed partial class LocalizationParityTests
{
    [GeneratedRegex(@"(?:x:Uid|\w+:Res\.Key)\s*=\s*""([^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex XamlUidRegex();

    [GeneratedRegex(@"(?:_localization|localization|loc)\.(?:GetString|Format)\(\s*""([^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex LocalizationCallRegex();

    [GeneratedRegex(@"(?:TitleResourceKey|DisplayNameKey)\s*=>\s*""([^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex ResourceKeyPropertyRegex();

    [GeneratedRegex(@"\{(\d+)(?:[^}]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex FormatPlaceholderRegex();

    [Fact]
    public void ResourcesResw_EnUsAndZhCn_HaveIdenticalNonEmptyKeySets()
    {
        var enUs = LoadResw(GetReswPath("en-US"));
        var zhCn = LoadResw(GetReswPath("zh-CN"));

        Assert.True(enUs.Count >= 100, $"Expected at least 100 en-US keys, found {enUs.Count}.");

        var missingInZhCn = enUs.Keys.Except(zhCn.Keys, StringComparer.Ordinal).OrderBy(static k => k).ToArray();
        var extraInZhCn = zhCn.Keys.Except(enUs.Keys, StringComparer.Ordinal).OrderBy(static k => k).ToArray();
        var emptyInEnUs = enUs.Where(static kv => string.IsNullOrWhiteSpace(kv.Value)).Select(static kv => kv.Key).ToArray();
        var emptyInZhCn = zhCn.Where(static kv => string.IsNullOrWhiteSpace(kv.Value)).Select(static kv => kv.Key).ToArray();

        Assert.Empty(missingInZhCn);
        Assert.Empty(extraInZhCn);
        Assert.Empty(emptyInEnUs);
        Assert.Empty(emptyInZhCn);
    }

    [Fact]
    public void ResourcesResw_FormatPlaceholders_MatchBetweenLocales()
    {
        var enUs = LoadResw(GetReswPath("en-US"));
        var zhCn = LoadResw(GetReswPath("zh-CN"));
        var mismatches = new List<string>();

        foreach (var (key, enValue) in enUs)
        {
            if (!zhCn.TryGetValue(key, out var zhValue))
            {
                continue;
            }

            var enSlots = ExtractPlaceholderIndices(enValue);
            var zhSlots = ExtractPlaceholderIndices(zhValue);
            if (!enSlots.SetEquals(zhSlots))
            {
                mismatches.Add($"{key}: en-US has {{{string.Join(",", enSlots)}}} vs zh-CN has {{{string.Join(",", zhSlots)}}}");
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public void AppXamlLocalizationKeys_AllExistInBothReswFiles()
    {
        var enUs = LoadResw(GetReswPath("en-US"));
        var zhCn = LoadResw(GetReswPath("zh-CN"));
        var appDir = GetAppDir();
        var missing = new List<string>();

        foreach (var xamlFile in Directory.GetFiles(appDir, "*.xaml", SearchOption.AllDirectories)
            .Where(static f => !IsBuildArtifactPath(f)))
        {
            var content = File.ReadAllText(xamlFile);
            foreach (Match match in XamlUidRegex().Matches(content))
            {
                var uid = match.Groups[1].Value;
                var prefix = uid + ".";
                var hasEn = enUs.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));
                var hasZh = zhCn.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));
                if (!hasEn || !hasZh)
                {
                    missing.Add($"{Path.GetRelativePath(appDir, xamlFile)}: x:Uid='{uid}' missing in {(hasEn ? "zh-CN" : hasZh ? "en-US" : "en-US & zh-CN")}");
                }
            }
        }

        Assert.Empty(missing);
    }

    [Fact]
    public void CodeLocalizationKeys_AllExistInBothReswFiles()
    {
        var enUs = LoadResw(GetReswPath("en-US"));
        var zhCn = LoadResw(GetReswPath("zh-CN"));
        var srcDir = GetSrcDir();
        var missing = new List<string>();

        foreach (var csFile in Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(static f => !IsBuildArtifactPath(f)))
        {
            var content = File.ReadAllText(csFile);
            foreach (Match match in LocalizationCallRegex().Matches(content))
            {
                CheckKey(match.Groups[1].Value, csFile);
            }

            foreach (Match match in ResourceKeyPropertyRegex().Matches(content))
            {
                CheckKey(match.Groups[1].Value, csFile);
            }
        }

        Assert.Empty(missing);

        void CheckKey(string key, string file)
        {
            var hasEn = enUs.ContainsKey(key);
            var hasZh = zhCn.ContainsKey(key);
            if (!hasEn || !hasZh)
            {
                missing.Add($"{Path.GetRelativePath(srcDir, file)}: key '{key}' missing in {(hasEn ? "zh-CN" : hasZh ? "en-US" : "en-US & zh-CN")}");
            }
        }
    }

    private static Dictionary<string, string> LoadResw(string path)
    {
        Assert.True(File.Exists(path), $"Missing resource file: {path}");
        var doc = XDocument.Load(path);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var data in doc.Root?.Elements("data") ?? [])
        {
            var name = data.Attribute("name")?.Value;
            Assert.False(string.IsNullOrWhiteSpace(name), $"Unnamed <data> entry in {path}");
            Assert.True(map.TryAdd(name!, data.Element("value")?.Value ?? string.Empty), $"Duplicate key '{name}' in {path}");
        }

        return map;
    }

    private static HashSet<string> ExtractPlaceholderIndices(string value)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in FormatPlaceholderRegex().Matches(value))
        {
            set.Add(match.Groups[1].Value);
        }

        return set;
    }

    private static bool IsBuildArtifactPath(string filePath)
    {
        var normalized = filePath.Replace('\\', '/');
        return normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetReswPath(string locale) =>
        Path.Combine(GetAppDir(), "Strings", locale, "Resources.resw");

    private static string GetAppDir() =>
        Path.Combine(GetSrcDir(), "ChingSerials.App");

    private static string GetSrcDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "ChingSerials.App", "ChingSerials.App.csproj");
            if (File.Exists(candidate))
            {
                return Path.Combine(dir.FullName, "src");
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository src/ directory.");
    }
}
