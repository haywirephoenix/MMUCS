using System.Runtime.InteropServices;
using SkiaSharp;

namespace MMUCS.Benchmarks;

/// <summary>
/// An OpenGL context with no window (Mesa's surfaceless EGL platform) and a Skia surface on it, so frames can be drawn on
/// the GPU as the game window draws them, without a compositor's timing in the way. <see cref="Finish"/> waits until the
/// GPU has done everything drawn so far, so a frame's time includes uploading new pictures and making their mipmaps.
/// </summary>
public sealed class GpuSurface : IDisposable
{
    private const string Egl = "libEGL.so.1";
    private const int PlatformSurfacelessMesa = 0x31DD, None = 0x3038, RenderableType = 0x3040, OpenGlBit = 0x0008,
        SurfaceType = 0x3033, OpenGlApi = 0x30A2;

    [DllImport(Egl)] private static extern IntPtr eglGetPlatformDisplay(int platform, IntPtr nativeDisplay, IntPtr attributes);
    [DllImport(Egl)] private static extern bool eglInitialize(IntPtr display, out int major, out int minor);
    [DllImport(Egl)] private static extern bool eglBindAPI(int api);
    [DllImport(Egl)] private static extern bool eglChooseConfig(IntPtr display, int[] attributes, IntPtr[] configs, int size, out int count);
    [DllImport(Egl)] private static extern IntPtr eglCreateContext(IntPtr display, IntPtr config, IntPtr share, int[] attributes);
    [DllImport(Egl)] private static extern bool eglMakeCurrent(IntPtr display, IntPtr draw, IntPtr read, IntPtr context);
    [DllImport(Egl)] private static extern IntPtr eglGetProcAddress(string name);
    [DllImport(Egl)] private static extern bool eglDestroyContext(IntPtr display, IntPtr context);
    [DllImport(Egl)] private static extern bool eglTerminate(IntPtr display);

    private readonly IntPtr _display, _context;
    public GRContext Context { get; }
    public SKSurface Surface { get; }

    private GpuSurface(IntPtr display, IntPtr context, GRContext gr, SKSurface surface) =>
        (_display, _context, Context, Surface) = (display, context, gr, surface);

    /// <summary>A <paramref name="width"/>×<paramref name="height"/> GPU surface, or null (and why) when there's no surfaceless EGL.</summary>
    public static GpuSurface Create(int width, int height, out string error)
    {
        error = null;
        var display = eglGetPlatformDisplay(PlatformSurfacelessMesa, IntPtr.Zero, IntPtr.Zero);
        if (display == IntPtr.Zero || !eglInitialize(display, out _, out _)) { error = "no surfaceless EGL display (Mesa)"; return null; }
        eglBindAPI(OpenGlApi);
        var configs = new IntPtr[1];
        if (!eglChooseConfig(display, [RenderableType, OpenGlBit, SurfaceType, 0, None], configs, 1, out int count) || count == 0)
        { error = "no EGL config for OpenGL"; return null; }
        var context = eglCreateContext(display, configs[0], IntPtr.Zero, [None]);
        if (context == IntPtr.Zero || !eglMakeCurrent(display, IntPtr.Zero, IntPtr.Zero, context)) { error = "can't make a surfaceless GL context current"; return null; }
        var gl = GRGlInterface.Create(eglGetProcAddress);
        var gr = gl == null ? null : GRContext.CreateGl(gl, new GRContextOptions());
        if (gr == null) { error = "Skia can't use the GL context"; return null; }
        gr.SetResourceCacheLimit(512L << 20); // as the game window has it (SkiaOptions.MaxGpuResourceSizeBytes)
        var surface = SKSurface.Create(gr, true, new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface == null) { error = "no GPU surface"; return null; }
        return new GpuSurface(display, context, gr, surface);
    }

    /// <summary>Waits until the GPU has done everything drawn so far.</summary>
    public void Finish() => Context.Flush(submit: true, synchronous: true);

    public void Dispose()
    {
        Surface.Dispose();
        Context.Dispose();
        eglMakeCurrent(_display, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        eglDestroyContext(_display, _context);
        eglTerminate(_display);
    }
}
