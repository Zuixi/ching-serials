using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.JobObjects;

namespace ChingSerials.Mcp.Relay;

/// <summary>Result of the job-object breakaway probe (Spec 12 §7.4).</summary>
internal readonly record struct JobBreakawayState(bool IsInJob, bool BreakawayAllowed);

/// <summary>Thin CsWin32 wrapper around the job-object queries used by the detached launcher.</summary>
internal interface IJobObjectProbe
{
    JobBreakawayState Query();
}

internal sealed class Win32JobObjectProbe : IJobObjectProbe
{
    public unsafe JobBreakawayState Query()
    {
        var current = NativeMethods.GetCurrentProcess();
        BOOL inJob;
        if (NativeMethods.IsProcessInJob(current, default, &inJob) == false || inJob == false)
        {
            return new JobBreakawayState(IsInJob: false, BreakawayAllowed: true);
        }

        var information = default(JOBOBJECT_EXTENDED_LIMIT_INFORMATION);
        var size = (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION);
        if (NativeMethods.QueryInformationJobObject(
                default,
                JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
                &information,
                size,
                null) == false)
        {
            // Being in a job whose limits cannot be read is treated as a no-breakaway job so the
            // launcher falls back to the Explorer shell path.
            return new JobBreakawayState(IsInJob: true, BreakawayAllowed: false);
        }

        var flags = information.BasicLimitInformation.LimitFlags;
        var allowed = (flags & JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_BREAKAWAY_OK) != 0
            || (flags & JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK) != 0;

        return new JobBreakawayState(IsInJob: true, BreakawayAllowed: allowed);
    }
}
