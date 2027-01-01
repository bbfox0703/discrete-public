// UnsavedCloseGateTests — when a close is refused, asked about and let through. No window here.

using System;
using System.Threading.Tasks;
using UnityDumpUI.Services;
using Xunit;

namespace UnityDumpUI.Tests;

public class UnsavedCloseGateTests
{
    private sealed class FakeWindow
    {
        public bool Unsaved = true;
        public bool AChildRefuses;
        public bool Capturing;
        public Exception? StopFails;
        public TaskCompletionSource Stopped = new();
        public int Stops;
        public Exception? AskFails;
        public TaskCompletionSource<bool> Answer = new();
        public int Asked, CloseCalls, Closed;
        public Exception? Reported;
        private readonly UnsavedCloseGate _gate;

        public FakeWindow() => _gate = new UnsavedCloseGate(
            () => Unsaved,
            () =>
            {
                Asked++;
                Answer = new TaskCompletionSource<bool>();
                return AskFails is null ? Answer.Task : Task.FromException<bool>(AskFails);
            },
            () => Capturing,
            () =>
            {
                Stops++;
                return StopFails is null ? Stopped.Task : throw StopFails;
            },
            () => { CloseCalls++; Close(); },
            ex => Reported = ex);

        /// <summary>True = the window closed.</summary>
        public bool Close(bool sessionEnds = false)
        {
            if (AChildRefuses || _gate.OnClosing(sessionEnds)) return false;
            Closed++;
            return true;
        }
    }

    private static Task Run(Func<FakeWindow, Task> body) => UiThread.Run(() => body(new FakeWindow()));

    [Fact]
    public Task NothingUnsaved_ClosesWithoutAQuestion() => Run(async window =>
    {
        window.Unsaved = false;
        Assert.True(window.Close());
        await Task.Yield();
        Assert.Equal(0, window.Asked);
    });

    [Fact]
    public Task Yes_ClosesOnce() => Run(async window =>
    {
        Assert.False(window.Close());
        Assert.Equal(0, window.Asked);   // the close message returns before the question is shown
        await UiThread.Until(() => window.Asked == 1, "the question is asked");

        window.Answer.SetResult(true);
        Assert.Equal(0, window.CloseCalls);   // not from inside the dialog's own Closed event
        await UiThread.Until(() => window.CloseCalls == 1, "the window is closed");
        Assert.Equal(1, window.Closed);
        Assert.Equal(1, window.Asked);
    });

    [Fact]
    public Task No_KeepsItOpen_AndTheNextCloseAsksAgain() => Run(async window =>
    {
        Assert.False(window.Close());
        await UiThread.Until(() => window.Asked == 1, "the question is asked");
        Assert.False(window.Close());   // still open: one question at a time
        window.Answer.SetResult(false);

        await UiThread.Until(() => { window.Close(); return window.Asked == 2; }, "it is asked again");
        Assert.Equal(0, window.Closed);
        Assert.Equal(0, window.CloseCalls);
    });

    [Fact]
    public Task AYesThatAnotherWindowStopped_IsNotRemembered() => Run(async window =>
    {
        Assert.False(window.Close());
        await UiThread.Until(() => window.Asked == 1, "the question is asked");
        window.AChildRefuses = true;
        window.Answer.SetResult(true);
        await UiThread.Until(() => window.CloseCalls == 1, "the close is tried");
        Assert.Equal(0, window.Closed);

        window.AChildRefuses = false;
        Assert.False(window.Close());
        await UiThread.Until(() => window.Asked == 2, "it is asked again");
    });

    [Fact]
    public Task AQuestionThatCannotBeShown_LetsOneCloseThrough() => Run(async window =>
    {
        window.AskFails = new InvalidOperationException("no owner");
        Assert.False(window.Close());
        await UiThread.Until(() => window.Reported is not null, "it is reported");
        Assert.Same(window.AskFails, window.Reported);
        Assert.Equal(0, window.CloseCalls);

        Assert.True(window.Close());
        window.AskFails = null;
        Assert.False(window.Close());
        await UiThread.Until(() => window.Asked == 2, "the one after it asks again");
    });

    // ─── A capture that runs ───────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ACapture_IsStoppedBeforeTheWindowCloses(bool unsaved) => Run(async window =>
    {
        window.Unsaved = unsaved;
        window.Capturing = true;
        Assert.False(window.Close());
        if (unsaved)
        {
            await UiThread.Until(() => window.Asked == 1, "the question is asked");
            Assert.Equal(0, window.Stops);
            window.Answer.SetResult(true);
        }
        await UiThread.Until(() => window.Stops == 1, "the capture is stopped");
        Assert.False(window.Close());   // an impatient second click
        Assert.Equal(0, window.CloseCalls);

        window.Stopped.SetResult();
        await UiThread.Until(() => window.CloseCalls == 1, "the window is closed");
        Assert.Equal((1, 1, unsaved ? 1 : 0), (window.Closed, window.Stops, window.Asked));
    });

    [Fact]
    public Task No_LetsTheCaptureGoOn() => Run(async window =>
    {
        window.Capturing = true;
        Assert.False(window.Close());
        await UiThread.Until(() => window.Asked == 1, "the question is asked");
        window.Answer.SetResult(false);
        await UiThread.Until(() => { window.Close(); return window.Asked == 2; }, "it is asked again");
        Assert.Equal((0, 0), (window.Stops, window.CloseCalls));
    });

    [Fact]
    public Task ACaptureThatFinishesBeforeTheStop_IsAskedAbout() => Run(async window =>
    {
        window.Unsaved = false;
        window.Capturing = true;
        Assert.False(window.Close());
        window.Capturing = false;
        window.Unsaved = true;
        await UiThread.Until(() => window.Asked == 1, "the question is asked");
        Assert.Equal((0, 0), (window.Stops, window.CloseCalls));
    });

    [Fact]
    public Task AStopThatFails_DoesNotKeepTheWindowOpen() => Run(async window =>
    {
        window.Unsaved = false;
        window.Capturing = true;
        window.StopFails = new InvalidOperationException("no");
        Assert.False(window.Close());
        await UiThread.Until(() => window.Closed == 1, "the window is closed");
        Assert.Null(window.Reported);
    });

    [Fact]
    public Task AfterAQuestionThatCannotBeShown_TheCaptureIsStillStopped() => Run(async window =>
    {
        window.Capturing = true;
        window.AskFails = new InvalidOperationException("no owner");
        Assert.False(window.Close());
        await UiThread.Until(() => window.Reported is not null, "it is reported");
        Assert.False(window.Close());
        window.Stopped.SetResult();
        await UiThread.Until(() => window.Closed == 1, "the window is closed");
        Assert.Equal((1, 1), (window.Stops, window.Asked));
    });

    [Fact]
    public Task SignOut_IsNotStoppedByACapture() => Run(async window =>
    {
        window.Unsaved = false;
        window.Capturing = true;
        Assert.True(window.Close(sessionEnds: true));
        Assert.Equal(1, window.Stops);
        await Task.Yield();
        Assert.Equal(0, window.Asked);
    });

    [Fact]
    public Task SignOut_WaitsForTheAnswer_AndForNothingAfterIt() => Run(async window =>
    {
        window.Capturing = true;
        Assert.False(window.Close(sessionEnds: true));
        await UiThread.Until(() => window.Asked == 1, "the question is asked");
        Assert.False(window.Close(sessionEnds: true));
        window.Answer.SetResult(true);
        await UiThread.Until(() => window.Stops == 1, "the capture is stopped");
        Assert.True(window.Close(sessionEnds: true));
        Assert.Equal(1, window.Asked);
    });
}
