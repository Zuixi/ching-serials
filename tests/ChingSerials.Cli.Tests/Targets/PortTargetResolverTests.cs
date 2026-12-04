using ChingSerials.Cli.Cli.Targets;
using ChingSerials.Core.Discovery;
using Xunit;

namespace ChingSerials.Cli.Tests.Targets;

public sealed class PortTargetResolverTests
{
    private static readonly PortDescriptor _com5Usb =
        Ports.Usb("COM5", "0403", "6001", "ABC123", friendlyName: "USB Serial Port (COM5)");

    private static readonly PortDescriptor _com9SameDevice =
        Ports.Usb("COM9", "0403", "6001", "ABC123", friendlyName: "USB Serial Port (COM9)");

    private static readonly PortDescriptor _com7OtherDevice =
        Ports.Usb("COM7", "10C4", "EA60", "XYZ789", friendlyName: "Silicon Labs CP210x (COM7)");

    // ---- classification ------------------------------------------------------------------------

    [Fact]
    public void Classify_NullTarget_IsOmitted()
    {
        Assert.Equal(TargetKind.Omitted, PortTargetResolver.Classify(null, []).Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Classify_EmptyOrWhitespaceTarget_IsEmptyAndResolvesNotFound(string target)
    {
        var spec = PortTargetResolver.Classify(target, [_com5Usb]);

        Assert.Equal(TargetKind.Empty, spec.Kind);
        Assert.Equal(
            TargetResolutionStatus.NotFound,
            PortTargetResolver.Resolve(spec, [_com5Usb], null).Status);
    }

    [Theory]
    [InlineData("last")]
    [InlineData("LAST")]
    [InlineData(" Last ")]
    public void Classify_LastKeyword(string target)
    {
        var spec = PortTargetResolver.Classify(target, []);

        Assert.Equal(TargetKind.Last, spec.Kind);
    }

    [Theory]
    [InlineData("com12", "COM12")]
    [InlineData(@"\\.\com12", "COM12")]
    [InlineData(@"\\.\COM12", "COM12")]
    [InlineData("cnca0", "CNCA0")]
    [InlineData("CNCB3", "CNCB3")]
    public void Classify_ExactPortNameShape_EvenWhenAbsent(string target, string expectedNormalized)
    {
        var spec = PortTargetResolver.Classify(target, []);

        Assert.Equal(TargetKind.ExactPortName, spec.Kind);
        Assert.Equal(expectedNormalized, spec.Value);
    }

    [Fact]
    public void Classify_ExactMatchOfPresentNonComPortName()
    {
        var port = Ports.Virtual("ttyAB0", friendlyName: "Some Adapter");

        var spec = PortTargetResolver.Classify("ttyab0", [port]);

        Assert.Equal(TargetKind.ExactPortName, spec.Kind);
        Assert.Equal("TTYAB0", spec.Value);
    }

    [Theory]
    [InlineData("0403:6001", "0403:6001")]
    [InlineData("0403:60ab", "0403:60AB")]
    [InlineData("ABCD:EF01", "ABCD:EF01")]
    public void Classify_VidPid(string target, string expected)
    {
        var spec = PortTargetResolver.Classify(target, []);

        Assert.Equal(TargetKind.VidPid, spec.Kind);
        Assert.Equal(expected, spec.Value);
    }

    [Theory]
    [InlineData("CP210x")]
    [InlineData("Silicon")]
    [InlineData("USBSerial")]
    public void Classify_OtherText_IsSubstring(string target)
    {
        Assert.Equal(TargetKind.Substring, PortTargetResolver.Classify(target, []).Kind);
    }

    // ---- resolution ----------------------------------------------------------------------------

    [Fact]
    public void Resolve_Omitted_ZeroPorts_IsNotFound()
    {
        var spec = PortTargetResolver.Classify(null, []);

        Assert.Equal(TargetResolutionStatus.NotFound, PortTargetResolver.Resolve(spec, [], null).Status);
    }

    [Fact]
    public void Resolve_Omitted_OnePort_IsResolved()
    {
        var spec = PortTargetResolver.Classify(null, [_com5Usb]);
        var resolution = PortTargetResolver.Resolve(spec, [_com5Usb], null);

        Assert.Equal(TargetResolutionStatus.Resolved, resolution.Status);
        Assert.Same(_com5Usb, resolution.Port);
    }

    [Fact]
    public void Resolve_Omitted_ManyPorts_IsAmbiguousWithCandidates()
    {
        var ports = new[] { _com5Usb, _com7OtherDevice };
        var spec = PortTargetResolver.Classify(null, ports);

        var resolution = PortTargetResolver.Resolve(spec, ports, null);

        Assert.Equal(TargetResolutionStatus.Ambiguous, resolution.Status);
        Assert.Null(resolution.Port);
        Assert.Equal(2, resolution.Candidates.Count);
    }

    [Theory]
    [InlineData("COM5")]
    [InlineData("com5")]
    [InlineData(@"\\.\COM5")]
    public void Resolve_ExactPortName_Present(string target)
    {
        var spec = PortTargetResolver.Classify(target, [_com5Usb]);
        var resolution = PortTargetResolver.Resolve(spec, [_com5Usb, _com7OtherDevice], null);

        Assert.Equal(TargetResolutionStatus.Resolved, resolution.Status);
        Assert.Same(_com5Usb, resolution.Port);
    }

    [Fact]
    public void Resolve_ExactPortName_Absent_IsNotFound()
    {
        var spec = PortTargetResolver.Classify("COM5", []);

        var resolution = PortTargetResolver.Resolve(spec, [_com7OtherDevice], null);

        Assert.Equal(TargetResolutionStatus.NotFound, resolution.Status);
    }

    [Fact]
    public void Resolve_VirtualPortName_IsExact()
    {
        var virtualPort = Ports.Virtual("CNCA0", friendlyName: "com0com Serial Port A");
        var spec = PortTargetResolver.Classify(@"\\.\cnca0", [virtualPort]);

        var resolution = PortTargetResolver.Resolve(spec, [virtualPort], null);

        Assert.Equal(TargetResolutionStatus.Resolved, resolution.Status);
        Assert.Same(virtualPort, resolution.Port);
    }

    [Fact]
    public void Resolve_VidPid_Unique()
    {
        var spec = PortTargetResolver.Classify("0403:6001", []);

        var resolution = PortTargetResolver.Resolve(spec, [_com5Usb, _com7OtherDevice], null);

        Assert.Equal(TargetResolutionStatus.Resolved, resolution.Status);
        Assert.Same(_com5Usb, resolution.Port);
    }

    [Fact]
    public void Resolve_VidPid_Ambiguous()
    {
        var second = Ports.Usb("COM8", "0403", "6001", "DEF456");
        var ports = new[] { _com5Usb, second };
        var spec = PortTargetResolver.Classify("0403:6001", ports);

        var resolution = PortTargetResolver.Resolve(spec, ports, null);

        Assert.Equal(TargetResolutionStatus.Ambiguous, resolution.Status);
        Assert.Equal(2, resolution.Candidates.Count);
    }

    [Fact]
    public void Resolve_VidPid_Missing()
    {
        var spec = PortTargetResolver.Classify("1234:5678", []);

        Assert.Equal(
            TargetResolutionStatus.NotFound,
            PortTargetResolver.Resolve(spec, [_com5Usb], null).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Resolve_LastWithoutRecordedFingerprint_IsNoLastDevice(string? fingerprint)
    {
        var spec = PortTargetResolver.Classify("last", []);

        var resolution = PortTargetResolver.Resolve(spec, [_com5Usb], fingerprint);

        Assert.Equal(TargetResolutionStatus.NoLastDevice, resolution.Status);
    }

    [Fact]
    public void Resolve_LastWithMatchingFingerprint()
    {
        var spec = PortTargetResolver.Classify("last", []);

        var resolution = PortTargetResolver.Resolve(spec, [_com5Usb, _com7OtherDevice], _com5Usb.Identity.Fingerprint);

        Assert.Equal(TargetResolutionStatus.Resolved, resolution.Status);
        Assert.Same(_com5Usb, resolution.Port);
    }

    [Fact]
    public void Resolve_LastFingerprintNoLongerPresent_IsNotFound()
    {
        var spec = PortTargetResolver.Classify("last", []);

        var resolution = PortTargetResolver.Resolve(spec, [_com7OtherDevice], _com5Usb.Identity.Fingerprint);

        Assert.Equal(TargetResolutionStatus.NotFound, resolution.Status);
    }

    [Fact]
    public void Resolve_Substring_MatchesFriendlyName()
    {
        var spec = PortTargetResolver.Classify("cp210", []);

        var resolution = PortTargetResolver.Resolve(spec, [_com5Usb, _com7OtherDevice], null);

        Assert.Equal(TargetResolutionStatus.Resolved, resolution.Status);
        Assert.Same(_com7OtherDevice, resolution.Port);
    }

    [Fact]
    public void Resolve_Substring_MatchesDescription()
    {
        var port = Ports.Virtual("COM3", friendlyName: "Unknown device", description: "Acme Widget Bridge");
        var spec = PortTargetResolver.Classify("widget", []);

        var resolution = PortTargetResolver.Resolve(spec, [port], null);

        Assert.Equal(TargetResolutionStatus.Resolved, resolution.Status);
        Assert.Same(port, resolution.Port);
    }

    [Fact]
    public void Resolve_Substring_Ambiguous()
    {
        var second = Ports.Usb("COM8", "0403", "6001", "ZZZ", friendlyName: "USB Serial Port (COM8)");
        var ports = new[] { _com5Usb, second };
        var spec = PortTargetResolver.Classify("usb serial", ports);

        var resolution = PortTargetResolver.Resolve(spec, ports, null);

        Assert.Equal(TargetResolutionStatus.Ambiguous, resolution.Status);
        Assert.Equal(2, resolution.Candidates.Count);
    }

    [Fact]
    public void Resolve_Substring_NotFound()
    {
        var spec = PortTargetResolver.Classify("nothing here", []);

        Assert.Equal(
            TargetResolutionStatus.NotFound,
            PortTargetResolver.Resolve(spec, [_com5Usb], null).Status);
    }

    // ---- reconnect matching --------------------------------------------------------------------

    [Fact]
    public void Reconnect_ExactPortName_SameName_MatchesEvenWithDifferentFingerprint()
    {
        var replacement = Ports.Usb("COM5", "1234", "5678", "NEW0001", friendlyName: "Replacement (COM5)");
        var spec = PortTargetResolver.Classify("COM5", [_com5Usb]);

        Assert.True(PortTargetResolver.MatchesForReconnect(spec, _com5Usb, [replacement]));
    }

    [Fact]
    public void Reconnect_ExactPortName_Renumbered_DoesNotMatch()
    {
        // A USB target asked for COM5 must never silently follow the device to COM9.
        var spec = PortTargetResolver.Classify("COM5", [_com5Usb]);

        Assert.False(PortTargetResolver.MatchesForReconnect(spec, _com5Usb, [_com9SameDevice]));
        Assert.Null(PortTargetResolver.FindReconnectMatch(spec, _com5Usb, [_com9SameDevice]));
    }

    [Fact]
    public void Reconnect_VidPid_FollowsFingerprintAcrossPortRenumbering()
    {
        var spec = PortTargetResolver.Classify("0403:6001", [_com5Usb]);

        Assert.True(PortTargetResolver.MatchesForReconnect(spec, _com5Usb, [_com9SameDevice]));
        Assert.Same(_com9SameDevice, PortTargetResolver.FindReconnectMatch(spec, _com5Usb, [_com9SameDevice]));
    }

    [Fact]
    public void Reconnect_Last_FollowsFingerprint()
    {
        var spec = PortTargetResolver.Classify("last", []);

        Assert.True(PortTargetResolver.MatchesForReconnect(spec, _com5Usb, [_com9SameDevice]));
    }

    [Fact]
    public void Reconnect_Substring_FollowsFingerprint()
    {
        var spec = PortTargetResolver.Classify("USB Serial", [_com5Usb]);

        Assert.True(PortTargetResolver.MatchesForReconnect(spec, _com5Usb, [_com9SameDevice]));
    }

    [Fact]
    public void Reconnect_FingerprintTarget_IgnoresDifferentFingerprint()
    {
        var spec = PortTargetResolver.Classify("USB Serial", [_com5Usb]);

        Assert.False(PortTargetResolver.MatchesForReconnect(spec, _com5Usb, [_com7OtherDevice]));
    }

    [Fact]
    public void Reconnect_Omitted_MatchesOnlyWhileUnique()
    {
        var spec = PortTargetResolver.Classify(null, [_com5Usb]);

        Assert.True(PortTargetResolver.MatchesForReconnect(spec, _com5Usb, [_com9SameDevice]));
        Assert.False(PortTargetResolver.MatchesForReconnect(spec, _com5Usb, [_com9SameDevice, _com7OtherDevice]));
        Assert.False(PortTargetResolver.MatchesForReconnect(spec, _com5Usb, [_com7OtherDevice]));
    }

    // ---- wait-style re-resolution --------------------------------------------------------------

    [Fact]
    public void ReResolve_AcrossTargetForms_BecomesResolvedWhenPortAppears()
    {
        // Mirrors the --wait loop: NotFound before arrival, Resolved after re-resolution.
        var cases = new (string Target, string? Fingerprint)[]
        {
            ("COM5", null),
            ("0403:6001", null),
            ("USB Serial", null),
            ("last", _com5Usb.Identity.Fingerprint),
        };

        foreach (var (target, fingerprint) in cases)
        {
            var spec = PortTargetResolver.Classify(target, []);
            Assert.Equal(TargetResolutionStatus.NotFound, PortTargetResolver.Resolve(spec, [], fingerprint).Status);
            Assert.Equal(
                TargetResolutionStatus.Resolved,
                PortTargetResolver.Resolve(spec, [_com5Usb], fingerprint).Status);
        }
    }

    [Fact]
    public void ReResolve_Omitted_BecomesResolvedWhenOnePortAppears()
    {
        var spec = PortTargetResolver.Classify(null, []);

        Assert.Equal(TargetResolutionStatus.NotFound, PortTargetResolver.Resolve(spec, [], null).Status);
        Assert.Equal(TargetResolutionStatus.Resolved, PortTargetResolver.Resolve(spec, [_com5Usb], null).Status);
    }
}
