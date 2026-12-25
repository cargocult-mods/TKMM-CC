using System.Diagnostics;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using Tkmm.Core;
using Tkmm.Core.Services;
using TkSharp.Core;

namespace Tkmm.Helpers;

/// <summary>
/// Lightweight UI-thread stall detector for diagnosing post-merge and click freezes in logs.
/// Polls the Avalonia UI dispatcher on a 250 ms cadence while the app is running and logs a
/// single [Perf] entry whenever the UI thread blocks for 400 ms or longer.
/// </summary>
public static class UiStallMonitor
{
    private const int PollIntervalMs = 250;
    private const int StallThresholdMs = 400;

    private static int _started;
    private static long _lastMergeCompletedTicks;
    private static volatile string _lastUiAction = "startup";

    public static void NoteUiAction(string action)
    {
        _lastUiAction = action;
    }

    public static void NoteMergeCompleted()
    {
        Interlocked.Exchange(ref _lastMergeCompletedTicks, Stopwatch.GetTimestamp());
        _lastUiAction = "merge-completed";
    }

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) {
            return;
        }

        var thread = new Thread(RunLoop) {
            IsBackground = true,
            Name = "TKMM-UiStallMonitor"
        };
        thread.Start();
    }

    private static void RunLoop()
    {
        var stateDbPath = Path.Combine(TKMM.ModManager.DataFolderPath, "state.db");

        while (true) {
            try {
                Thread.Sleep(PollIntervalMs);

                var dispatchedAt = Stopwatch.GetTimestamp();
                using var done = new ManualResetEventSlim(false);
                long servicedAt = 0;

                Dispatcher.UIThread.Post(() => {
                    servicedAt = Stopwatch.GetTimestamp();
                    done.Set();
                }, DispatcherPriority.Input);

                // Wait up to 30 s for the UI thread to process our probe.
                bool signaled = done.Wait(TimeSpan.FromSeconds(30));
                double stallMs = signaled
                    ? Stopwatch.GetElapsedTime(dispatchedAt, servicedAt).TotalMilliseconds
                    : Stopwatch.GetElapsedTime(dispatchedAt).TotalMilliseconds;

                if (stallMs < StallThresholdMs) {
                    continue;
                }

                long mergeTicks = Interlocked.Read(ref _lastMergeCompletedTicks);
                string sinceMerge = mergeTicks > 0
                    ? $"{Stopwatch.GetElapsedTime(mergeTicks).TotalSeconds:F1}s"
                    : "none";

                string stateDbInfo = "missing";
                try {
                    var fi = new FileInfo(stateDbPath);
                    if (fi.Exists) {
                        var ageMs = (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalMilliseconds;
                        stateDbInfo = $"{fi.Length / (1024.0 * 1024.0):F1}MB (age={ageMs:F0}ms)";
                    }
                }
                catch {
                    stateDbInfo = "unreadable";
                }

                bool csvRunning = SaveEditorGameDataExporter.Shared.IsExportRunning;

                TkLog.Instance.LogInformation(
                    "[Perf] UI stall {StallMs:F0}ms (timedOut={TimedOut}, sinceMerge={SinceMerge}, lastAction={Action}, stateDb={StateDb}, csvRunning={CsvRunning})",
                    stallMs, !signaled, sinceMerge, _lastUiAction, stateDbInfo, csvRunning);

                // If a stall timed out, wait briefly before the next probe to avoid log spam.
                if (!signaled) {
                    Thread.Sleep(2000);
                }
            }
            catch {
                // Never crash the app from a diagnostic thread.
                Thread.Sleep(1000);
            }
        }
    }
}
