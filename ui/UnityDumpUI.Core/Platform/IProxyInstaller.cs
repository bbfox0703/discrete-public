// IProxyInstaller.cs — UI-side service that copies the
// version.dll / winmm.dll proxy + both Discrete-{Backend}.dll files
// next to the game .exe, so the next game launch auto-loads our pipe
// server with no runtime injection needed.
//
// Mutex install: only one of {version.dll, winmm.dll} can live next to
// the game at a time. Installing one removes any existing copy of the
// other. Uninstalling removes both proxy variants + both backend DLLs.

using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Platform;

public enum ProxyKind
{
    /// <summary>No proxy currently installed.</summary>
    None,
    /// <summary>version.dll proxy — preferred (Unity always imports it).</summary>
    Version,
    /// <summary>winmm.dll proxy — alternative when version.dll is taken.</summary>
    Winmm,
}

/// <summary>
/// Snapshot of what's currently in the game directory next to
/// <see cref="ProxyInstallStatus.GameExePath"/>. Drives the UI's
/// "currently installed: …" label.
/// </summary>
public sealed class ProxyInstallStatus
{
    public ProxyInstallStatus(string gameExePath, ProxyKind kind,
                              bool hasMonoBackend, bool hasIl2cppBackend,
                              string? errorMessage,
                              string? installedProxyVersion = null,
                              string? sourceProxyVersion    = null,
                              string? foreignProxyPresent   = null,
                              bool hasRemovableFiles        = false)
    {
        GameExePath           = gameExePath;
        Kind                  = kind;
        HasMonoBackend        = hasMonoBackend;
        HasIl2cppBackend      = hasIl2cppBackend;
        ErrorMessage          = errorMessage;
        InstalledProxyVersion = installedProxyVersion;
        SourceProxyVersion    = sourceProxyVersion;
        ForeignProxyPresent   = foreignProxyPresent;
        HasRemovableFiles     = hasRemovableFiles;
    }

    public string    GameExePath      { get; }
    public ProxyKind Kind             { get; }
    public bool      HasMonoBackend   { get; }
    public bool      HasIl2cppBackend { get; }
    public string?   ErrorMessage     { get; }

    /// <summary>PE FileVersion of the installed proxy DLL (e.g. "0.1.0.135").
    /// <c>null</c> when nothing is installed or the file's version info
    /// couldn't be read.</summary>
    public string?   InstalledProxyVersion { get; }

    /// <summary>PE FileVersion of the proxy DLL we'd install from
    /// <c>dist/</c> (matching <see cref="Kind"/> if installed, else version.dll).
    /// <c>null</c> when the source DLL is missing — should never happen in
    /// a normal build but covers the dev-side "DLL not yet built" case.</summary>
    public string?   SourceProxyVersion { get; }

    /// <summary>Comma-separated third-party proxy DLL filename(s) present next
    /// to the game .exe (e.g. <c>"version.dll"</c> from ReShade/ENB/SpecialK),
    /// or <c>null</c> when no non-Discrete proxy DLL occupies either slot.</summary>
    public string?   ForeignProxyPresent { get; }

    /// <summary>True when an uninstall has something to remove, with or without an
    /// active proxy: a backup that was in use, or a backend DLL on its own.</summary>
    public bool      HasRemovableFiles { get; }

    /// <summary>True when at least one proxy file lives next to the .exe.</summary>
    public bool IsInstalled => Kind != ProxyKind.None;

    /// <summary>True when an installed proxy has the same version as the
    /// one in <c>dist/</c>. False if either version is unknown or they
    /// differ. Used by the deploy panel's "Update all deployed" badge.</summary>
    public bool IsCurrent => IsInstalled
        && !string.IsNullOrEmpty(InstalledProxyVersion)
        && !string.IsNullOrEmpty(SourceProxyVersion)
        && string.Equals(InstalledProxyVersion, SourceProxyVersion, System.StringComparison.Ordinal);
}

/// <summary>
/// Result of an install / uninstall operation. <see cref="Ok"/> is the
/// summary; <see cref="Status"/> is a fresh detection after the op so
/// the UI can refresh its label without a follow-up call.
/// </summary>
public sealed class ProxyOperationResult
{
    public ProxyOperationResult(bool ok, string message, ProxyInstallStatus status)
    {
        Ok = ok; Message = message; Status = status;
    }
    public bool                Ok      { get; }
    public string              Message { get; }
    public ProxyInstallStatus  Status  { get; }
}

public interface IProxyInstaller
{
    /// <summary>
    /// Inspect the directory containing <paramref name="gameExePath"/> for
    /// our proxy and backend DLLs. Returns a status snapshot. Soft-fails
    /// when the game .exe doesn't exist.
    /// </summary>
    Task<ProxyInstallStatus> DetectAsync(string gameExePath, CancellationToken ct = default);

    /// <summary>
    /// Copy the chosen proxy DLL + both Discrete-{Backend}.dll files
    /// next to the game .exe. Removes the other proxy variant if present
    /// (mutex install). Source files come from the
    /// <c>dist/</c>-equivalent directory next to the running
    /// <c>DiscreteUI.exe</c>.
    /// </summary>
    Task<ProxyOperationResult> InstallAsync(
        string gameExePath, ProxyKind kind, CancellationToken ct = default);

    /// <summary>
    /// Remove every proxy + backend DLL we may have written next to the
    /// game .exe. Best-effort: missing files are ignored.
    /// </summary>
    Task<ProxyOperationResult> UninstallAsync(
        string gameExePath, CancellationToken ct = default);
}
