// CePushGuard.cs — is Cheat Engine on the game this window talks about?
//
// A script or a record pushed into CE acts on whatever process CE has open. One
// question to the plugin before the push tells. A wrong answer holds the push and
// offers "Push anyway"; no answer lets it through, because a check that cannot tell
// must not stand in the way.
//
// A held push is made of the game it was held for (addresses, names, scripts), so it
// does not outlive it: the end of the connection, or another process at the other end,
// drops it.

using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.ViewModels;

public sealed partial class CePushGuard : ObservableObject
{
    internal const string DroppedText =
        "The push that was waiting here is gone: the game it was made for is no longer connected.";
    internal const string GameChangedText =
        "Not sent: the connected game changed while Cheat Engine was asked what it has open. Try again.";

    /// <summary>For the status line of a push that is held.</summary>
    public const string HeldText = "Not sent yet: Cheat Engine is not on this game. See the warning.";

    private readonly Func<IAobMakerBridge?> _bridge;
    private readonly Func<uint?>            _gamePid;
    private readonly Func<uint, string?>    _processName;
    private readonly Func<int>              _connection;

    private Func<Task>? _held;
    private Func<bool>? _heldIsBusy;
    private (uint? Game, int Connection) _heldFor;

    /// <param name="bridge">The plugin; null = none.</param>
    /// <param name="gamePid">The connected game's process id; null = not known.</param>
    /// <param name="processName">How this machine calls a process; null = it has ended.</param>
    /// <param name="connection">Another value = another connection to a game.</param>
    public CePushGuard(Func<IAobMakerBridge?> bridge, Func<uint?> gamePid, Func<uint, string?>? processName = null,
                       Func<int>? connection = null)
    {
        _bridge      = bridge;
        _gamePid     = gamePid;
        _processName = processName ?? LocalProcessName;
        _connection  = connection ?? (() => 0);
    }

    /// <summary>A guard for the game <paramref name="backend"/> is connected to. It may
    /// live shorter than the adapter: the adapter does not keep it alive.</summary>
    public CePushGuard(Func<IAobMakerBridge?> bridge, BackendAdapter? backend)
        : this(bridge, () => backend?.ConnectedGamePid, connection: () => backend?.ConnectionId ?? 0)
    {
        if (backend is null) return;
        var weak = new WeakReference<CePushGuard>(this);
        Action? changed = null;
        changed = () =>
        {
            if (weak.TryGetTarget(out CePushGuard? guard)) guard.OnConnectionChanged();
            else backend.ConnectionChanged -= changed;
        };
        backend.ConnectionChanged += changed;
    }

    private (uint? Game, int Connection) Now => (_gamePid(), _connection());

    // The connection changes on whichever thread ends it; the warning is bound to the view.
    private void OnConnectionChanged()
    {
        if (Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) DropStale();
        else Avalonia.Threading.Dispatcher.UIThread.Post(DropStale);
    }

    /// <summary>Drop the held push if the game it was held for is not the connected one.</summary>
    private void DropStale()
    {
        if (_held is null || Now == _heldFor) return;
        Dismiss();
        Warning = DroppedText;
    }

    /// <summary>The warning to show; null when there is none.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PushAnywayCommand))]
    private string? _warning;

    /// <summary>False when CE has no process open, or another one than the game; the
    /// push is then held for <see cref="PushAnywayCommand"/>.</summary>
    /// <param name="push">What to run on "Push anyway". It must not ask again.</param>
    /// <param name="isBusy">Whether the owner cannot take a push right now.</param>
    public async Task<bool> AllowsAsync(Func<Task> push, Func<bool>? isBusy = null, CancellationToken ct = default)
    {
        Dismiss();
        (uint? Game, int Connection) asked = Now;
        if (_bridge() is not { } bridge || asked.Game is not { } game) return true;
        string? warning = Describe(await bridge.GetAttachedProcessAsync(ct).ConfigureAwait(true), game, _processName);
        if (Now != asked)
        {
            Warning = GameChangedText;
            return false;
        }
        if (warning is null) return true;
        _held       = push;
        _heldIsBusy = isBusy;
        _heldFor    = asked;
        Warning     = warning;
        return false;
    }

    [RelayCommand(CanExecute = nameof(HasHeldPush))]
    private async Task PushAnywayAsync()
    {
        DropStale();
        if (_held is not { } push || _heldIsBusy?.Invoke() == true) return;
        Dismiss();
        await push().ConfigureAwait(true);
    }

    private bool HasHeldPush() => _held is not null;

    /// <summary>Drop the held push.</summary>
    [RelayCommand]
    private void Dismiss()
    {
        _held       = null;
        _heldIsBusy = null;
        Warning     = null;
    }

    /// <summary>The warning for what CE has open; null when that is the game, or not known.
    /// The process id decides; the names are for the reader.</summary>
    internal static string? Describe(CeAttachedProcess? attached, uint game, Func<uint, string?> processName)
    {
        if (attached is not { } ce || ce.ProcessId == game) return null;
        string ours = Named(processName(game), game);
        if (ce.ProcessId == 0)
            return $"Cheat Engine has no process open. Open {ours} in CE first; what is pushed now acts on nothing.";
        string theirs = processName(ce.ProcessId) is { } running
            ? Named(running, ce.ProcessId)
            : $"{Named(ce.ProcessName, ce.ProcessId)}, which has ended or cannot be read";
        return $"Cheat Engine has {theirs} open, not {ours}. "
             + "What is pushed now would act on that process: open the game in CE first.";
    }

    private static string Named(string? name, uint pid) =>
        string.IsNullOrEmpty(name) ? $"process {pid}" : $"{name} (process {pid})";

    private static string? LocalProcessName(uint pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(unchecked((int)pid));
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }
}
