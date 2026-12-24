// UiThread.cs — runs a test body on one thread with a message loop, as a view model
// runs in the app: what it does between two awaits is never interleaved with itself.

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Tests;

internal static class UiThread
{
    private sealed class Context : SynchronizationContext
    {
        public readonly BlockingCollection<(SendOrPostCallback, object?)> Queue = new();
        public override void Post(SendOrPostCallback d, object? state)
        {
            try { Queue.Add((d, state)); }
            catch (InvalidOperationException) { /* the test is over */ }
        }
        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();
    }

    public static Task Run(Func<Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var context = new Context();
            SynchronizationContext.SetSynchronizationContext(context);
            Task task;
            try { task = body(); }
            catch (Exception ex) { task = Task.FromException(ex); }
            task.ContinueWith(_ => context.Queue.CompleteAdding(), CancellationToken.None,
                              TaskContinuationOptions.None, TaskScheduler.Default);
            foreach (var (callback, state) in context.Queue.GetConsumingEnumerable()) callback(state);
            if (task.Exception is { } failed) done.SetException(failed.InnerExceptions);
            else if (task.IsCanceled) done.SetCanceled();
            else done.SetResult();
        }) { IsBackground = true, Name = "test UI thread" };
        thread.Start();
        return done.Task;
    }

    /// <summary>Let the loop run until <paramref name="condition"/> holds.</summary>
    public static async Task Until(Func<bool> condition, string what)
    {
        var limit = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (limit.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException($"Never happened: {what}");
            await Task.Delay(5).ConfigureAwait(true);
        }
    }
}
