using System;

namespace MMUCS.PlayerApp;

/// <summary>MMUCS Player (MMUCSPlayer): the game window on its own (see <c>MMUCS.Desktop.GameOnly</c> for its flags).</summary>
internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => MMUCS.Desktop.Program.RunGame(args);
}
