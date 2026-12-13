using System;

namespace MMUCS.Desktop.Services;

/// <summary>
/// Said when the mods beside a game change on disk (one switched on or off, installed, updated, copied at a lower scale),
/// so every window showing that game reads them again: the game window reads its own, the main window's viewers theirs.
/// </summary>
public static class ModsChanged
{
    /// <summary>Raised with the game file whose mods changed, on the thread that changed them.</summary>
    public static event Action<string> Raised;

    public static void Raise(string gameFile) => Raised?.Invoke(gameFile);
}
