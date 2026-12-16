using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using V2rayNMonitor.Core;

namespace V2rayNMonitor.Server;

// Only supplied by the host at startup. Neither path nor digest comes from HTTP or settings.
public sealed record RustHistoryOptions(string Executable, string Sha256)
{
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan Idle { get; init; } = TimeSpan.FromMinutes(1);
}

internal sealed class RustHistoryReader(RustHistoryOptions options, string database, bool display) : IAsyncDisposable
{
    private sealed record Reply(long Id, ScopeHistory History);
    private static readonly JsonSerializerOptions Wire = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };
    private readonly SemaphoreSlim gate = new(1, 1);
    private Process? worker;
    private Timer? idle;
    private long lastUse, sequence;
    private bool disposed, attemptedPreparation;
    internal long Reads { get; private set; }
    internal long Failures { get; private set; }
    internal long Starts { get; private set; }
    internal bool Prepared { get; private set; }
    internal double VerifyMs { get; private set; }
    internal double LaunchMs { get; private set; }
    internal double FirstExchangeMs { get; private set; }
    internal bool Busy => gate.CurrentCount == 0;
    internal bool Running => Volatile.Read(ref worker) is not null;
    internal int? WorkerId => worker?.Id;

    // After an authenticated dashboard has received a populated summary, hide
    // the first launch cost in the user's reading time. Never send a speculative
    // query, restart after idle or prolong the idle lease on dashboard polling.
    internal void PrepareOnce()
    {
        if (!gate.Wait(0)) return;
        try
        {
            if (disposed || attemptedPreparation || Starts != 0) return;
            attemptedPreparation = true;
            worker = Start();
            Prepared = true;
            RenewIdle();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            Win32Exception or InvalidOperationException)
        {
            // The summary is already complete. A real request still verifies
            // the executable and uses the regular fallback if necessary.
            Reset();
        }
        finally { gate.Release(); }
    }

    // Keep a single in-flight request. Concurrent reads take the existing C# path
    // immediately, without queuing behind a large query or creating more processes.
    internal async Task<ScopeHistory?> TryReadAsync(ScopeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var zone = TimeZoneInfo.TryConvertWindowsIdToIanaId(query.TimeZoneId, out var iana) ? iana : query.TimeZoneId;
        if (zone == "Asia/Calcutta") zone = "Asia/Kolkata";
        // Restrict the experiment to calendar rules covered by the comparison fixtures.
        if (zone is not ("UTC" or "Etc/UTC" or "Asia/Shanghai" or "America/New_York" or
            "Asia/Hong_Kong" or "Asia/Tokyo" or "Asia/Kolkata" or
            "America/Los_Angeles" or "Europe/London") ||
            query.Start.UtcDateTime.Year < 2007 || !gate.Wait(0)) return null;
        try
        {
            if (disposed) return null;
            var id = ++sequence;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { Id = id, Query = query with { TimeZoneId = zone } });
            if (bytes.Length > 1024 * 1024) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(options.Timeout);
            var child = worker ??= Start();
            Reply? reply;
            var exchange = Stopwatch.GetTimestamp();
            // Anonymous pipes on Windows can be blocked in a synchronous read.
            // Terminate only this child, even when a cancellation races the last byte.
            using (deadline.Token.Register(() => Kill(child)))
                reply = await ExchangeAsync(child, bytes, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (reply is null || reply.Id != id || !Matches(reply.History, query))
                throw new InvalidDataException("Unexpected history reply.");
            if (Reads == 0) FirstExchangeMs = Stopwatch.GetElapsedTime(exchange).TotalMilliseconds;
            Reads++;
            return reply.History;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            Win32Exception or InvalidOperationException or JsonException or OperationCanceledException)
        {
            Reset();
            cancellationToken.ThrowIfCancellationRequested();
            Failures++;
            return null;
        }
        finally
        {
            if (worker is not null) RenewIdle();
            gate.Release();
        }
    }

    private bool Matches(ScopeHistory value, ScopeQuery query) =>
        value.Basis == query.Basis && value.DisplayMetadataEnabled == display && value.RecordCount >= 0 &&
        Bytes(value.Upload) && Bytes(value.Download) && Bytes(value.RecoveredUpload) && Bytes(value.RecoveredDownload) &&
        Bytes(value.PartialUpload) && Bytes(value.PartialDownload) && Bytes(value.UnbucketedUpload) && Bytes(value.UnbucketedDownload) &&
        value.Records.Count == Math.Clamp(value.RecordCount - (long)query.Page * query.PageSize, 0, query.PageSize) &&
        value.Records.All(row => row is not null) && value.Scopes.All(row => row is not null) &&
        value.Gaps.All(row => row is not null) && value.Series.All(row => row is not null) &&
        value.ComparisonNodes.All(row => row is not null);

    private static bool Bytes(string value) => value.Length is > 0 and <= 39 && value.All(char.IsAsciiDigit);

    private Process Start()
    {
        // Keep the checked file open without write/delete sharing through CreateProcess.
        var started = Stopwatch.GetTimestamp();
        using var file = File.Open(options.Executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(file)), options.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected history reader.");
        VerifyMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        started = Stopwatch.GetTimestamp();
        var child = Process.Start(new ProcessStartInfo(options.Executable)
        {
            WorkingDirectory = Path.GetDirectoryName(options.Executable)!,
            UseShellExecute = false, CreateNoWindow = true, ArgumentList = { database, "--server-v1" },
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        }) ?? throw new InvalidOperationException("History reader did not start.");
        LaunchMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Starts++;
        // Drain without retaining database paths, names or error text.
        _ = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
        return child;
    }

    private static async Task<Reply?> ExchangeAsync(Process child, byte[] request, CancellationToken token)
    {
        var input = child.StandardInput.BaseStream;
        var output = child.StandardOutput.BaseStream;
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, request.Length);
        await input.WriteAsync(header, token);
        await input.WriteAsync(request, token);
        await input.FlushAsync(token);
        await output.ReadExactlyAsync(header, token);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size is <= 0 or > 16 * 1024 * 1024) throw new InvalidDataException("Invalid history reply length.");
        var response = new byte[size];
        await output.ReadExactlyAsync(response, token);
        return JsonSerializer.Deserialize<Reply>(response, Wire);
    }

    private void RenewIdle()
    {
        lastUse = Stopwatch.GetTimestamp();
        idle ??= new Timer(state => _ = ReleaseIdleAsync());
        ArmIdle(options.Idle);
    }

    // Timer truncates fractions of a millisecond. Rounding up avoids rearming
    // for zero when the previous callback ran just before the deadline.
    private void ArmIdle(TimeSpan delay) =>
        idle!.Change((long)Math.Ceiling(delay.TotalMilliseconds), Timeout.Infinite);

    private async Task ReleaseIdleAsync()
    {
        // Never discard the only wake when callbacks overlap. A query may
        // have refreshed lastUse or disposed the worker while we waited.
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (worker is null) return;
            var remaining = options.Idle - Stopwatch.GetElapsedTime(lastUse);
            if (remaining > TimeSpan.Zero) ArmIdle(remaining);
            else Reset();
        }
        finally { gate.Release(); }
    }

    private static void Kill(Process child)
    {
        try { if (!child.HasExited) child.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    private void Reset()
    {
        if (worker is null) return;
        using var child = worker;
        worker = null;
        Kill(child);
        try { child.WaitForExit(2000); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            idle?.Dispose();
            Reset();
        }
        finally { gate.Release(); }
    }
}
