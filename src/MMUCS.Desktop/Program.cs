using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using MMUCS.Core;
using MMUCS.Desktop.Services;

namespace MMUCS.Desktop;

public static class Program
{
    /// <summary>
    /// The game window on its own (<c>--game</c>), whatever the arguments say: the MMUCS Player executable's (MMUCSPlayer) entry, so
    /// players get just the game, with its own flags (<c>--boot</c>, <c>--load</c>, <c>--record</c>, <c>--replay</c>…).
    /// </summary>
    public static void RunGame(string[] args)
    {
        var all = args ?? [];
        Main(all.Contains(GameOnly.Flag) ? all : [GameOnly.Flag, .. all]);
    }

    [STAThread]
    public static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteCrash(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException      += (_, e) => { WriteCrash(e.Exception); e.SetObserved(); };
        // One instance per user: a second launch hands its file to the running one and exits. The game window
        // on its own (--game) runs beside it.
        bool gameOnly = GameOnly.Requested(args);
        if (!gameOnly && !SingleInstance.TryAcquire())
        {
            SingleInstance.SendToRunning(args);
            return;
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            WriteCrash(ex);
            throw;
        }
        finally
        {
            if (!gameOnly) SingleInstance.Release();
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions { WmClass = LinuxDesktopEntry.WmClass, RenderingMode = X11Rendering() ?? new X11PlatformOptions().RenderingMode })
            // Avalonia's default keeps ~28 MB of textures: a hi-res room's background (up to 61 MB, room 15) didn't
            // fit, so it was uploaded again every frame, and room and actor images were pushed out as fast.
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 512L * 1024 * 1024 })
            .WithInterFont()
            .LogToTrace();

    /// <summary>
    /// MMUCS_X11_RENDERING (glx, egl, vulkan or software; several comma-separated, tried in order) picks how Avalonia draws
    /// on X11, to compare how evenly each presents frames; unset, Avalonia's own order.
    /// </summary>
    private static X11RenderingMode[] X11Rendering()
    {
        var modes = Environment.GetEnvironmentVariable("MMUCS_X11_RENDERING")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(m => Enum.TryParse<X11RenderingMode>(m, ignoreCase: true, out var mode) ? mode : (X11RenderingMode?)null)
            .OfType<X11RenderingMode>().ToArray();
        return modes is { Length: > 0 } ? modes : null;
    }

    /// <summary>Appends crash details to %LocalAppData%/MMUCS/crash.log.</summary>
    private static void WriteCrash(Exception ex)
    {
        if (ex == null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(CorePaths.Root);
            File.AppendAllText(Path.Combine(CorePaths.Root, "crash.log"), $"[{DateTime.Now:O}]\n{ex}\n\n");
        }
        catch { /* never throw from the crash handler */ }
    }
}
