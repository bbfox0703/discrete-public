// GamePipeConnectorTests.cs — which game Connect reaches: the pipe names it finds, what
// it asks the user, and that no process but the wanted one is ever accepted. The servers
// are real named pipes of this test process.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core;
using UnityDumpUI.Core.Platform;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Platform;
using UnityDumpUI.ViewModels;
using UnityDumpUI.Views;
using Xunit;

namespace UnityDumpUI.Tests;

public class GamePipeConnectorTests
{
    private static readonly int OwnPid = Environment.ProcessId;
    private static int _nextFakePid = 1_900_000_000;
    private static int FakePid() => Interlocked.Increment(ref _nextFakePid);

    // ---- names ----------------------------------------------------------------

    [Theory]
    [InlineData("DiscreteBfx_1234", 1234)]
    [InlineData("discretebfx_7", 7)]
    [InlineData("DiscreteBfx", 0)]
    [InlineData("DiscreteBfx_", 0)]
    [InlineData("DiscreteBfx_12x", 0)]
    [InlineData("DiscreteBfx_-12", 0)]
    [InlineData("DiscreteBfx_+12", 0)]
    [InlineData("DiscreteBfx_ 12", 0)]
    [InlineData("DiscreteBfx_0", 0)]
    [InlineData("DiscreteBfx_99999999999", 0)]
    [InlineData("DiscreteBfx_１２", 0)]
    [InlineData("XDiscreteBfx_12", 0)]
    [InlineData(null, 0)]
    public void PidIsReadFromExactlyAGamesPipeName(string? name, int pid)
    {
        Assert.Equal(pid != 0, PipeTargets.TryParsePid(name, out int got));
        Assert.Equal(pid, pid == 0 ? 0 : got);
    }

    [Fact]
    public void ScanFindsGamesAndTheLegacyName()
    {
        PipeScan scan = PipeTargets.Scan(new[] { "lsass", "DiscreteBfx_30", "AOBMaker", "DISCRETEBFX", "DiscreteBfx_4", "discretebfx_30" });
        Assert.Equal(new[] { 4, 30 }, scan.Pids);
        Assert.True(scan.LegacyPresent);
        Assert.True(PipeTargets.Scan(new[] { "DiscreteBfx2", "DiscreteServerTest_1" }).IsEmpty);
        Assert.Equal("DiscreteBfx_30", PipeTargets.NameFor(30));
    }

