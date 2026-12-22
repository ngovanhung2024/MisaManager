using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MisaManager.Core;

namespace MisaManager.Automation;

// COM objects are owned, used and released on one bounded MTA queue.
public sealed class NativeDispatcher : IDisposable
{
    // Table reads have their own settle window (up to 60 s); don't abort one native pass before it expires.
    private static readonly TimeSpan ReadCallTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InputCallTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan OwnerRecoveryTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan OwnerPollInterval = TimeSpan.FromMilliseconds(50);
    private readonly BlockingCollection<Action> queue = new(32);
    private readonly Thread thread;
    private readonly object startGate = new();
    private readonly List<IDisposable> resources = [];
    private int unavailable;
    private int stopping;
    private long operations;
    private long completed;
    private long totalMilliseconds;
    private long lastMilliseconds;
    private readonly ConcurrentQueue<long> samples = new();

    public NativeDispatcher()
    {
        thread = new Thread(() =>
        {
            try { foreach (var action in queue.GetConsumingEnumerable()) action(); }
            finally
            {
                foreach (var resource in resources.AsEnumerable().Reverse())
                {
                    try { resource.Dispose(); }
                    catch (Exception error) { System.Diagnostics.Trace.TraceError("Native disposal: {0}", error); }
                }
            }
        }) { IsBackground = true, Name = "MisaManager UIA3" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public async Task<T> RunAsync<T>(Func<T> action, CancellationToken token = default, bool maySendInput = false)
    {
        token.ThrowIfCancellationRequested();
        await WaitForAvailabilityAsync(token);
        if (Volatile.Read(ref stopping) != 0)
            throw new AutomationException("NATIVE_OWNER_UNAVAILABLE", "MISA chưa trả lời thao tác trước đó; chờ MISA hết bận rồi thử lại.");
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var finished = false;
        var abandoned = false;
        // The owner thread runs one call at a time, so once an abandoned in-flight call returns
        // nothing else touches UIA concurrently: lift the block instead of requiring an app restart.
        // Workflow state still records that input may have been sent, so nothing is replayed blindly.
        void Finish()
        {
            lock (startGate)
            {
                finished = true;
                if (abandoned && Volatile.Read(ref started) != 0) Interlocked.Exchange(ref unavailable, 0);
            }
        }
        try
        {
            if (!queue.TryAdd(() =>
            {
                try
                {
                    lock (startGate)
                    {
                        if (abandoned) throw new OperationCanceledException("Native call expired before it started.");
                        token.ThrowIfCancellationRequested();
                        if (Volatile.Read(ref unavailable) != 0) throw new AutomationException("NATIVE_OWNER_UNAVAILABLE", "Native provider đã bị dừng.");
                        Interlocked.Exchange(ref started, 1);
                    }
                    var result = action();
                    Finish();
                    completion.TrySetResult(result);
                }
                catch (OperationCanceledException)
                {
                    Finish();
                    completion.TrySetCanceled(token);
                }
                catch (Exception error)
                {
                    Finish();
                    completion.TrySetException(error);
                }
            })) throw queue.IsAddingCompleted ? new InvalidOperationException("Native queue is stopping.")
                : new AutomationException("NATIVE_BUSY", "Hàng đợi thao tác MISA đang đầy; thử lại sau.");
        }
        catch (InvalidOperationException) when (queue.IsAddingCompleted)
        { throw new AutomationException("NATIVE_OWNER_UNAVAILABLE", "Native owner đang đóng."); }
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Increment(ref operations);
        try
        {
            // Native calls normally finish in under a second. Bound a stalled
            // provider quickly; an in-flight input remains uncertain and is never replayed.
            var value = await completion.Task.WaitAsync(maySendInput ? InputCallTimeout : ReadCallTimeout, token);
            var elapsed = ElapsedMilliseconds(startedAt);
            Interlocked.Increment(ref completed);
            Interlocked.Exchange(ref lastMilliseconds, elapsed);
            Interlocked.Add(ref totalMilliseconds, elapsed);
            samples.Enqueue(elapsed);
            while (samples.Count > 512 && samples.TryDequeue(out _)) { }
            return value;
        }
        catch (COMException error) when (!maySendInput && completion.Task.IsFaulted
            && error.HResult == unchecked((int)0x80040201) && !token.IsCancellationRequested)
        {
            // UIA elements can disappear while a saved voucher closes. Re-read
            // the scope; do not reinterpret this as absence or replay its action.
            throw new AutomationException("NATIVE_ELEMENT_UNAVAILABLE",
                "Native element disappeared during readback; fresh readback is required." + Where(error), false, error);
        }
        catch (Exception error) when (error is OperationCanceledException || IsProviderTimeout(error))
        {
            // A completed read timeout is safe to observe again; a write or still-running
            // provider call must retain the interruption/uncertainty path below.
            if (!maySendInput && IsProviderTimeout(error) && completion.Task.IsFaulted
                && !token.IsCancellationRequested)
                throw new AutomationException("NATIVE_READ_TIMEOUT", "Native read timed out after the provider returned; fresh readback is required.", false, error);
            // Only an in-flight native call can outlive its caller. Queued/finished work is safe to cancel.
            lock (startGate)
            {
                abandoned = true;
                if (started != 0 && !finished) Interlocked.Exchange(ref unavailable, 1);
            }
            _ = completion.Task.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new AutomationException("NATIVE_CALL_INTERRUPTED", "Native call bị gián đoạn; không chạy lại input trước khi đọc và xử lý trạng thái.",
                maySendInput && Volatile.Read(ref started) != 0, error);
        }
    }

    private async Task WaitForAvailabilityAsync(CancellationToken token)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (Volatile.Read(ref unavailable) != 0)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref stopping) != 0 || ElapsedMilliseconds(started) >= OwnerRecoveryTimeout.TotalMilliseconds)
                throw new AutomationException("NATIVE_OWNER_UNAVAILABLE", "MISA vẫn chưa trả lời thao tác trước đó; kiểm tra MISA rồi thử lại.");
            await Task.Delay(OwnerPollInterval, token);
        }
    }

    private static bool IsProviderTimeout(Exception error)
        => error is TimeoutException
            or COMException { HResult: unchecked((int)0x80131505) or unchecked((int)0x800705B4) }
            or System.ComponentModel.Win32Exception { NativeErrorCode: 1460 or unchecked((int)0x800705B4) };

    // First MisaManager frame of a provider failure, e.g. " [NativeTableTraversal.cs:372 TryCustomDataRowCount]".
    internal static string Where(Exception error)
    {
        var frames = new System.Diagnostics.StackTrace(error, fNeedFileInfo: true).GetFrames();
        var frame = frames.FirstOrDefault(item => item.GetMethod()?.DeclaringType?.Namespace?.StartsWith("MisaManager", StringComparison.Ordinal) == true);
        if (frame?.GetMethod() is not { } method) return "";
        var name = method.Name.StartsWith('<') && method.Name.IndexOf('>') is > 1 and var end ? method.Name[1..end] : method.Name;
        var file = frame.GetFileName() is { Length: > 0 } path ? $"{Path.GetFileName(path)}:{frame.GetFileLineNumber()} " : "";
        return $" [{file}{name}]";
    }

    public NativeDispatcherMetrics Metrics
    {
        get
        {
            var values = samples.ToArray();
            Array.Sort(values);
            return new(operations, completed, lastMilliseconds,
                completed == 0 ? 0 : (double)Interlocked.Read(ref totalMilliseconds) / completed,
                Percentile(values, .50), Percentile(values, .95), queue.Count, queue.BoundedCapacity,
                Volatile.Read(ref unavailable) != 0, Volatile.Read(ref stopping) != 0);
        }
    }

    private static long Percentile(long[] values, double percentile)
        => values.Length == 0 ? 0 : values[Math.Min(values.Length - 1, (int)Math.Ceiling(values.Length * percentile) - 1)];

    private static long ElapsedMilliseconds(long started)
        => (long)(1000d * (System.Diagnostics.Stopwatch.GetTimestamp() - started) / System.Diagnostics.Stopwatch.Frequency);

    public T Own<T>(Func<T> factory) where T : IDisposable
    {
        if (Thread.CurrentThread != thread) throw new InvalidOperationException("Native resource must be created on its owner thread.");
        var resource = factory();
        resources.Add(resource);
        return resource;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        queue.CompleteAdding();
        if (!thread.Join(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("Native owner did not stop; restart is required before further input.");
        queue.Dispose();
    }
}

public sealed record NativeDispatcherMetrics(long Operations, long Completed, long LastMilliseconds,
    double AverageMilliseconds, long P50Milliseconds, long P95Milliseconds, int QueueLength, int QueueCapacity,
    bool Unavailable, bool Stopping);
