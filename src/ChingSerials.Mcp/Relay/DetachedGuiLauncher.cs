using System.Runtime.InteropServices;
using ChingSerials.Core.Storage;
using Windows.Win32;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.WindowsAndMessaging;

namespace ChingSerials.Mcp.Relay;

/// <summary>
/// Launches the GUI outside the AI host's job object (Spec 12 §7.4 / ADR-0011 §2.6).
/// The direct <c>CreateProcessW</c> path never inherits handles; when the host job forbids
/// breakaway (VS Code / Copilot), the Explorer shell is asked to start the process on a dedicated
/// STA thread so it is parented to Explorer instead.
/// </summary>
internal sealed class DetachedGuiLauncher : IDetachedGuiLauncher
{
    private readonly IJobObjectProbe _jobProbe;
    private readonly IUserSessionProbe _sessionProbe;

    public DetachedGuiLauncher(IJobObjectProbe? jobProbe = null, IUserSessionProbe? sessionProbe = null)
    {
        _jobProbe = jobProbe ?? new Win32JobObjectProbe();
        _sessionProbe = sessionProbe ?? new Win32UserSessionProbe();
    }

    public GuiLaunchOutcome Launch(string executablePath, string? arguments, bool minimized)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        if (_sessionProbe.IsSessionZero)
        {
            return GuiLaunchOutcome.Failure(
                "Interactive desktop is unavailable (Session 0). Use --headless mode instead.");
        }

        var state = _jobProbe.Query();
        if (!state.IsInJob || state.BreakawayAllowed)
        {
            var direct = TryCreateProcess(executablePath, arguments, minimized, state.IsInJob);
            if (direct.Launched)
            {
                return direct;
            }
        }

        var explorerTarget = ResolveExplorerLaunchTarget(executablePath);
        var explorer = ExplorerShellLauncher.TryLaunch(explorerTarget, arguments, minimized);
        return explorer ?? GuiLaunchOutcome.Failure(
            "Unable to launch Ching Serials outside the host job (Explorer desktop shell unavailable). " +
            "Start Ching Serials manually or use --headless.");
    }

    /// <summary>
    /// When running inside an MSIX package, Explorer (<c>IShellDispatch2.ShellExecute</c>) is an
    /// unpackaged host that cannot directly preserve package identity when launching a raw binary
    /// inside <c>WindowsApps</c>. Prefer the registered <c>AppExecutionAlias</c> so the launched
    /// GUI inherits the package identity and shares the same physical AppData location.
    /// </summary>
    internal static string ResolveExplorerLaunchTarget(
        string executablePath,
        Func<bool>? isPackagedProvider = null,
        Func<string, string?>? aliasResolver = null)
    {
        var isPackaged = (isPackagedProvider ?? (static () => WindowsPackageIdentity.Current.IsPackaged))();
        if (!isPackaged)
        {
            return executablePath;
        }

        if (!string.Equals(Path.GetFileName(executablePath), "ChingSerials.App.exe", StringComparison.OrdinalIgnoreCase))
        {
            return executablePath;
        }

        var alias = (aliasResolver ?? (static name => WindowsPackageIdentity.TryResolveExistingAppExecutionAliasPath(name)))(
            WindowsPackageIdentity.AppExecutionAliasName);
        return !string.IsNullOrWhiteSpace(alias) ? alias : executablePath;
    }

    private static unsafe GuiLaunchOutcome TryCreateProcess(
        string executablePath,
        string? arguments,
        bool minimized,
        bool inJob)
    {
        var commandLine = BuildCommandLine(executablePath, arguments) + "\0";
        var commandChars = commandLine.ToCharArray();
        var commandSpan = commandChars.AsSpan();

        var startup = default(STARTUPINFOW);
        startup.cb = (uint)sizeof(STARTUPINFOW);
        if (minimized)
        {
            startup.dwFlags = STARTUPINFOW_FLAGS.STARTF_USESHOWWINDOW;
            startup.wShowWindow = (ushort)SHOW_WINDOW_CMD.SW_SHOWMINNOACTIVE;
        }

        var creationFlags = PROCESS_CREATION_FLAGS.CREATE_NEW_PROCESS_GROUP;
        if (inJob)
        {
            creationFlags |= PROCESS_CREATION_FLAGS.CREATE_BREAKAWAY_FROM_JOB;
        }

        var workingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory;

        var created = NativeMethods.CreateProcess(
            executablePath,
            ref commandSpan,
            null,
            null,
            false,
            creationFlags,
            null,
            workingDirectory,
            in startup,
            out var processInformation);

        if (!created)
        {
            var error = Marshal.GetLastPInvokeError();
            return GuiLaunchOutcome.Failure($"CreateProcessW failed with Win32 error {error}.");
        }

        var processId = unchecked((int)processInformation.dwProcessId);
        NativeMethods.CloseHandle(processInformation.hProcess);
        NativeMethods.CloseHandle(processInformation.hThread);
        return GuiLaunchOutcome.Success(processId, usedExplorerFallback: false);
    }

    private static string BuildCommandLine(string executablePath, string? arguments)
    {
        var quoted = "\"" + executablePath.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        return string.IsNullOrWhiteSpace(arguments) ? quoted : quoted + " " + arguments;
    }
}