    [Fact]
    public async Task TheListingShowsAPipeWithoutOpeningIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = $"DiscreteUITest_{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(
            name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task connected = server.WaitForConnectionAsync(ct);
        var discovery = new WindowsGamePipeDiscovery();
        Assert.Contains(name, discovery.ListPipeNames());
        Assert.Contains(name, discovery.ListPipeNames());
        Assert.False(connected.IsCompleted);
        Assert.False(server.IsConnected);
        await server.DisposeAsync();
        Assert.DoesNotContain(name, discovery.ListPipeNames());
    }

    /// <summary>A game that is left out is not offered, and with one other game Connect would go there unasked.</summary>
    [Fact]
    public async Task TheListingHasEveryPipe_WhileOthersClose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var discovery = new WindowsGamePipeDiscovery();
        int asked = 0, missed = 0;
        for (int round = 0; round < 40; ++round)
        {
            // They come before this test's pipe in the system's list.
            var others = Enumerable.Range(0, 60).Select(_ => new NamedPipeServerStream(
                $"DiscreteUITest_{Guid.NewGuid():N}", PipeDirection.InOut, 1)).ToList();
            string name = $"DiscreteUITest_{Guid.NewGuid():N}";
            await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1);
            Task closing = Task.Run(() => { foreach (var other in others) { other.Dispose(); Thread.SpinWait(3000); } }, ct);
            do
            {
                ++asked;
                if (!discovery.ListPipeNames().Contains(name)) ++missed;
            }
            while (!closing.IsCompleted);
            await closing;
        }
        Assert.True(missed == 0, $"missed {missed} of {asked}");
    }

    [Fact]
    public void AProcessIsDescribed_AndAMissingOneIsNot()
    {
        var discovery = new WindowsGamePipeDiscovery();
        Assert.EndsWith(".exe", discovery.Describe(OwnPid)!.ExeName, StringComparison.OrdinalIgnoreCase);
        Assert.Null(discovery.Describe(FakePid()));
    }

    // ---- choosing -------------------------------------------------------------

    [Fact]
    public async Task OneGame_IsTaken_WithOrWithoutTheLegacyName()
    {
        foreach (bool legacy in new[] { false, true })
        {
            var found = new FakeDiscovery { Games = { [10] = "A.exe" }, Legacy = legacy };
            PipeTarget? target = await Connector(found).FindTargetAsync(false, NoPick, TestContext.Current.CancellationToken);
            Assert.Equal(10, target!.Pid);
            Assert.Equal("DiscreteBfx_10", target.PipeName);
        }
    }

    [Fact]
    public async Task LegacyPipeAlone_IsTaken()
    {
        var found = new FakeDiscovery { Legacy = true };
        PipeTarget? target = await Connector(found).FindTargetAsync(false, NoPick, TestContext.Current.CancellationToken);
        Assert.True(target!.IsLegacy);
        Assert.Equal(Constants.LegacyPipeName, target.PipeName);
    }

    [Fact]
    public async Task ADllThatStarts_IsNotTakenForAnOldOne()
    {
        // The legacy name is up a moment before the game's own.
        var found = new FakeDiscovery { Legacy = true };
        found.OnList = n => { if (n == 2) found.Games[10] = "A.exe"; };
        PipeTarget? target = await Connector(found).FindTargetAsync(false, NoPick, TestContext.Current.CancellationToken);
        Assert.Equal(10, target!.Pid);
    }

    [Fact]
    public async Task SeveralGames_AreAskedAbout_AndCancelIsCancel()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var found = new FakeDiscovery { Games = { [20] = "B.exe", [10] = "A.exe" }, Legacy = true };
        IReadOnlyList<PipeTarget>? shown = null;
        PipeTarget? target = await Connector(found).FindTargetAsync(false,
            rows => { shown = rows; return Task.FromResult<PipeTarget?>(rows[1]); }, ct);
        Assert.Equal(20, target!.Pid);
        Assert.Equal(new int?[] { 10, 20, null }, shown!.Select(t => t.Pid));
        Assert.Null(await Connector(found).FindTargetAsync(false, _ => Task.FromResult<PipeTarget?>(null), ct));
        Assert.Null(await Connector(found).FindTargetAsync(false, null, ct));

        var rowsVm = new GamePickerViewModel(shown!);
        Assert.Equal(new[] { "10", "20", "—" }, rowsVm.Games.Select(g => g.PidLabel));
        Assert.Contains("older DLL", rowsVm.Games[2].Game, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheListCanBeAskedForWithOneGame()
    {
        var found = new FakeDiscovery { Games = { [10] = "A.exe" } };
        int asked = 0;
        PipeTarget? target = await Connector(found).FindTargetAsync(true,
            rows => { asked = rows.Count; return Task.FromResult<PipeTarget?>(rows[0]); }, TestContext.Current.CancellationToken);
        Assert.Equal(1, asked);
        Assert.Equal(10, target!.Pid);
    }

    [Fact]
    public async Task APipeOfAProcessThatIsGone_IsNotOffered()
    {
        var found = new FakeDiscovery { Games = { [10] = "A.exe" }, Dead = { 9 } };
        PipeTarget? target = await Connector(found).FindTargetAsync(false, NoPick, TestContext.Current.CancellationToken);
        Assert.Equal(10, target!.Pid);
    }

    [Fact]
    public async Task NoGame_IsSaid_AfterWaitingForOne()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var ex = await Assert.ThrowsAsync<PipeConnectException>(
            () => Connector(new FakeDiscovery()).FindTargetAsync(false, NoPick, ct));
        Assert.Contains("No game has a Discrete DLL", ex.Message, StringComparison.Ordinal);

        var late = new FakeDiscovery();
        late.OnList = n => { if (n == 2) late.Games[10] = "A.exe"; };
        Assert.Equal(10, (await Connector(late).FindTargetAsync(false, NoPick, ct))!.Pid);
    }

    [Fact]
    public async Task AListingThatFails_IsSaid()
    {
        var broken = new FakeDiscovery { OnList = _ => throw new IOException("no listing") };
        var ex = await Assert.ThrowsAsync<PipeConnectException>(
            () => Connector(broken).FindTargetAsync(false, NoPick, TestContext.Current.CancellationToken));
        Assert.Contains("no listing", ex.Message, StringComparison.Ordinal);
    }

    // ---- connecting -----------------------------------------------------------

    [Fact]
    public async Task AGamesOwnPipe_IsConnected_OnBothConnections()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var game = new FakeGame(PipeTargets.NameFor(OwnPid), (uint)OwnPid);
        await using var rig = new Rig(new FakeDiscovery { Games = { [OwnPid] = "Own.exe" } });
        HandshakeResult hs = await rig.Connector.ConnectAsync(PipeTarget.ForProcess(OwnPid, "Own.exe"), null, ct);
        Assert.Equal(1600u, (uint)hs.Build);
        Assert.True(rig.Backend.IsConnected);
        Assert.Equal(PipeTargets.NameFor(OwnPid), rig.Backend.PipeName);
        Assert.Equal($"Own.exe (PID {OwnPid})", rig.Connector.ConnectedGame);
        Assert.Equal((uint)OwnPid, rig.Backend.ServerProcessId(out bool split));
        Assert.False(split);
        Assert.Equal(2, game.Connections);
        await rig.Backend.DisconnectAsync();
        Assert.False(rig.Backend.IsConnected);
    }

    [Fact]
    public async Task AnotherProcessOnTheGamesName_IsRefused()
    {
        // Served by this process under the name of one that is not it.
        int pid = FakePid();
        await using var game = new FakeGame(PipeTargets.NameFor(pid), (uint)pid);
        await using var rig = new Rig(new FakeDiscovery { Games = { [pid] = "Game.exe" } });
        var ex = await Assert.ThrowsAsync<PipeConnectException>(
            () => rig.Connector.ConnectAsync(PipeTarget.ForProcess(pid, "Game.exe"), null, TestContext.Current.CancellationToken));
        Assert.Contains("not by the game", ex.Message, StringComparison.Ordinal);
        Assert.False(rig.Backend.IsConnected);
        Assert.Null(rig.Connector.ConnectedGame);
    }

    [Fact]
    public async Task AHandshakeThatNamesAnotherProcess_IsRefused()
    {
        await using var game = new FakeGame(PipeTargets.NameFor(OwnPid), 4242);
        await using var rig = new Rig(new FakeDiscovery { Games = { [OwnPid] = "Own.exe" } });
        await Assert.ThrowsAsync<PipeConnectException>(
            () => rig.Connector.ConnectAsync(PipeTarget.ForProcess(OwnPid, "Own.exe"), null, TestContext.Current.CancellationToken));
        Assert.False(rig.Backend.IsConnected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // a DLL that does not send its pid
    public async Task AnOldDll_IsReachedOverTheLegacyName_WhenItIsTheWantedGame(bool sendsPid)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string legacy = LegacyName();
        await using var game = new FakeGame(legacy, sendsPid ? (uint)OwnPid : null);
        await using var rig = new Rig(new FakeDiscovery { Games = { [OwnPid] = "Own.exe" }, HideGames = true, Legacy = true }, legacy);
        HandshakeResult hs = await rig.Connector.ConnectAsync(PipeTarget.ForProcess(OwnPid, "Own.exe"), null, ct);
        Assert.Equal(1600u, (uint)hs.Build);
        Assert.Equal($"Own.exe (PID {OwnPid}) on the legacy pipe", rig.Connector.ConnectedGame);

        // Picked as such, it says whose it is.
        await rig.Backend.DisconnectAsync();
        await rig.Connector.ConnectAsync(PipeTarget.Legacy, null, ct);
        Assert.Equal($"Own.exe (PID {OwnPid}) on the legacy pipe", rig.Connector.ConnectedGame);
    }

    [Fact]
    public async Task TheLegacyNameOfAnotherGame_IsRefused()
    {
        string legacy = LegacyName();
        int pid = FakePid();
        await using var other = new FakeGame(legacy, (uint)OwnPid);
        await using var rig = new Rig(new FakeDiscovery { Games = { [pid] = "Game.exe" }, HideGames = true, Legacy = true }, legacy);
        var ex = await Assert.ThrowsAsync<PipeConnectException>(
            () => rig.Connector.ConnectAsync(PipeTarget.ForProcess(pid, "Game.exe"), null, TestContext.Current.CancellationToken));
        Assert.Contains("no pipe of its own", ex.Message, StringComparison.Ordinal);
        Assert.False(rig.Backend.IsConnected);
    }

    [Fact]
    public async Task AGameWithoutAPipe_IsExplained()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int pid = FakePid();
        async Task<string> Why(FakeDiscovery found)
        {
            await using var rig = new Rig(found);
            return (await Assert.ThrowsAsync<PipeConnectException>(
                () => rig.Connector.ConnectAsync(PipeTarget.ForProcess(pid, "Game.exe"), null, ct))).Message;
        }
        Assert.Contains("has no Discrete pipe", await Why(new FakeDiscovery { Games = { [pid] = "Game.exe" }, HideGames = true }), StringComparison.Ordinal);
        Assert.Contains("no longer running", await Why(new FakeDiscovery()), StringComparison.Ordinal);
        Assert.Contains("is in use", await Why(new FakeDiscovery { Games = { [pid] = "Game.exe" } }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABrokenConnection_IsTriedAgain()
    {
        await using var game = new FakeGame(PipeTargets.NameFor(OwnPid), (uint)OwnPid) { HangUps = 2 };
        await using var rig = new Rig(new FakeDiscovery { Games = { [OwnPid] = "Own.exe" } });
        var failed = new List<int>();
        await rig.Connector.ConnectAsync(PipeTarget.ForProcess(OwnPid, "Own.exe"),
            (attempt, _) => failed.Add(attempt), TestContext.Current.CancellationToken);
        Assert.NotEmpty(failed);
        Assert.True(rig.Backend.IsConnected);
    }

    [Fact]
    public async Task AGameThatNeverAnswers_IsGivenUp()
    {
        await using var game = new FakeGame(PipeTargets.NameFor(OwnPid), (uint)OwnPid) { Mute = true };
        await using var rig = new Rig(new FakeDiscovery { Games = { [OwnPid] = "Own.exe" } });
        var ex = await Assert.ThrowsAsync<PipeConnectException>(
            () => rig.Connector.ConnectAsync(PipeTarget.ForProcess(OwnPid, "Own.exe"), null, TestContext.Current.CancellationToken));
        Assert.Contains("does not answer", ex.Message, StringComparison.Ordinal);
        Assert.False(rig.Backend.IsConnected);
    }

    [Fact]
    public async Task AConnectionThatIsNeverServed_IsNotCalledConnected()
    {
        // The handshake goes over the first connection; the second one is only open.
        await using var game = new FakeGame(PipeTargets.NameFor(OwnPid), (uint)OwnPid) { MuteFrom = 2 };
        await using var rig = new Rig(new FakeDiscovery { Games = { [OwnPid] = "Own.exe" } });
        var ex = await Assert.ThrowsAsync<PipeConnectException>(
            () => rig.Connector.ConnectAsync(PipeTarget.ForProcess(OwnPid, "Own.exe"), null, TestContext.Current.CancellationToken));
        Assert.Contains("does not answer", ex.Message, StringComparison.Ordinal);
        Assert.False(rig.Backend.IsConnected);
        Assert.Null(rig.Connector.ConnectedGame);
    }

    [Fact]
    public async Task CancelOnAConnectionOfItsOwn_DoesNotWaitForEver()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string name = LegacyName();
        await using var game = new FakeGame(name, (uint)OwnPid) { Mute = true };
        await using var client = new PipeClient(name);
        var backend = new BackendAdapter(client) { CancelReadTimeout = TimeSpan.FromMilliseconds(300) };
        await backend.CancelScanAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(1, game.Connections);
    }

    [Fact]
    public void AmongSeveralGames_NoneIsPreselected()
    {
        var one = new GamePickerViewModel(new[] { PipeTarget.ForProcess(1, "A.exe") });
        Assert.Equal(1, one.Selected?.Pid);
        var two = new GamePickerViewModel(new[] { PipeTarget.ForProcess(1, "A.exe"), PipeTarget.ForProcess(2, "B.exe") });
        Assert.False(two.HasSelection);
    }

    [Fact]
    public void ADoubleClickCountsOnlyOnARow()
    {
        var row = new GamePickerRow(PipeTarget.ForProcess(1, "A.exe"));
        Assert.Same(row, DataGridHit.Row<GamePickerRow>(new Avalonia.Controls.DataGridRow { DataContext = row }));
        // A header, the empty area: controls that know the row only as data.
        Assert.Null(DataGridHit.Row<GamePickerRow>(new Avalonia.Controls.Border { DataContext = row }));
        Assert.Null(DataGridHit.Row<GamePickerRow>(new Avalonia.Controls.DataGridRow { DataContext = "something else" }));
        Assert.Null(DataGridHit.Row<GamePickerRow>(null));
    }

    [Fact]
    public void TheConnectCommands_FollowTheConnection()
    {
        // Without the constructor, which probes pipes and starts a log.
        var vm = (MainWindowViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel));
        var commands = new Dictionary<string, System.Windows.Input.ICommand>
        {
            ["connect"] = vm.ConnectCommand, ["choose"] = vm.ChooseGameCommand, ["inject"] = vm.InjectAndConnectCommand,
        };
        // A button reads CanExecute only when it is told to.
        var shown = commands.ToDictionary(c => c.Key, c => c.Value.CanExecute(null));
        foreach ((string key, System.Windows.Input.ICommand command) in commands)
            command.CanExecuteChanged += (_, _) => shown[key] = command.CanExecute(null);
        void Expect(bool enabled, string when)
        {
            foreach (string key in commands.Keys) Assert.True(shown[key] == enabled, $"{key} {when}");
        }
        Expect(true, "at the start");
        for (int round = 0; round < 2; ++round)
        {
            vm.IsBusy = true;
            Expect(false, "while connecting");
            vm.IsConnected = true;
            vm.IsBusy = false;
            Expect(false, "while connected");
            vm.IsConnected = false;
            Expect(true, "after a disconnect");
        }
        vm.IsBusy = true;
        vm.ConnectionStatus = "Error";
        vm.IsBusy = false;
        Expect(true, "after a failed connect");
    }

    // ---- fakes ----------------------------------------------------------------

    private static string LegacyName() => $"DiscreteUITest_legacy_{Guid.NewGuid():N}";

    private static Task<PipeTarget?> NoPick(IReadOnlyList<PipeTarget> _) =>
        throw new InvalidOperationException("the user must not be asked");

    private static GamePipeConnector Connector(FakeDiscovery found) =>
        new(new BackendAdapter(new PipeClient()), found, _ => { }) { FindTimeout = TimeSpan.FromMilliseconds(700) };

    private sealed class Rig : IAsyncDisposable
    {
        private readonly PipeClient _light = new("DiscreteUITest_unset");
        private readonly PipeClient _heavy = new("DiscreteUITest_unset");

        public Rig(FakeDiscovery found, string? legacyName = null)
        {
            Backend = new BackendAdapter(_light, _heavy);
            Connector = new GamePipeConnector(Backend, found, _ => { })
            {
                ConnectTimeoutMs = 300,
                HandshakeTimeout = TimeSpan.FromMilliseconds(500),
                RetryDelay       = TimeSpan.FromMilliseconds(50),
                MaxAttempts      = 6,
                LegacyPipeName   = legacyName ?? LegacyName(),
            };
        }

        public BackendAdapter Backend { get; }
        public GamePipeConnector Connector { get; }

        public async ValueTask DisposeAsync()
        {
            await _light.DisposeAsync();
            await _heavy.DisposeAsync();
        }
    }

    private sealed class FakeDiscovery : IGamePipeDiscovery
    {
        private int _lists;
        public SortedDictionary<int, string> Games { get; } = new();
        public List<int> Dead { get; } = new();
        public bool Legacy { get; init; }
        /// <summary>The games run, but serve no pipe of their own.</summary>
        public bool HideGames { get; init; }
        public Action<int>? OnList { get; set; }

        public IReadOnlyList<string> ListPipeNames()
        {
            OnList?.Invoke(++_lists);
            var names = new List<string> { "something.else" };
            if (!HideGames) names.AddRange(Games.Keys.Concat(Dead).Select(PipeTargets.NameFor));
            if (Legacy) names.Add(Constants.LegacyPipeName);
            return names;
        }

        public GameProcessInfo? Describe(int pid) =>
            Games.TryGetValue(pid, out string? exe) ? new GameProcessInfo(exe, null) : null;
    }

    /// <summary>Answers every request on every connection with a handshake.</summary>
    private sealed class FakeGame : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly string _pipeName;
        private readonly string _result;
        private readonly Task _accepting;
        private readonly List<Task> _clients = new();
        private int _connections;

        public FakeGame(string pipeName, uint? pid)
        {
            _pipeName = pipeName;
            _result = "{\"engine\":\"Unity\",\"backend\":\"IL2CPP\",\"build\":1600,\"protocol\":1,\"game_module\":\"GameAssembly.dll\"" +
                      (pid is { } p ? $",\"pid\":{p},\"legacy_pipe\":true" : "") + "}";
            _accepting = AcceptAsync();
        }

        public int Connections => Volatile.Read(ref _connections);
        /// <summary>Connections to drop before any is served.</summary>
        public int HangUps { get; set; }
        public bool Mute { get; init; }
        /// <summary>The first connection that gets no answers.</summary>
        public int MuteFrom { get; init; } = int.MaxValue;

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    try { await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false); }
                    catch { await server.DisposeAsync().ConfigureAwait(false); throw; }
                    int number = Interlocked.Increment(ref _connections);
                    if (HangUps > 0)
                    {
                        HangUps--;
                        await server.DisposeAsync().ConfigureAwait(false);
                        continue;
                    }
                    lock (_clients) _clients.Add(ServeAsync(server, Mute || number >= MuteFrom));
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task ServeAsync(NamedPipeServerStream server, bool mute)
        {
            await using (server)
            {
                try
                {
                    using var reader = new StreamReader(server, Encoding.UTF8, false, 4096, leaveOpen: true);
                    while (await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false) is { } line)
                    {
                        if (mute) continue;
                        byte[] answer = Encoding.UTF8.GetBytes(TeleportFakePipe.WrapEnvelope(line, _result) + "\n");
                        await server.WriteAsync(answer, _stop.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _accepting;
            Task[] clients;
            lock (_clients) clients = _clients.ToArray();
            await Task.WhenAll(clients);
            _stop.Dispose();
        }
    }
}
