using System.Diagnostics;
using System.Runtime.InteropServices;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Relay;
using ChingSerials.Mcp.Tests.Support;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace ChingSerials.Mcp.Tests.Relay;

/// <summary>
/// Verifies the real <c>CreateProcessW</c> path launches detached: the child must not inherit the
/// host's handles (Spec 12 §7.4, ADR-0011 §2.6), proven with an inheritable file handle that would
/// otherwise keep the file locked after the parent releases it.
/// </summary>
[Collection("McpProcessLaunch")]
public sealed class DetachedGuiLauncherTests
{
    private const uint GenericRead = 0x8000_0000;
    private const uint FileShareRead = 0x0000_0001;
    private const uint OpenAlways = 4;
    private const uint FileAttributeNormal = 0x0000_0080;

    [Fact]
    public void Launched_child_does_not_inherit_parent_handles()
    {
        var launcher = new DetachedGuiLauncher(
            new FakeJobObjectProbe(),
            new FakeUserSessionProbe());

        var ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.True(File.Exists(ping), "ping.exe must exist to run the detached-launch test.");

        var filePath = Path.Combine(Path.GetTempPath(), $"ching-handle-{Guid.NewGuid():N}.tmp");
        var security = new SecurityAttributes
        {
            Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
            InheritHandle = true,
        };

        using var handle = CreateFileW(
            filePath,
            GenericRead,
            FileShareRead,
            ref security,
            OpenAlways,
            FileAttributeNormal,
            IntPtr.Zero);

        Assert.False(handle.IsInvalid, $"CreateFileW failed: {Marshal.GetLastPInvokeError()}");

        var outcome = launcher.Launch(ping, "-n 30 127.0.0.1", minimized: false);
        Assert.True(outcome.Launched, outcome.ErrorMessage);
        Assert.False(outcome.UsedExplorerFallback);
        Assert.NotNull(outcome.ProcessId);

        Process? child = null;
        try
        {
            child = Process.GetProcessById(outcome.ProcessId!.Value);
            Assert.False(child.HasExited);

            // Release the only handle the parent owns. If the child had inherited the inheritable
            // handle, the file would remain open with FILE_SHARE_READ and deleting it would fail.
            handle.Dispose();
            File.Delete(filePath);
            Assert.False(File.Exists(filePath));
        }
        finally
        {
            if (child is { HasExited: false })
            {
                child.Kill(entireProcessTree: true);
            }

            child?.Dispose();
            if (File.Exists(filePath))
            {
                // Best-effort cleanup: a concurrent test run can briefly keep the delete pending, and
                // an IOException here must never mask the real assertion result.
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        File.Delete(filePath);
                        break;
                    }
                    catch (IOException)
                    {
                        Thread.Sleep(20);
                    }
                }
            }
        }
    }

    [Fact]
    public void Session_zero_reports_headless_guidance_without_launching()
    {
        var launcher = new DetachedGuiLauncher(
            new FakeJobObjectProbe(),
            new FakeUserSessionProbe { IsSessionZero = true });

        var outcome = launcher.Launch(
            Path.Combine(Environment.SystemDirectory, "ping.exe"),
            "-n 5 127.0.0.1",
            minimized: false);

        Assert.False(outcome.Launched);
        Assert.Contains("--headless", outcome.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Packaged_explorer_fallback_prefers_app_execution_alias_and_validator_trusts_package_sibling()
    {
        var tempPkg = Path.Combine(Path.GetTempPath(), $"ching-msix-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempPkg);
        try
        {
            var appExe = Path.Combine(tempPkg, "ChingSerials.App.exe");
            var mcpExe = Path.Combine(tempPkg, "ChingSerials.Mcp.exe");
            File.WriteAllText(appExe, "stub");
            File.WriteAllText(mcpExe, "stub");

            var validator = new GuiExecutableValidator(new GuiExecutableValidatorOptions
            {
                ExplicitPath = appExe,
                SelfExecutablePath = mcpExe,
                PackageIdentityProvider = () => new PackageIdentityInfo(
                    "Zuixi.ChingSerials_2.3.0.0_x64__abc",
                    "Zuixi.ChingSerials_abc",
                    tempPkg),
            });

            var result = validator.Validate();
            Assert.True(result.IsValid, result.Reason);
            Assert.Equal(Path.GetFullPath(appExe), result.ResolvedPath);

            var expectedAlias = @"C:\Users\dev\AppData\Local\Microsoft\WindowsApps\ching-serials.exe";
            var resolvedTarget = DetachedGuiLauncher.ResolveExplorerLaunchTarget(
                appExe,
                isPackagedProvider: () => true,
                aliasResolver: name => name == WindowsPackageIdentity.AppExecutionAliasName ? expectedAlias : null);
            Assert.Equal(expectedAlias, resolvedTarget);

            var unpackagedTarget = DetachedGuiLauncher.ResolveExplorerLaunchTarget(
                appExe,
                isPackagedProvider: () => false,
                aliasResolver: _ => expectedAlias);
            Assert.Equal(appExe, unpackagedTarget);
        }
        finally
        {
            if (Directory.Exists(tempPkg))
            {
                Directory.Delete(tempPkg, recursive: true);
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        ref SecurityAttributes lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Length;

        public IntPtr SecurityDescriptor;

        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }
}
