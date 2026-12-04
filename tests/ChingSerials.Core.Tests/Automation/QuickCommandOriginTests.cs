using System.Text;
using ChingSerials.Core.Automation;
using Xunit;

namespace ChingSerials.Core.Tests.Automation;

/// <summary>
/// Z5 provenance defaults: manual Quick Command clicks/hotkeys stay <see cref="FrameOrigin.User"/>
/// while built-in automation and sequences stamp <see cref="FrameOrigin.Automation"/>.
/// </summary>
public sealed class QuickCommandOriginTests
{
    [Fact]
    public void QuickCommand_DefaultOrigin_IsUser_ForClicksAndHotkeys()
    {
        var command = new QuickCommand("qc", "Name", "AT");

        Assert.Equal(FrameOrigin.User, command.ToSendRequest().Origin);
    }

    [Fact]
    public void QuickCommand_ExplicitOrigin_IsHonoured()
    {
        var command = new QuickCommand("qc", "Name", "AT");

        Assert.Equal(FrameOrigin.Automation, command.ToSendRequest(FrameOrigin.Automation).Origin);
    }

    [Fact]
    public async Task QuickCommandSequenceRunner_StampsAutomation()
    {
        var session = new FakeSession();
        await using var runner = new QuickCommandSequenceRunner();

        runner.Start(
            session,
            [new QuickCommand("a", "A", "A"), new QuickCommand("b", "B", "B")],
            defaultDelayMs: 10);

        await WaitUntilAsync(() => session.Sent.Length == 2);
        await runner.StopAsync();

        Assert.All(session.Sent, request => Assert.Equal(FrameOrigin.Automation, request.Origin));
    }

    [Fact]
    public async Task PeriodicSender_StampsAutomation()
    {
        var session = new FakeSession();
        var sender = new PeriodicSender();
        await using (sender)
        {
            sender.Start(
                session,
                new PeriodicSendOptions(
                    new SendRequest("A", PayloadFormat.Text),
                    IntervalMs: PeriodicSender.MinIntervalMs,
                    MaxCount: 1));

            await WaitUntilAsync(() => session.Sent.Length == 1);
            await sender.StopAsync();
        }

        Assert.All(session.Sent, request => Assert.Equal(FrameOrigin.Automation, request.Origin));
    }

    [Fact]
    public async Task AutoReplyRule_AndAutoReplyTap_StampAutomation()
    {
        var rule = new AutoReplyRule("rule", "Rule", "PING", ReplyPayload: "PONG");
        Assert.Equal(FrameOrigin.Automation, rule.ToSendRequest().Origin);

        var session = new FakeSession();
        await using var tap = new AutoReplyTap();
        tap.Attach(session);
        tap.SetRules([rule]);
        tap.IsEnabled = true;

        var rx = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes("PING"));
        tap.OnFrame(in rx);

        await WaitUntilAsync(() => session.Sent.Length == 1);
        Assert.Equal(FrameOrigin.Automation, session.Sent[0].Origin);
    }

    [Fact]
    public void SequenceStep_DefaultsToAutomation()
    {
        var step = new SequenceStep("s1", "Step", "AT");

        Assert.Equal(FrameOrigin.Automation, step.ToSendRequest().Origin);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("Timed out waiting for condition.");
    }
}
