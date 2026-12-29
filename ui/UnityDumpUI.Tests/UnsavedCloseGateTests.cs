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
            () => { CloseCalls++; Close(); },
            ex => Reported = ex);

        /// <summary>True = the window closed.</summary>
        public bool Close()
        {
            if (AChildRefuses || _gate.OnClosing()) return false;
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
}