/// <summary>
/// Explorer <c>IShellDispatch2.ShellExecute</c> fallback (Spec 12 §7.4.4). COM is apartment-bound,
/// so the whole chain runs on a dedicated STA thread and is joined with a bounded timeout.
/// </summary>
internal static class ExplorerShellLauncher
{
    private const int SwcDesktop = 8;
    private const int SwfoNeedDispatch = 1;
    private const int SvgioBackground = 0;
    private const int SwShowNormal = 1;
    private const int SwShowMinNoActive = 7;

    private static readonly Guid _clsidShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid _sidTopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid _iidShellBrowser = new("000214E2-0000-0000-C000-000000000046");
    private static readonly Guid _iidDispatch = new("00020400-0000-0000-C000-000000000046");

    public static GuiLaunchOutcome? TryLaunch(string executablePath, string? arguments, bool minimized)
    {
        GuiLaunchOutcome? outcome = null;
        Exception? failure = null;

        var thread = new Thread(
            () =>
            {
                try
                {
                    outcome = LaunchOnStaThread(executablePath, arguments, minimized);
                }
                catch (Exception ex)
                {
                    // The Explorer fallback runs on a background STA thread: no exception may ever
                    // escape and crash the relay process. TryLaunch surfaces GUI_UNAVAILABLE instead.
                    failure = ex;
                }
            })
        {
            IsBackground = true,
            Name = "ChingSerials.Mcp.ExplorerLaunch",
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!thread.Join(TimeSpan.FromSeconds(15)))
        {
            return null;
        }

        return failure is null ? outcome : null;
    }

    private static GuiLaunchOutcome? LaunchOnStaThread(string executablePath, string? arguments, bool minimized)
    {
        var shellWindowsType = Type.GetTypeFromCLSID(_clsidShellWindows, throwOnError: true)!;
        object? shellWindowsObj = null;
        object? desktop = null;
        object? browserObj = null;
        object? viewObj = null;
        object? folderViewObj = null;
        object? shellApplicationObj = null;
        IntPtr browserPointer = IntPtr.Zero;
        IntPtr viewPointer = IntPtr.Zero;
        IntPtr dispatchPointer = IntPtr.Zero;

        try
        {
            shellWindowsObj = Activator.CreateInstance(shellWindowsType);
            if (shellWindowsObj is not IShellWindows shellWindows)
            {
                return null;
            }

            object location = null!;
            object locationRoot = null!;
            desktop = shellWindows.FindWindowSW(
                ref location,
                ref locationRoot,
                SwcDesktop,
                out _,
                SwfoNeedDispatch);

            if (desktop is not IServiceProvider serviceProvider)
            {
                return null;
            }

            var serviceId = _sidTopLevelBrowser;
            var browserIid = _iidShellBrowser;

            if (serviceProvider.QueryService(ref serviceId, ref browserIid, out browserPointer) < 0
                || browserPointer == IntPtr.Zero)
            {
                return null;
            }

            browserObj = Marshal.GetObjectForIUnknown(browserPointer);
            var browser = (IShellBrowser)browserObj;
            if (browser.QueryActiveShellView(out viewPointer) < 0 || viewPointer == IntPtr.Zero)
            {
                return null;
            }

            viewObj = Marshal.GetObjectForIUnknown(viewPointer);
            var view = (IShellView)viewObj;
            var dispatchIid = _iidDispatch;
            if (view.GetItemObject(SvgioBackground, ref dispatchIid, out dispatchPointer) < 0
                || dispatchPointer == IntPtr.Zero)
            {
                return null;
            }

            folderViewObj = Marshal.GetObjectForIUnknown(dispatchPointer);
            var folderView = (IShellFolderViewDual)folderViewObj;
            shellApplicationObj = folderView.Application;
            var shellApplication = (IShellDispatch2)shellApplicationObj;
            shellApplication.ShellExecute(
                executablePath,
                arguments ?? string.Empty,
                Path.GetDirectoryName(executablePath) ?? string.Empty,
                "open",
                minimized ? SwShowMinNoActive : SwShowNormal);

            return GuiLaunchOutcome.Success(processId: null, usedExplorerFallback: true);
        }
        finally
        {
            ReleaseComObject(shellApplicationObj);
            ReleaseComObject(folderViewObj);
            ReleaseComObject(viewObj);
            ReleaseComObject(browserObj);
            ReleaseComObject(desktop);
            ReleaseComObject(shellWindowsObj);

            // Marshal.GetObjectForIUnknown AddRefs the RCW, so each raw pointer needs one Release.
            if (dispatchPointer != IntPtr.Zero)
            {
                Marshal.Release(dispatchPointer);
            }

            if (viewPointer != IntPtr.Zero)
            {
                Marshal.Release(viewPointer);
            }

            if (browserPointer != IntPtr.Zero)
            {
                Marshal.Release(browserPointer);
            }
        }
    }

