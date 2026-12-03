using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace ChingSerials.Core.Tests;

/// <summary>
/// Z10 invariants: the fixed-layout <see cref="DataFrame"/> is exactly 48 bytes on x64 and no
/// production code relies on the positional <c>Deconstruct</c> form (adding a field silently rebinds
/// positional call sites).
/// </summary>
public sealed class DataFrameLayoutTests
{
    private static readonly Regex _deconstructionAssignment = new(
        @"\b(?:var|DataFrame)\s*\((?<lhs>[^()]*)\)\s*=\s*(?<rhs>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)\s*;",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex _dataFrameLocalDeclaration = new(
        @"\bDataFrame\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex _explicitDeconstruct = new(
        @"\.Deconstruct\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [Fact]
    public void DataFrame_IsExactly48BytesOnX64()
    {
        Assert.Equal(48, Unsafe.SizeOf<DataFrame>());
    }

    [Fact]
    public void Origin_IsAppendedAfterChannelId_AndDefaultsToUnknown()
    {
        var frame = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, ReadOnlyMemory<byte>.Empty);

        Assert.Equal(BusChannelIds.Default, frame.ChannelId);
        Assert.Equal(FrameOrigin.Unknown, frame.Origin);
        Assert.Equal(FrameOrigin.Mcp, (frame with { Origin = FrameOrigin.Mcp }).Origin);
    }

    [Fact]
    public void ProductionSource_DoesNotDeconstructDataFramePositionally()
    {
        var sourceRoot = FindSourceRoot();
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (IsBuildOutput(file))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            if (_explicitDeconstruct.IsMatch(text))
            {
                offenders.Add($"{file}: explicit .Deconstruct(");
            }

            var declaredFrameLocals = _dataFrameLocalDeclaration
                .Matches(text)
                .Select(static match => match.Groups["name"].Value)
                .ToHashSet(StringComparer.Ordinal);

            foreach (Match match in _deconstructionAssignment.Matches(text))
            {
                var parts = match.Groups["lhs"].Value.Split(',');
                if (parts.Length < 4)
                {
                    continue;
                }

                var rhs = match.Groups["rhs"].Value;
                var lastSegment = rhs.Split('.').Last();
                var looksLikeFrame = declaredFrameLocals.Contains(lastSegment)
                    || lastSegment.Contains("frame", StringComparison.OrdinalIgnoreCase);

                if (looksLikeFrame)
                {
                    offenders.Add($"{file}: positional deconstruction of '{rhs}'");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "Positional DataFrame deconstruction is forbidden (Z10):" + Environment.NewLine
                + string.Join(Environment.NewLine, offenders));
    }

    private static bool IsBuildOutput(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
        || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static string FindSourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "ChingSerials.Core", "DataFrame.cs");
            if (File.Exists(candidate))
            {
                return Path.Combine(directory.FullName, "src");
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository 'src' directory from the test output path.");
    }
}
