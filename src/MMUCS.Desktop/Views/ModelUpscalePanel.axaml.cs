using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MMUCS.Desktop.ViewModels;

namespace MMUCS.Desktop.Views;

/// <summary>A Modding Tools section's "Upscale with a model": see <see cref="ModelUpscaleViewModel"/>. The pickers need the TopLevel, so they're here.</summary>
public partial class ModelUpscalePanel : UserControl
{
    public ModelUpscalePanel() => InitializeComponent();

    private ModelUpscaleViewModel Vm => DataContext as ModelUpscaleViewModel;

    private IStorageProvider Storage => TopLevel.GetTopLevel(this)?.StorageProvider;

    private async void OnChooseProgram(object sender, RoutedEventArgs e)
    {
        if (Vm?.Upscaler is not { } upscaler || Storage is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"{upscaler.Upscaler.ProgramName}, its models beside it",
            AllowMultiple = false,
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) upscaler.ChooseProgram(path);
    }

    private async void OnBrowseDestination(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || Storage is not { } storage) return;
        // Start in the mods folder when the mod isn't there yet.
        string start = Directory.Exists(vm.DestinationFolder ?? "") ? vm.DestinationFolder : vm.ModsFolder;
        IStorageFolder from = null;
        if (!string.IsNullOrWhiteSpace(start) && Directory.Exists(start)) from = await storage.TryGetFolderFromPathAsync(start);
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Mod folder to write", SuggestedStartLocation = from });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) vm.DestinationFolder = path;
    }

    private async void OnOpenDestination(object sender, RoutedEventArgs e) => await OpenFolderAsync(Vm?.DestinationFolder);

    private async Task OpenFolderAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path) || Storage is not { } storage) return;
        if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher && await storage.TryGetFolderFromPathAsync(path) is { } folder)
            await launcher.LaunchFileAsync(folder);
    }
}
