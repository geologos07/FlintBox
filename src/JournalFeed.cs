// SPDX-License-Identifier: MPL-2.0
using System.Diagnostics;
using System.IO;

namespace FlintBox;

internal sealed class JournalFeed
{
    private readonly object sync = new();
    private readonly JournalHistory history = new();
    private readonly List<(JournalEntry Row, string Key)> replay = new(JournalHistory.ReplayLimit);
    private string status = "Подключаемся к журналу…";
    private bool recovering;
    private long started;

    internal async Task Follow(DeviceOperations operations, string? password, CancellationToken token)
    {
        int retry = 2;
        bool unavailableReported = false;
        bool reconnecting;
        lock (sync) reconnecting = history.Count != 0;
        while (!token.IsCancellationRequested)
        {
            long connected = 0;
            var sanitizer = new JournalSanitizer(password);
            try
            {
                await operations.FollowSystemJournal(password, line =>
                {
                    if (line.Length == 0) return;
                    var row = JournalParser.Parse(line, sanitizer, kernel: false);
                    var key = JournalHistory.Key(line);
                    lock (sync)
                    {
                        if (!recovering)
                        {
                            history.Add(row, key);
                            return;
                        }
                        started = Stopwatch.GetTimestamp();
                        replay.Add((row, key));
                        if (replay.Count == JournalHistory.ReplayLimit) CompleteReplay();
                    }
                }, () =>
                {
                    connected = Stopwatch.GetTimestamp();
                    lock (sync)
                    {
                        recovering = reconnecting && history.Count > 0;
                        status = "Поток журнала открыт.";
                        if (reconnecting) history.Add(JournalEntry.Note("logread", "Поток журнала открыт повторно."));
                    }
                }, token);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                if (token.IsCancellationRequested) return;
                if (connected != 0 && Stopwatch.GetElapsedTime(connected) >= TimeSpan.FromSeconds(30)) retry = 2;
                string problem = ex is IOException
                    ? new JournalSanitizer(password).Clean(ex.Message) : "Источник не ответил.";
                bool retryable = ex is not JournalSshRejected;
                lock (sync)
                {
                    // A second disconnect may truncate the replay before the last seen row.
                    if (history.PartialOverlap(replay)) { replay.Clear(); recovering = false; }
                    else CompleteReplay();
                    string message = (connected == 0 ? "Источник недоступен. " : "Разрыв потока. ") + problem;
                    if (connected != 0 || !unavailableReported || !retryable)
                        history.Add(JournalEntry.Note("logread", message));
                    unavailableReported = connected == 0;
                    status = retryable ? message + $" Повтор через {retry} с." : message;
                }
                if (!retryable) return;
            }
            reconnecting = true;
            await Task.Delay(TimeSpan.FromSeconds(retry), token);
            retry = Math.Min(15, retry * 2);
        }
    }

    internal (long Version, JournalEntry[]? Rows, long Evicted, string Status) Read(long previousVersion)
    {
        lock (sync)
        {
            if (recovering && replay.Count > 0 && Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(700)
                && !history.PartialOverlap(replay))
                CompleteReplay();
            return (history.Version, previousVersion == history.Version ? null : history.Snapshot(), history.Evicted, status);
        }
    }

    private void CompleteReplay()
    {
        if (replay.Count > 0) history.Recover(replay);
        replay.Clear();
        recovering = false;
    }
}
