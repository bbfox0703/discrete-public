// GamePickerViewModel.cs — VM for the "Choose a game" dialog.

using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.ViewModels;

public sealed partial class GamePickerViewModel : ObservableObject
{
    public GamePickerViewModel(IReadOnlyList<PipeTarget> targets)
    {
        Games = targets.Select(t => new GamePickerRow(t)).ToList();
        Selected = Games.FirstOrDefault();
    }

    public IReadOnlyList<GamePickerRow> Games { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private GamePickerRow? _selected;

    public bool HasSelection => Selected is not null;
}

public sealed class GamePickerRow
{
    public GamePickerRow(PipeTarget target)
    {
        Target = target;
        Pid    = target.Pid ?? 0;
    }

    public PipeTarget Target   { get; }
    public int        Pid      { get; }
    public string     PidLabel => Target.IsLegacy ? "—" : Pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public string     Game     => Target.IsLegacy ? "Legacy pipe (a game with an older DLL)" : Target.ExeName;
    public string     Title    => Target.IsLegacy
        ? "May also lead to one of the games in this list"
        : Target.WindowTitle ?? string.Empty;
}
