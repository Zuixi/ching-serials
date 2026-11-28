using System.Collections.ObjectModel;
using Xunit;

namespace ChingSerials.Core.Tests;

public sealed class BaudRateRulesTests
{
    [Theory]
    [InlineData("115200", 115200)]
    [InlineData(" 921600 ", 921600)]
    [InlineData("1500000", 1500000)]
    [InlineData("123456", 123456)]
    [InlineData("110", 110)]
    public void TryParse_AcceptsCustomRatesWithinRange(string text, int expected)
    {
        Assert.True(BaudRateRules.TryParse(text, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("115200.5")]
    [InlineData("-9600")]
    [InlineData("0")]
    [InlineData("109")]
    [InlineData("4000001")]
    public void TryParse_RejectsInvalidOrOutOfRangeInput(string? text)
    {
        Assert.False(BaudRateRules.TryParse(text, out var actual));
        Assert.Equal(0, actual);
    }

    [Fact]
    public void NormalizeRecent_DropsInvalidDuplicatesAndCaps()
    {
        Assert.Empty(BaudRateRules.NormalizeRecent(null));
        Assert.Empty(BaudRateRules.NormalizeRecent([]));

        var normalized = BaudRateRules.NormalizeRecent([1, 115200, 115200, 9600, 300, 600, 1200, 2400]);
        int[] expected = [115200, 9600, 300, 600, 1200];
        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void StandardBaudRates_IsReadOnly()
    {
        Assert.IsAssignableFrom<ReadOnlyCollection<int>>(BaudRateRules.StandardBaudRates);
    }

    [Fact]
    public void BuildOptions_PlacesRecentFirstThenDeduplicatedStandards()
    {
        var options = BaudRateRules.BuildOptions([123456, 921600, 115200]);

        int[] expectedPrefix = [123456, 921600, 115200];
        Assert.Equal(expectedPrefix, options.Take(3));
        Assert.Equal(options.Count, options.Distinct().Count());
        Assert.Equal(BaudRateRules.StandardBaudRates.Count + 1, options.Count);
    }

    [Fact]
    public void BuildOptions_CapsRecentRatesAndSkipsInvalidEntries()
    {
        var options = BaudRateRules.BuildOptions([1, 2, 100, 200, 300, 400, 500, 600]);

        int[] expected = [200, 300, 400, 500, 600];
        Assert.Equal(expected, options.Take(5));
    }

    [Fact]
    public void RecordRecent_PromotesRateToFrontAndDeduplicates()
    {
        var updated = BaudRateRules.RecordRecent([921600, 115200, 9600], 115200);

        int[] expected = [115200, 921600, 9600];
        Assert.Equal(expected, updated);
    }

    [Fact]
    public void RecordRecent_CapsAtMaxAndIgnoresInvalidRate()
    {
        var capped = BaudRateRules.RecordRecent([1000, 2000, 3000, 4000, 5000], 6000);
        int[] expectedCapped = [6000, 1000, 2000, 3000, 4000];
        Assert.Equal(expectedCapped, capped);

        var unchanged = BaudRateRules.RecordRecent([1000], 0);
        int[] expectedUnchanged = [1000];
        Assert.Equal(expectedUnchanged, unchanged);
    }

    [Theory]
    [InlineData(110, true)]
    [InlineData(115200, true)]
    [InlineData(4000000, true)]
    [InlineData(109, false)]
    [InlineData(4000001, false)]
    public void IsValid_EnforcesRangeBounds(int rate, bool expected)
    {
        Assert.Equal(expected, BaudRateRules.IsValid(rate));
    }
}
