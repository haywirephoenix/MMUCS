using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MMUCS.Desktop.ViewModels;

namespace MMUCS.Desktop.Views;

/// <summary>Window ▸ Modding tools: see <see cref="ModdingToolsViewModel"/>. The pickers and launchers need the TopLevel, so they're here.</summary>
public partial class ModdingToolsWindow : Window
{
    public ModdingToolsWindow() => InitializeComponent();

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

    private async void OnBrowseSheetsFolder(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync("The folder the export wrote", Vm.Sheets.SheetsFolder) is { } path) Vm.Sheets.SheetsFolder = path;
    }

    private async void OnBrowseSheetsSource(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync("Folder of upscaled sheets", Vm.Sheets.SourceFolder) is { } path) Vm.Sheets.SourceFolder = path;
    }

    private async void OnBrowseSheetsDestination(object sender, RoutedEventArgs e)
    {
        string start = Directory.Exists(Vm.Sheets.DestinationFolder ?? "") ? Vm.Sheets.DestinationFolder : Vm.ModsFolder;
        if (await PickFolderAsync("Mod folder to write", start) is { } path) Vm.Sheets.DestinationFolder = path;
    }

    private async void OnOpenSheetsDestination(object sender, RoutedEventArgs e) => await OpenFolderAsync(Vm.Sheets.DestinationFolder);

    private async void OnBrowseIconsFolder(object sender, RoutedEventArgs e)
    {
        string start = Directory.Exists(Vm.Icons.ModFolder ?? "") ? Vm.Icons.ModFolder : Vm.ModsFolder;
        if (await PickFolderAsync("Mod folder to upscale", start) is { } path) Vm.Icons.ModFolder = path;
    }

    private async void OnOpenIconsFolder(object sender, RoutedEventArgs e) => await OpenFolderAsync(Vm.Icons.ModFolder);

    private async void OnOpenPackFolder(object sender, RoutedEventArgs e)
    {
        if (Vm.Pack.Selected is { } row) await OpenFolderAsync(row.Mod.Folder);
    }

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
