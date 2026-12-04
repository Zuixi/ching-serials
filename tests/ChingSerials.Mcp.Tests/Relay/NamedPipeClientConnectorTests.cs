using System.IO.Pipes;
using ChingSerials.Mcp.Relay;
using Xunit;

namespace ChingSerials.Mcp.Tests.Relay;

/// <summary>
/// The zero-timeout <c>WaitNamedPipeW</c> probe must use the full Win32 pipe path; with the bare
/// name it always reports "not found" and Busy/AccessDenied classification breaks (Spec 12 §7.3).
/// </summary>
public sealed class NamedPipeClientConnectorTests
{
    [Theory]
    [InlineData("ChingSerials.Mcp.v1.abc", @"\\.\pipe\ChingSerials.Mcp.v1.abc")]
    [InlineData(@"\\.\pipe\ChingSerials.Mcp.v1.abc", @"\\.\pipe\ChingSerials.Mcp.v1.abc")]
    [InlineData(@"\\.\PIPE\ChingSerials.Mcp.v1.abc", @"\\.\PIPE\ChingSerials.Mcp.v1.abc")]
    public void Win32_pipe_path_is_fully_qualified(string input, string expected) =>
        Assert.Equal(expected, NamedPipeClientConnector.ToWin32PipePath(input));

    [Fact]
    public async Task Full_pipe_classification_reports_busy_when_all_instances_are_occupied()
    {
        var pipeName = $"ChingSerials.Mcp.Tests.Busy.{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var accept = server.WaitForConnectionAsync();
        await using var occupant = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await occupant.ConnectAsync(2_000, CancellationToken.None);
        await accept.WaitAsync(TimeSpan.FromSeconds(2));

        var connector = new NamedPipeClientConnector();
        var error = await Assert.ThrowsAsync<PipeConnectException>(
            () => connector.ConnectAsync(pipeName, TimeSpan.FromMilliseconds(100), CancellationToken.None));

        Assert.Equal(PipeConnectFailure.Busy, error.Failure);
    }

    [Fact]
    public async Task Missing_pipe_remains_classified_as_not_found()
    {
        var connector = new NamedPipeClientConnector();
        var error = await Assert.ThrowsAsync<PipeConnectException>(
            () => connector.ConnectAsync(
                $"ChingSerials.Mcp.Tests.Missing.{Guid.NewGuid():N}",
                TimeSpan.FromMilliseconds(50),
                CancellationToken.None));

        Assert.Equal(PipeConnectFailure.NotFound, error.Failure);
    }
}
