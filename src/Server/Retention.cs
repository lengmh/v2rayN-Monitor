using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using V2rayNMonitor.Core;

namespace V2rayNMonitor.Server;

public sealed partial class MonitorServer
{
    private sealed record RetentionSettings(HistoryPolicy Policy, DateOnly? RemovedThrough = null,
        DateOnly? LastDaily = null, DateTimeOffset? CheckedAt = null, HistoryCleanup? Last = null);
    private sealed record RetentionChange(HistoryPolicy Policy, bool Confirm, Guid Revision, string TimeZoneId);
    private readonly object retentionGate = new();
    private readonly SemaphoreSlim retentionWake = new(0, 1);
    private Task retentionWorker = Task.CompletedTask;
    private RetentionSettings retentionState = new(new());
    private Guid retentionRevision = Guid.NewGuid();
    private bool retentionRequested;
    private CancellationTokenSource? activeCleanup;
    private string? retentionError;
    private string RetentionPath => Path.Combine(dataDir, "retention.json");
    private HistoryRetention Cleaner => Scopes?.Retention ?? Ledger.Retention;
    internal HistoryCleanup? LastCleanup => Volatile.Read(ref retentionState).Last;
    // Let synthetic probes observe completion without issuing extra SQL previews.
    internal bool RetentionRunning
    {
        get { lock (retentionGate) return activeCleanup != null || retentionRequested; }
    }

    private void LoadRetention()
    {
        try
        {
            if (!File.Exists(RetentionPath)) return;
            var saved = JsonSerializer.Deserialize<RetentionSettings>(File.ReadAllText(RetentionPath), Json);
            if (saved?.Policy is null) throw new JsonException();
            saved.Policy.Validate();
            retentionState = saved;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            retentionError = "无法读取清理策略，已暂停清理。请核对后重新保存。";
        }
    }

    private void PersistRetention(RetentionSettings value)
    {
        var temp = RetentionPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, value, Json);
            File.Move(temp, RetentionPath, true);
            Volatile.Write(ref retentionState, value);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void MapRetention()
    {
        app.MapGet("/api/retention", () =>
        {
            lock (retentionGate)
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(Settings.TimeZoneId);
                return new
                {
                    retentionState.Policy, retentionState.RemovedThrough, retentionState.CheckedAt, retentionState.Last,
                    preview = Cleaner.Preview(retentionState.Policy, DateTimeOffset.UtcNow, zone),
                    timeZoneId = zone.Id, revision = retentionRevision, running = activeCleanup != null || retentionRequested,
                    error = retentionError
                };
            }
        });
        app.MapPost("/api/retention/preview", (HistoryPolicy policy) =>
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(Settings.TimeZoneId);
            return new { preview = Cleaner.Preview(policy, DateTimeOffset.UtcNow, zone), timeZoneId = zone.Id };
        });
        app.MapPost("/api/retention", (RetentionChange change) =>
        {
            if (change.Policy is null || change.Policy.Enabled && !change.Confirm)
                return Results.BadRequest(new { error = "启用前请确认永久删除过期的本机历史。" });
            change.Policy.Validate();
            lock (retentionGate)
            {
                if (retentionRevision != change.Revision || TimeZoneInfo.FindSystemTimeZoneById(Settings.TimeZoneId).Id != change.TimeZoneId)
                    return Results.Conflict(new { error = "清理策略或统计时区已改变，请重新读取并预览。" });
                if (change.Policy.Enabled && activeCleanup != null)
                    return Results.Conflict(new { error = "上一次清理尚未结束，请稍后再试。" });
                PersistRetention(retentionState with { Policy = change.Policy, LastDaily = null });
                retentionRevision = Guid.NewGuid();
                retentionRequested = change.Policy.Enabled;
                retentionError = null;
                activeCleanup?.Cancel();
                if (retentionWake.CurrentCount == 0) retentionWake.Release();
                return Results.Ok(new { saved = true });
            }
        });
    }

    private async Task RetentionLoopAsync()
    {
        var stop = Stopping;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                CheckRetention(stop);
                var delay = Volatile.Read(ref retentionState).Policy.Enabled ? TimeSpan.FromMinutes(1) : Timeout.InfiniteTimeSpan;
                await retentionWake.WaitAsync(delay, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private void CheckRetention(CancellationToken stop)
    {
        var now = DateTimeOffset.UtcNow;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(Settings.TimeZoneId);
        var local = TimeZoneInfo.ConvertTime(now, zone);
        HistoryPolicy? due;
        bool daily;
        lock (retentionGate)
        {
            var s = retentionState;
            due = s.Policy.Due(local, s.LastDaily, s.CheckedAt, retentionRequested);
            if (due is null) return;
            daily = local.Hour >= due.Hour && (s.LastDaily is null || DateOnly.FromDateTime(local.Date) > s.LastDaily);
            retentionRequested = false;
            activeCleanup = CancellationTokenSource.CreateLinkedTokenSource(stop);
        }
        try
        {
            var result = Cleaner.Run(due, now, zone, activeCleanup.Token, day =>
            {
                lock (retentionGate)
                {
                    if (!(retentionState.RemovedThrough >= day))
                    {
                        var next = retentionState with { RemovedThrough = day };
                        Volatile.Write(ref retentionState, next);
                        PersistRetention(next);
                    }
                }
            });
            lock (retentionGate)
            {
                if (activeCleanup.IsCancellationRequested) return;
                PersistRetention(retentionState with { Last = result, CheckedAt = now,
                    LastDaily = daily ? DateOnly.FromDateTime(local.Date) : retentionState.LastDaily });
                retentionError = null;
            }
        }
        catch (OperationCanceledException) when (activeCleanup.IsCancellationRequested) { }
        catch (Exception)
        {
            // No automatic retries after a failed day. Prior days may already be committed.
            lock (retentionGate)
            {
                retentionError = "清理失败，本次运行已暂停自动清理。已完成日期的删除无法撤回，请检查磁盘空间和目录权限。";
                var paused = retentionState with { Policy = retentionState.Policy with { Enabled = false } };
                Volatile.Write(ref retentionState, paused);
                try { PersistRetention(paused); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { retentionError += "停用状态未能写入，重启前请检查策略文件。"; }
                retentionRevision = Guid.NewGuid();
            }
        }
        finally
        {
            lock (retentionGate) { activeCleanup.Dispose(); activeCleanup = null; }
        }
    }
}
