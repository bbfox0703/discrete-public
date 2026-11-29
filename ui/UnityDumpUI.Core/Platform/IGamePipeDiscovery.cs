using System.Collections.Generic;

namespace UnityDumpUI.Core.Platform;

/// <summary>A process as the game list shows it.</summary>
public sealed record GameProcessInfo(string ExeName, string? WindowTitle);

/// <summary>
/// Platform abstraction for finding the games that serve a Discrete pipe.
/// </summary>
public interface IGamePipeDiscovery
{
    /// <summary>Every named pipe on the machine, without the <c>\\.\pipe\</c> in front. Opens
    /// none of them: opening a pipe uses one of its server's connections.</summary>
    IReadOnlyList<string> ListPipeNames();

    /// <summary>Null when there is no such process (any more).</summary>
    GameProcessInfo? Describe(int pid);
}
