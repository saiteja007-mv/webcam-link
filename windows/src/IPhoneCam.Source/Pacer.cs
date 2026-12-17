namespace IPhoneCam.Source;

/// <summary>Sub-millisecond sleeps for frame pacing (Thread.Sleep rounds to the ~15.6 ms system tick).</summary>
internal static unsafe partial class Pacer
{
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;

    /// <summary>Blocks the calling thread for the given 100 ns units.</summary>
    public static void Wait(long hundredNs)
    {
        if (hundredNs <= 0)
            return;

        // ponytail: one timer per call (a few µs), so concurrent RequestSample threads never share one.
        var timer = CreateWaitableTimerExW(0, 0, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (timer == 0)
        {
            Thread.Sleep((int)Math.Max(1, hundredNs / 10_000));
            return;
        }

        var due = -hundredNs; // negative = relative
        if (SetWaitableTimer(timer, &due, 0, 0, 0, 0) != 0)
            WaitForSingleObject(timer, 0xFFFFFFFF);
        else
            Thread.Sleep((int)Math.Max(1, hundredNs / 10_000));
        CloseHandle(timer);
    }

    [LibraryImport("kernel32", EntryPoint = "CreateWaitableTimerExW")]
    private static partial nint CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);

    [LibraryImport("kernel32")]
    private static partial int SetWaitableTimer(nint timer, long* dueTime, int period, nint completion, nint arg, int resume);

    [LibraryImport("kernel32")]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32")]
    private static partial int CloseHandle(nint handle);
}
