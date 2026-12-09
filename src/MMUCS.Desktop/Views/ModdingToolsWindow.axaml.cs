using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MMUCS.Core.Imaging.Vector;
using MMUCS.Desktop.ViewModels;

namespace MMUCS.Desktop.Views;

/// <summary>Window ▸ Modding tools: see <see cref="ModdingToolsViewModel"/>. The pickers and launchers need the TopLevel, so they're here.</summary>
public partial class ModdingToolsWindow : Window
{
    public ModdingToolsWindow()
    {
        InitializeComponent();
        // The SVG cels preview draws in the screen's own pixels.
        Opened += (_, _) => TellScaling();
        ScalingChanged += (_, _) => TellScaling();
        DataContextChanged += (_, _) => TellScaling();
    }

    private void TellScaling()
    {
        if (DataContext is ModdingToolsViewModel { Svg: { } svg }) svg.PixelDensity = RenderScaling;
    }

    private ModdingToolsViewModel Vm => (ModdingToolsViewModel)DataContext;

    private async void OnBrowseSource(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync("Folder of upscaled backgrounds", Vm.SourceFolder) is { } path) Vm.SourceFolder = path;
    }

    private async void OnBrowseDestination(object sender, RoutedEventArgs e)
    {
        // Start in the mods folder when the mod isn't there yet.
        string start = Directory.Exists(Vm.DestinationFolder ?? "") ? Vm.DestinationFolder : Vm.ModsFolder;
        if (await PickFolderAsync("Mod folder to write", start) is { } path) Vm.DestinationFolder = path;
    }

    private async void OnBrowseActorsSource(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync("Folder of upscaled cels", Vm.Actors.SourceFolder) is { } path) Vm.Actors.SourceFolder = path;
    }

    private async void OnBrowseActorsDestination(object sender, RoutedEventArgs e)
    {
        string start = Directory.Exists(Vm.Actors.DestinationFolder ?? "") ? Vm.Actors.DestinationFolder : Vm.ModsFolder;
        if (await PickFolderAsync("Mod folder to write", start) is { } path) Vm.Actors.DestinationFolder = path;
    }

    private async void OnBrowseIconsFolder(object sender, RoutedEventArgs e)
    {
        string start = Directory.Exists(Vm.Icons.ModFolder ?? "") ? Vm.Icons.ModFolder : Vm.ModsFolder;
        if (await PickFolderAsync("Mod folder to upscale", start) is { } path) Vm.Icons.ModFolder = path;
    }

    private async void OnBrowseSvgMod(object sender, RoutedEventArgs e)
    {
        string start = Directory.Exists(Vm.Svg.ModFolder ?? "") ? Vm.Svg.ModFolder : Vm.ModsFolder;
        if (await PickFolderAsync("Hi-res mod with cel PNGs", start) is { } path) Vm.Svg.ModFolder = path;
    }

    private async void OnBrowseSvgDestination(object sender, RoutedEventArgs e)
    {
        string start = Directory.Exists(Vm.Svg.Destination ?? "") ? Vm.Svg.Destination : Vm.ModsFolder;
        if (await PickFolderAsync("Mod folder to write", start) is { } path) Vm.Svg.Destination = path;
    }

    private async void OnOpenSvgDestination(object sender, RoutedEventArgs e) => await OpenFolderAsync(Vm.Svg.Destination);

    private async void OnChooseEsrgan(object sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"{Vm.Svg.Neural?.Title}'s program ({Vm.Svg.Neural?.Upscaler.ProgramName}, its models beside it)",
            AllowMultiple = false,
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) Vm.Svg.ChooseProgram(path);
    }

    private async void OnChooseVTracer(object sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"VTracer's program ({VTracer.ProgramName})",
            AllowMultiple = false,
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) Vm.Svg.ChooseVTracer(path);
    }

    private async void OnOpenIconsFolder(object sender, RoutedEventArgs e) => await OpenFolderAsync(Vm.Icons.ModFolder);

    private async void OnOpenActorsDestination(object sender, RoutedEventArgs e) => await OpenFolderAsync(Vm.Actors.DestinationFolder);

    private async Task<string> PickFolderAsync(string title, string start)
    {
        IStorageFolder from = null;
        if (!string.IsNullOrWhiteSpace(start) && Directory.Exists(start)) from = await StorageProvider.TryGetFolderFromPathAsync(start);
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, SuggestedStartLocation = from });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    private async void OnOpenDestination(object sender, RoutedEventArgs e) => await OpenFolderAsync(Vm.DestinationFolder);

    private async void OnOpenModsFolder(object sender, RoutedEventArgs e)
    {
        if (Vm.ModsFolder == null) return;
        Directory.CreateDirectory(Vm.ModsFolder);
        await OpenFolderAsync(Vm.ModsFolder);
    }

    private async Task OpenFolderAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        if (await StorageProvider.TryGetFolderFromPathAsync(path) is { } folder) await Launcher.LaunchFileAsync(folder);
    }

    private async void OnOpenGuide(object sender, RoutedEventArgs e) => await Launcher.LaunchUriAsync(new Uri(ModdingToolsViewModel.GuideUrl));

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Closing mid-run cancels it.
        Vm?.Cancel();
        base.OnClosing(e);
    }
}
