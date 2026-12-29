// AobMakerUpdateHint.cs — "your AOBMaker is old", said once.

using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.ViewModels;

/// <summary>A hint per old part of AOBMaker and minimum version, shown until it is
/// dismissed and never again in a later session.</summary>
public sealed partial class AobMakerUpdateHint : ObservableObject
{
    private readonly Func<string?>  _shown;
    private readonly Action<string> _remember;

    private AobMakerPluginBuild _plugin;
    private AobMakerAppBuild    _app;
    private bool _pluginDone, _appDone, _ready;

    /// <param name="shown">The keys of the hints shown so far, space-separated.</param>
    /// <param name="remember">Stores a new value of it.</param>
    public AobMakerUpdateHint(Func<string?> shown, Action<string> remember)
    {
        _shown    = shown;
        _remember = remember;
    }

    /// <summary>The hint; null when there is none.</summary>
    [ObservableProperty] private string? _text;

    [RelayCommand]
    private void Dismiss() => Text = null;

    /// <summary>The stored keys are loaded; hints may be shown from here on.</summary>
    public void Start()
    {
        _ready = true;
        Update();
    }

    public void OnPluginBuild(AobMakerPluginBuild build)
    {
        _plugin = build;
        Update();
    }

    public void OnAppBuild(AobMakerAppBuild build)
    {
        _app = build;
        Update();
    }

    private void Update()
    {
        if (!_ready) return;
        var parts = new List<string>(2);
        if (!_pluginDone && _plugin is AobMakerPluginBuild.BeforeV20260813 or AobMakerPluginBuild.BeforeV20260930
            && (_pluginDone = true) && FirstTime("plugin"))
            parts.Add($"AOBMaker's CE plugin is older than {AobMakerResult.MinimumVersion}: it does not say whether CE "
                    + "enabled a pushed script, and it can put one into the wrong folder. Replace AOBMaker_CEPlugin.dll in "
                    + "CE's plugins folder and restart CE.");
        if (!_appDone && _app == AobMakerAppBuild.BeforeV20260930
            && (_appDone = true) && FirstTime("app"))
            parts.Add($"The AOBMaker app is older than {AobMakerResult.MinimumVersion}: \"Send to CE\" for CE XML needs that version "
                    + $"({AobMakerResult.DropDownVersion}, app and CE plugin, also keeps drop-down lists and the locks of string records).");
        if (parts.Count > 0) Text = string.Join("  ", Text is null ? parts : parts.Prepend(Text));
    }

    private bool FirstTime(string part)
    {
        string key = $"{part}:{AobMakerResult.MinimumVersion}";
        string shown = _shown() ?? string.Empty;
        if (shown.Split(' ').Contains(key)) return false;
        _remember(shown.Length == 0 ? key : $"{shown} {key}");
        return true;
    }
}
