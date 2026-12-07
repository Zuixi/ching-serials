using ChingSerials.Cli.Cli.Terminal;
using ChingSerials.Cli.Tests.TestHelpers;
using Xunit;

namespace ChingSerials.Cli.Tests.Terminal;

public sealed class InputRouterTests
{
    private const char EscapeKey = '\u001D';
    private const char CommandKey = '\u001E';
    private const string Esc = "\u001B";
    private const string PasteEnter = Esc + "[200~";
    private const string PasteLeave = Esc + "[201~";

    [Fact]
    public void CoalescedExitKeyAndEnter_ExitsWithoutForwardingEnter()
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk(new string([EscapeKey, '\r']));

        Assert.Equal(InputActionKind.Exit, actions[^1].Kind);
        Assert.Equal(string.Empty, ForwardedText(actions));
    }

    [Theory]
    [InlineData(Esc + "[15~")]   // F5
    [InlineData(Esc + "[1;5D")]  // Ctrl+Left
    [InlineData(Esc + "[1;2H")]  // Shift+Home
    [InlineData(Esc + "[24;80R")] // CSI 6 n reply
    public void ExitKeyAfterVtKeyInConsecutiveChunks_Exits(string vtKey)
    {
        var router = CreateRouter();

        var first = router.ProcessChunk(vtKey);

        Assert.Equal(vtKey, ForwardedText(first));
        Assert.DoesNotContain(first, static action => action.Kind == InputActionKind.Exit);

        var second = router.ProcessChunk(EscapeKey.ToString());

        Assert.Contains(second, static action => action.Kind == InputActionKind.Exit);
    }

    [Theory]
    [InlineData(Esc + "[15~")]   // F5
    [InlineData(Esc + "[1;5D")]  // Ctrl+Left
    [InlineData(Esc + "[1;2H")]  // Shift+Home
    [InlineData(Esc + "[24;80R")] // CSI 6 n reply
    public void ExitKeyCoalescedAfterVtKey_Exits(string vtKey)
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk(vtKey + EscapeKey + "\r");

        Assert.Equal(InputActionKind.Exit, actions[^1].Kind);
        Assert.Equal(vtKey, ForwardedText(actions));
    }

    [Fact]
    public void PartialCsiPrefixFollowedByExitKey_Exits()
    {
        var router = CreateRouter();

        Assert.Empty(router.ProcessChunk(Esc + "["));
        Assert.True(router.HasPendingPrefix);

        var actions = router.ProcessChunk(EscapeKey.ToString());

        Assert.Contains(actions, static action => action.Kind == InputActionKind.Exit);
        Assert.False(router.HasPendingPrefix);
    }

    [Fact]
    public void PartialCsiPrefixFollowedByCommandKey_ReleasesPrefixAndArmsChord()
    {
        var router = CreateRouter();

        Assert.Empty(router.ProcessChunk(Esc + "[2"));

        var actions = router.ProcessChunk(CommandKey.ToString());

        Assert.True(router.IsChordArmed);
        Assert.Equal(Esc + "[2", ForwardedText(actions));
    }

    [Fact]
    public void BareEscape_FlushesLiterallyAfterThirtyMilliseconds()
    {
        var time = new FakeTimeProvider();
        var router = CreateRouter(time);

        Assert.Empty(router.ProcessChunk(Esc));
        Assert.True(router.HasPendingPrefix);

        time.Advance(TimeSpan.FromMilliseconds(29));
        Assert.Empty(router.FlushPending());
        Assert.True(router.HasPendingPrefix);

        time.Advance(TimeSpan.FromMilliseconds(1));
        var actions = router.FlushPending();

        Assert.Equal(Esc, ForwardedText(actions));
        Assert.False(router.HasPendingPrefix);
    }

    [Fact]
    public void PartialCsiPrefix_FlushesLiterallyAfterThirtyMilliseconds()
    {
        var time = new FakeTimeProvider();
        var router = CreateRouter(time);
        var partial = Esc + "[1;5";

        Assert.Empty(router.ProcessChunk(partial));

        time.Advance(TimeSpan.FromMilliseconds(30));
        var actions = router.FlushPending();

        Assert.Equal(partial, ForwardedText(actions));
    }

    [Fact]
    public void ControlC_IsForwardedAndNeverExits()
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk("\u0003");

        Assert.Equal("\u0003", ForwardedText(actions));
        Assert.DoesNotContain(actions, static action => action.Kind == InputActionKind.Exit);
    }

    [Fact]
    public void BracketedPaste_StripsDelimitersAndForwardsExitByteLiterally()
    {
        var router = CreateRouter();
        const string inner = "ab" + "\u001D" + "cd";

        var actions = router.ProcessChunk(PasteEnter + inner + PasteLeave);

        Assert.Equal(inner, ForwardedText(actions));
        Assert.DoesNotContain(actions, static action => action.Kind == InputActionKind.Exit);
        Assert.False(router.IsInBracketedPaste);
    }

    [Fact]
    public void BracketedPaste_SplitAtEveryBoundary_StripsDelimiters()
    {
        const string inner = "ab" + "\u001D" + "cd";
        var full = PasteEnter + inner + PasteLeave;

        for (var split = 0; split <= full.Length; split++)
        {
            var router = CreateRouter();
            var actions = new List<InputAction>();
            actions.AddRange(router.ProcessChunk(full.AsSpan(0, split)));
            actions.AddRange(router.ProcessChunk(full.AsSpan(split)));

            Assert.Equal(inner, ForwardedText(actions));
            Assert.False(router.IsInBracketedPaste);
            Assert.DoesNotContain(actions, static action => action.Kind == InputActionKind.Exit);
        }
    }

    [Fact]
    public void BracketedPaste_FedOneCharacterAtATime_StripsDelimiters()
    {
        const string inner = "ab" + "\u001D" + "cd";
        var full = PasteEnter + inner + PasteLeave;
        var router = CreateRouter();
        var actions = new List<InputAction>();

        foreach (var character in full)
        {
            actions.AddRange(router.ProcessChunk([character]));
        }

        Assert.Equal(inner, ForwardedText(actions));
        Assert.False(router.IsInBracketedPaste);
    }

    [Fact]
    public void BracketedPaste_CommandKeyInsidePaste_IsForwardedLiterally()
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk(PasteEnter + CommandKey + PasteLeave);

        Assert.Equal("\u001E", ForwardedText(actions));
        Assert.False(router.IsChordArmed);
    }

    [Fact]
    public void PartialDelimiterBrokenByMismatch_IsForwardedLiterally()
    {
        var router = CreateRouter();

        Assert.Empty(router.ProcessChunk(Esc + "[20"));

        var actions = router.ProcessChunk("\u0001");

        Assert.Equal(Esc + "[20\u0001", ForwardedText(actions));
    }

    [Fact]
    public void PartialDelimiterInsidePasteBrokenByMismatch_IsForwardedLiterally()
    {
        var router = CreateRouter();
        router.ProcessChunk(PasteEnter);

        Assert.Empty(router.ProcessChunk(Esc + "[20"));

        var actions = router.ProcessChunk("\u007F");

        Assert.Equal(Esc + "[20\u007F", ForwardedText(actions));
        Assert.True(router.IsInBracketedPaste);
    }

    [Fact]
    public void SecondPasteEnterWithoutLeave_ReturnsToGround()
    {
        var router = CreateRouter();

        router.ProcessChunk(PasteEnter);
        Assert.True(router.IsInBracketedPaste);

        var secondEntry = router.ProcessChunk(PasteEnter);

        Assert.Equal(string.Empty, ForwardedText(secondEntry));
        Assert.False(router.IsInBracketedPaste);

        var exit = router.ProcessChunk(EscapeKey.ToString());
        Assert.Contains(exit, static action => action.Kind == InputActionKind.Exit);
    }

    [Fact]
    public void PasteWatchdog_ReturnsToGroundAfterTwoSecondsWithoutNonEscapeInput()
    {
        var time = new FakeTimeProvider();
        var router = CreateRouter(time);

        router.ProcessChunk(PasteEnter);
        router.ProcessChunk("x");
        Assert.True(router.IsInBracketedPaste);

        time.Advance(TimeSpan.FromSeconds(2));
        var actions = router.ProcessChunk(EscapeKey.ToString());

        Assert.Contains(actions, static action => action.Kind == InputActionKind.Exit);
    }

    [Fact]
    public void PasteWatchdog_IsNotStarvedByRepeatedIsolatedExitKeyTaps()
    {
        var time = new FakeTimeProvider();
        var router = CreateRouter(time);

        router.ProcessChunk(PasteEnter);
        router.ProcessChunk("x");

        var forwardedTaps = 0;
        var exitAt = TimeSpan.Zero;
        for (var tap = 1; tap <= 10; tap++)
        {
            time.Advance(TimeSpan.FromMilliseconds(300));
            var actions = router.ProcessChunk(EscapeKey.ToString());

            if (actions.Any(static action => action.Kind == InputActionKind.Exit))
            {
                exitAt = TimeSpan.FromMilliseconds(300 * tap);
                break;
            }

            forwardedTaps += ForwardedText(actions).Count(static character => character == EscapeKey);
        }

        Assert.Equal(TimeSpan.FromMilliseconds(2100), exitAt);
        Assert.Equal(6, forwardedTaps);
    }

    [Fact]
    public void SingleChunkRawPaste_WithThirtyTwoCharacters_ForwardsCommandKeyLiterally()
    {
        var router = CreateRouter();
        var paste = new string('a', 40);

        var actions = router.ProcessChunk(paste + CommandKey);

        Assert.False(router.IsChordArmed);
        Assert.Equal(paste + CommandKey, ForwardedText(actions));
    }

    [Fact]
    public void SplitChunkRawPaste_WithThirtyTwoCharactersWithinWindow_ForwardsCommandKeyLiterally()
    {
        var time = new FakeTimeProvider();
        var router = CreateRouter(time);

        router.ProcessChunk(new string('a', 20));
        time.Advance(TimeSpan.FromMilliseconds(50));
        var actions = router.ProcessChunk(new string('a', 20) + CommandKey);

        Assert.False(router.IsChordArmed);
        Assert.EndsWith(CommandKey.ToString(), ForwardedText(actions), StringComparison.Ordinal);
    }

    [Fact]
    public void FivePrintableCharactersThenCommandKey_ArmsChord()
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk("hello" + CommandKey);

        Assert.True(router.IsChordArmed);
        Assert.Equal("hello", ForwardedText(actions));
    }

    [Fact]
    public void CommandKey_ArmsThenKnownChordKey_EmitsChord()
    {
        var router = CreateRouter();

        Assert.Empty(router.ProcessChunk(CommandKey.ToString()));
        Assert.True(router.IsChordArmed);

        var actions = router.ProcessChunk("b");

        Assert.Equal(InputAction.Chord('b'), Assert.Single(actions));
        Assert.False(router.IsChordArmed);
    }

    [Fact]
    public void CommandKey_ChordKeyIsCaseInsensitive()
    {
        var router = CreateRouter();

        router.ProcessChunk(CommandKey.ToString());
        var actions = router.ProcessChunk("B");

        Assert.Equal(InputAction.Chord('b'), Assert.Single(actions));
    }

    [Fact]
    public void CommandKey_QuestionMark_ShowsHelp()
    {
        var router = CreateRouter();

        router.ProcessChunk(CommandKey.ToString());
        var actions = router.ProcessChunk("?");

        Assert.Equal(InputActionKind.ShowHelp, Assert.Single(actions).Kind);
    }

    [Fact]
    public void CommandKey_UnknownChordKey_CancelsWithoutForwarding()
    {
        var router = CreateRouter();

        router.ProcessChunk(CommandKey.ToString());
        var actions = router.ProcessChunk("z");

        Assert.Equal(InputAction.ChordCancelled('z', timedOut: false), Assert.Single(actions));
        Assert.False(router.IsChordArmed);
    }

    [Fact]
    public void CommandKey_ChordWindowExpires_FlushPendingCancels()
    {
        var time = new FakeTimeProvider();
        var router = CreateRouter(time);

        router.ProcessChunk(CommandKey.ToString());
        time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Empty(router.FlushPending());
        Assert.True(router.IsChordArmed);

        time.Advance(TimeSpan.FromMilliseconds(1));
        var actions = router.FlushPending();

        Assert.Equal(InputAction.ChordCancelled(null, timedOut: true), Assert.Single(actions));
        Assert.False(router.IsChordArmed);
    }

    [Fact]
    public void CommandKey_ChordWindowExpiredBeforeCharacter_CancelsThenProcessesNormally()
    {
        var time = new FakeTimeProvider();
        var router = CreateRouter(time);

        router.ProcessChunk(CommandKey.ToString());
        time.Advance(TimeSpan.FromSeconds(2));
        var actions = router.ProcessChunk("b");

        Assert.Equal(InputAction.ChordCancelled(null, timedOut: true), actions[0]);
        Assert.Equal("b", ForwardedText(actions));
    }

    [Fact]
    public void CommandKey_Twice_ForwardsLiteralCommandKey()
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk(new string([CommandKey, CommandKey]));

        Assert.False(router.IsChordArmed);
        Assert.Equal(CommandKey.ToString(), ForwardedText(actions));
    }

    [Fact]
    public void CommandKeyEnabled_WhileArmed_ExitKeyStillExits()
    {
        var router = CreateRouter();

        router.ProcessChunk(CommandKey.ToString());
        var actions = router.ProcessChunk(EscapeKey.ToString());

        Assert.Contains(actions, static action => action.Kind == InputActionKind.Exit);
        Assert.False(router.IsChordArmed);
    }

    [Fact]
    public void CommandKeyDisabled_AlwaysForwardsCommandByte()
    {
        var router = new InputRouter(commandKey: null, timeProvider: new FakeTimeProvider());

        var actions = router.ProcessChunk(CommandKey.ToString());

        Assert.False(router.IsChordArmed);
        Assert.Equal(CommandKey.ToString(), ForwardedText(actions));
    }

    [Fact]
    public void SplitSurrogatePair_IsForwardedIntact()
    {
        var router = CreateRouter();

        Assert.Empty(router.ProcessChunk("\uD83D"));
        Assert.True(router.HasPendingPrefix);

        var actions = router.ProcessChunk("\uDE00");

        Assert.Equal("😀", ForwardedText(actions));
        Assert.False(router.HasPendingPrefix);
    }

    [Fact]
    public void SplitSurrogatePair_FollowedByNonLowSurrogate_ReleasesHighSurrogate()
    {
        var router = CreateRouter();

        Assert.Empty(router.ProcessChunk("\uD83D"));
        var actions = router.ProcessChunk("a");

        Assert.Equal("\uD83Da", ForwardedText(actions));
    }

    [Fact]
    public void CarriedHighSurrogate_FlushesLiterallyAfterThirtyMilliseconds()
    {
        var time = new FakeTimeProvider();
        var router = CreateRouter(time);

        Assert.Empty(router.ProcessChunk("\uD83D"));

        time.Advance(TimeSpan.FromMilliseconds(30));
        var actions = router.FlushPending();

        Assert.Equal("\uD83D", ForwardedText(actions));
        Assert.False(router.HasPendingPrefix);
    }

    [Fact]
    public void VtKeySequence_IsForwardedAsOneToken()
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk(Esc + "[1;5D");

        Assert.Equal(Esc + "[1;5D", ForwardedText(actions));
        Assert.False(router.HasPendingPrefix);
    }

    [Theory]
    [InlineData(Esc + "[A")]
    [InlineData(Esc + "[15~")]
    [InlineData(Esc + "OP")]
    public void ArmedChord_FollowedByVtKey_CancelsChordWithoutLeakingTail(string vtKey)
    {
        var router = CreateRouter();

        router.ProcessChunk(CommandKey.ToString());
        var actions = router.ProcessChunk(vtKey);

        Assert.False(router.IsChordArmed);
        Assert.Equal(InputAction.ChordCancelled(null, timedOut: false), Assert.Single(actions));
        Assert.Equal(string.Empty, ForwardedText(actions));
    }

    [Theory]
    [InlineData(Esc + "[24;80R")]
    [InlineData(Esc + "[0n")]
    public void ArmedChord_FollowedByTerminalReply_ForwardsReplyAndKeepsChordArmed(string reply)
    {
        var router = CreateRouter();

        router.ProcessChunk(CommandKey.ToString());
        var replyActions = router.ProcessChunk(reply);

        Assert.True(router.IsChordArmed);
        Assert.Equal(reply, ForwardedText(replyActions));

        var chordActions = router.ProcessChunk("b");
        Assert.Equal(InputAction.Chord('b'), Assert.Single(chordActions));
        Assert.False(router.IsChordArmed);
    }

    [Fact]
    public void ArmedChord_FollowedByBracketedPaste_CancelsChordAndProtectsInnerExitKey()
    {
        var router = CreateRouter();
        const string inner = "ab\u001Dcd";

        router.ProcessChunk(CommandKey.ToString());
        var actions = router.ProcessChunk(PasteEnter + inner + PasteLeave);

        Assert.False(router.IsChordArmed);
        Assert.False(router.IsInBracketedPaste);
        Assert.DoesNotContain(actions, static action => action.Kind == InputActionKind.Exit);
        Assert.Contains(actions, static action => action.Kind == InputActionKind.ChordCancelled);
        Assert.Equal(inner, ForwardedText(actions));
    }

    [Fact]
    public void ArmedChord_FollowedByBareEscape_CancelsChordAfterThirtyMsWithoutForwarding()
    {
        var time = new FakeTimeProvider();
        var router = CreateRouter(time);

        router.ProcessChunk(CommandKey.ToString());
        Assert.Empty(router.ProcessChunk(Esc));

        time.Advance(TimeSpan.FromMilliseconds(30));
        var actions = router.FlushPending();

        Assert.False(router.IsChordArmed);
        Assert.Equal(InputAction.ChordCancelled('\u001B', timedOut: false), Assert.Single(actions));
        Assert.Equal(string.Empty, ForwardedText(actions));
    }

    [Fact]
    public void ArmedChord_FollowedBySurrogatePair_CancelsChordWithoutLeakingLowSurrogate()
    {
        var router = CreateRouter();

        router.ProcessChunk(CommandKey.ToString());
        var actions = router.ProcessChunk("😀");

        Assert.False(router.IsChordArmed);
        Assert.Equal(InputAction.ChordCancelled(null, timedOut: false), Assert.Single(actions));
        Assert.Equal(string.Empty, ForwardedText(actions));
    }

    [Fact]
    public void PlainText_IsCoalescedIntoOneForwardAction()
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk("hello");

        Assert.Equal(InputAction.Forward("hello"), Assert.Single(actions));
    }

    [Theory]
    [InlineData(Esc + "[<65;83;28M")]    // SGR wheel down
    [InlineData(Esc + "[<64;83;28M")]    // SGR wheel up
    [InlineData(Esc + "[<35;65;28M")]    // SGR any-event motion
    [InlineData(Esc + "[<0;1;1m")]       // SGR button release
    [InlineData(Esc + "[35;10;20M")]     // urxvt mouse
    [InlineData(Esc + "[M !#")]          // X10 mouse
    [InlineData(Esc + "[M !\u007F")]     // X10 mouse at column 95 (0x7F)
    [InlineData(Esc + "[I")]             // Focus in
    [InlineData(Esc + "[O")]             // Focus out
    public void NonKeyboardReport_WhenFilteringEnabled_IsDroppedWithoutAffectingSurroundingText(string report)
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk("ab" + report + "cd");

        Assert.Equal("abcd", ForwardedText(actions));
        Assert.False(router.HasPendingPrefix);
    }

    [Theory]
    [InlineData(Esc + "[<35;65;28M")]
    [InlineData(Esc + "[<0;1;1m")]
    [InlineData(Esc + "[35;10;20M")]
    [InlineData(Esc + "[I")]
    [InlineData(Esc + "[O")]
    public void NonKeyboardReport_SplitOneCharAtATime_IsDroppedCompletely(string report)
    {
        var router = CreateRouter();
        var actions = new List<InputAction>();

        foreach (var ch in "a" + report + "b")
        {
            actions.AddRange(router.ProcessChunk([ch]));
        }

        Assert.Equal("ab", ForwardedText(actions));
        Assert.False(router.HasPendingPrefix);
    }

    [Theory]
    [InlineData(Esc + "[M !#")]
    [InlineData(Esc + "[M !\u007F")]
    public void X10MouseReport_SplitBeforeM_WithPayloadInSameChunkAsM_IsDropped(string report)
    {
        var router = CreateRouter();
        var actions = new List<InputAction>();

        actions.AddRange(router.ProcessChunk("a" + Esc + "["));
        actions.AddRange(router.ProcessChunk(report[2..] + "b"));

        Assert.Equal("ab", ForwardedText(actions));
        Assert.False(router.HasPendingPrefix);
    }

    [Fact]
    public void StandaloneEscM_InSeparateChunkFromTypedChars_NeverSwallowsSubsequentInput()
    {
        var router = CreateRouter();

        var first = router.ProcessChunk(Esc + "[M");
        var second = router.ProcessChunk("abc");

        Assert.Equal(Esc + "[M", ForwardedText(first));
        Assert.Equal("abc", ForwardedText(second));
        Assert.False(router.HasPendingPrefix);
    }

    [Theory]
    [InlineData(Esc + "[<35;65;28M")]
    [InlineData(Esc + "[35;10;20M")]
    [InlineData(Esc + "[M !#")]
    [InlineData(Esc + "[I")]
    [InlineData(Esc + "[O")]
    public void ArmedChord_FollowedByNonKeyboardReport_DropsReportAndKeepsChordArmed(string report)
    {
        var router = CreateRouter();

        router.ProcessChunk(CommandKey.ToString());
        var reportActions = router.ProcessChunk(report);

        Assert.Empty(reportActions);
        Assert.True(router.IsChordArmed);

        var chordActions = router.ProcessChunk("b");
        Assert.Equal(InputAction.Chord('b'), Assert.Single(chordActions));
        Assert.False(router.IsChordArmed);
    }

    [Fact]
    public void X10MousePrefix_WithTruncatedPayloadBeforeExitKey_StillExitsImmediately()
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk(Esc + "[M " + EscapeKey);

        Assert.Equal(InputActionKind.Exit, actions[^1].Kind);
        Assert.False(router.HasPendingPrefix);
    }

    [Fact]
    public void X10MousePrefix_InterruptedByControlCharInSameChunk_ForwardsBothIntact()
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk(Esc + "[M\r");

        Assert.Equal(Esc + "[M\r", ForwardedText(actions));
        Assert.False(router.HasPendingPrefix);
    }

    [Fact]
    public void NonKeyboardReport_InsideBracketedPaste_IsForwardedLiterally()
    {
        var router = CreateRouter();
        const string inner = Esc + "[<35;65;28M" + Esc + "[I";

        var actions = router.ProcessChunk(PasteEnter + inner + PasteLeave);

        Assert.Equal(inner, ForwardedText(actions));
        Assert.False(router.IsInBracketedPaste);
    }

    [Fact]
    public void BracketedPaste_WhenDeviceRequestedPasteMode_ForwardsDelimitersWhileProtectingInnerExitKey()
    {
        var devicePasteEnabled = true;
        var router = new InputRouter(
            timeProvider: new FakeTimeProvider(),
            filterNonKeyboardReports: false,
            forwardBracketedPasteDelimiters: () => devicePasteEnabled);

        const string inner = "ab\u001Dcd";
        var first = router.ProcessChunk(PasteEnter + inner + PasteLeave);

        Assert.Equal(PasteEnter + inner + PasteLeave, ForwardedText(first));
        Assert.DoesNotContain(first, static action => action.Kind == InputActionKind.Exit);
        Assert.False(router.IsInBracketedPaste);

        // Once the device disables ?2004l, delimiters revert to being stripped.
        devicePasteEnabled = false;
        var second = router.ProcessChunk(PasteEnter + inner + PasteLeave);

        Assert.Equal(inner, ForwardedText(second));
        Assert.DoesNotContain(second, static action => action.Kind == InputActionKind.Exit);
    }

    [Fact]
    public void BracketedPaste_PairsLeaveDelimiterWithEnterStateEvenIfDeviceTogglesMidPaste()
    {
        var devicePasteEnabled = true;
        var router = new InputRouter(
            timeProvider: new FakeTimeProvider(),
            filterNonKeyboardReports: false,
            forwardBracketedPasteDelimiters: () => devicePasteEnabled);

        var enter = router.ProcessChunk(PasteEnter + "line1");
        devicePasteEnabled = false;
        var leave = router.ProcessChunk("line2" + PasteLeave);

        Assert.Equal(PasteEnter + "line1", ForwardedText(enter));
        Assert.Equal("line2" + PasteLeave, ForwardedText(leave));
        Assert.False(router.IsInBracketedPaste);
    }

    [Theory]
    [InlineData(Esc + "[<0;10;20M")]
    [InlineData(Esc + "[35;10;20M")]
    [InlineData(Esc + "[M !#")]
    [InlineData(Esc + "[I")]
    [InlineData(Esc + "[O")]
    public void NonKeyboardReport_WhenFilteringDisabledForRawMode_IsForwardedVerbatim(string report)
    {
        var router = new InputRouter(
            timeProvider: new FakeTimeProvider(),
            filterNonKeyboardReports: false);

        var actions = router.ProcessChunk(report);

        Assert.Equal(report, ForwardedText(actions));
    }

    [Fact]
    public void Ss3FunctionKeys_AreNeverMistakenForFocusEvents()
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk(Esc + "OP" + Esc + "OQ");

        Assert.Equal(Esc + "OP" + Esc + "OQ", ForwardedText(actions));
    }

    [Theory]
    [InlineData(Esc + "[<1;2M")]
    [InlineData(Esc + "[<1;2;3;4M")]
    [InlineData(Esc + "[1;2M")]
    [InlineData(Esc + "[1;;3M")]
    public void MalformedMouseLikeSequences_AreNotDroppedByThreeParamMatcher(string sequence)
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk(sequence);

        Assert.Equal(sequence, ForwardedText(actions));
    }

    [Fact]
    public void OrphanedX10Prefix_FollowedByEmoji_PreservesSurrogatePairIntact()
    {
        var router = CreateRouter();

        var actions = router.ProcessChunk(Esc + "[M a😀");

        Assert.Equal(Esc + "[M a😀", ForwardedText(actions));
        Assert.False(router.HasPendingPrefix);
    }

    private static InputRouter CreateRouter(TimeProvider? timeProvider = null) =>
        new(timeProvider: timeProvider ?? new FakeTimeProvider());

    private static string ForwardedText(IEnumerable<InputAction> actions) => string.Concat(
        actions
            .Where(static action => action.Kind == InputActionKind.Forward)
            .Select(static action => action.Text));
}