    private static void ReleaseComObject(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            Marshal.FinalReleaseComObject(comObject);
        }
    }

    [ComImport]
    [Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IShellWindows
    {
        [DispId(0x60020008)]
        object FindWindowSW(
            ref object location,
            ref object locationRoot,
            int windowClass,
            out int hwnd,
            int options);
    }

    [ComImport]
    [Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid service, ref Guid interfaceId, out IntPtr result);
    }

    [ComImport]
    [Guid("000214E2-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig]
        int GetWindow(out IntPtr hwnd);

        [PreserveSig]
        int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enterMode);

        [PreserveSig]
        int InsertMenusSB(IntPtr sharedMenu, IntPtr menuWidths);

        [PreserveSig]
        int SetMenuSB(IntPtr sharedMenu, IntPtr holeMenu, IntPtr activeObject);

        [PreserveSig]
        int RemoveMenusSB(IntPtr sharedMenu);

        [PreserveSig]
        int SetStatusTextSB(IntPtr statusText);

        [PreserveSig]
        int EnableModelessSB([MarshalAs(UnmanagedType.Bool)] bool enable);

        [PreserveSig]
        int TranslateAcceleratorSB(IntPtr message, ushort commandId);

        [PreserveSig]
        int BrowseObject(IntPtr itemIdList, uint flags);

        [PreserveSig]
        int GetViewStateStream(uint mode, out IntPtr stream);

        [PreserveSig]
        int GetControlWindow(uint id, out IntPtr hwnd);

        [PreserveSig]
        int SendControlMsg(uint id, uint message, IntPtr wParam, IntPtr lParam, out IntPtr result);

        [PreserveSig]
        int QueryActiveShellView(out IntPtr view);

        [PreserveSig]
        int OnViewWindowActive(IntPtr view);

        [PreserveSig]
        int SetToolbarItems(IntPtr buttons, uint buttonCount, uint flags);
    }

    [ComImport]
    [Guid("000214E3-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        [PreserveSig]
        int GetWindow(out IntPtr hwnd);

        [PreserveSig]
        int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enterMode);

        [PreserveSig]
        int TranslateAccelerator(IntPtr message);

        [PreserveSig]
        int EnableModeless([MarshalAs(UnmanagedType.Bool)] bool enable);

        [PreserveSig]
        int UIActivate(uint state);

        [PreserveSig]
        int Refresh();

        [PreserveSig]
        int CreateViewWindow(IntPtr previousView, IntPtr folderSettings, IntPtr browser, out IntPtr viewRect);

        [PreserveSig]
        int DestroyViewWindow();

        [PreserveSig]
        int GetCurrentInfo(IntPtr folderSettings);

        [PreserveSig]
        int AddPropertySheetPages(uint reserved, IntPtr callback, IntPtr parameter);

        [PreserveSig]
        int SaveViewState();

        [PreserveSig]
        int SelectItem(IntPtr item, uint flags);

        [PreserveSig]
        int GetItemObject(uint item, ref Guid interfaceId, out IntPtr result);
    }

    [ComImport]
    [Guid("E7A1AF80-4D96-11CF-960C-0080C7F4EE85")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IShellFolderViewDual
    {
        [DispId(0x60020000)]
        object Application
        {
            [return: MarshalAs(UnmanagedType.IDispatch)]
            get;
        }
    }

    [ComImport]
    [Guid("A4C6892C-3BA9-11D2-9DEA-00C04FB16162")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IShellDispatch2
    {
        [DispId(0x60030001)]
        void ShellExecute(
            [MarshalAs(UnmanagedType.BStr)] string file,
            [MarshalAs(UnmanagedType.Struct)] object? arguments,
            [MarshalAs(UnmanagedType.Struct)] object? directory,
            [MarshalAs(UnmanagedType.BStr)] string operation,
            [MarshalAs(UnmanagedType.Struct)] object? show);
    }
}
