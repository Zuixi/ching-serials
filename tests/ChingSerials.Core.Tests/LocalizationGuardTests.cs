using System.Xml.Linq;
using Xunit;

namespace ChingSerials.Core.Tests;

public sealed class LocalizationGuardTests
{
    private static readonly string[] _supportedLocales = ["en-US", "zh-CN"];

    [Fact]
    public void ResourceFiles_HaveIdenticalKeySetsAcrossLocales()
    {
        var stringsDir = FindStringsDirectory();
        var keysByLocale = _supportedLocales.ToDictionary(
            static locale => locale,
            locale => ReadResourceKeys(Path.Combine(stringsDir, locale, "Resources.resw")));

        var referenceKeys = keysByLocale["en-US"];
        Assert.NotEmpty(referenceKeys);

        foreach (var locale in _supportedLocales.Where(static l => l != "en-US"))
        {
            var missing = referenceKeys.Except(keysByLocale[locale], StringComparer.Ordinal).ToArray();
            var extra = keysByLocale[locale].Except(referenceKeys, StringComparer.Ordinal).ToArray();

            Assert.True(
                missing.Length == 0 && extra.Length == 0,
                $"Locale '{locale}' drifted from en-US. Missing: [{string.Join(", ", missing)}]; Extra: [{string.Join(", ", extra)}]");
        }
    }

    [Fact]
    public void ResourceFiles_HaveNoDuplicateOrBlankKeys()
    {
        var stringsDir = FindStringsDirectory();
        foreach (var locale in _supportedLocales)
        {
            var path = Path.Combine(stringsDir, locale, "Resources.resw");
            Assert.True(File.Exists(path), $"Missing resource file: {path}");

            var keys = XDocument.Load(path)
                .Descendants("data")
                .Select(static element => (string?)element.Attribute("name") ?? string.Empty)
                .ToList();

            var blankCount = keys.Count(static key => string.IsNullOrWhiteSpace(key));
            Assert.True(blankCount == 0, $"Locale '{locale}' has {blankCount} blank resource key(s).");

            var duplicates = keys
                .GroupBy(static key => key, StringComparer.Ordinal)
                .Where(static group => group.Count() > 1)
                .Select(static group => group.Key)
                .ToArray();

            Assert.True(
                duplicates.Length == 0,
                $"Locale '{locale}' has duplicate resource key(s): [{string.Join(", ", duplicates)}]");
        }
    }

    [Fact]
    public void ResourceFiles_HaveNoEmptyValues()
    {
        var stringsDir = FindStringsDirectory();
        foreach (var locale in _supportedLocales)
        {
            var path = Path.Combine(stringsDir, locale, "Resources.resw");
            Assert.True(File.Exists(path), $"Missing resource file: {path}");

            var emptyKeys = XDocument.Load(path)
                .Descendants("data")
                .Where(static element => string.IsNullOrWhiteSpace(element.Element("value")?.Value))
                .Select(static element => (string?)element.Attribute("name") ?? string.Empty)
                .ToArray();

            Assert.True(emptyKeys.Length == 0, $"Locale '{locale}' has empty resource values: [{string.Join(", ", emptyKeys)}]");
        }
    }

    private static HashSet<string> ReadResourceKeys(string reswPath)
    {
        Assert.True(File.Exists(reswPath), $"Missing resource file: {reswPath}");
        return XDocument.Load(reswPath)
            .Descendants("data")
            .Select(static element => (string?)element.Attribute("name") ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string FindStringsDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "ChingSerials.App", "Strings");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate src/ChingSerials.App/Strings from test output directory.");
    }
}
