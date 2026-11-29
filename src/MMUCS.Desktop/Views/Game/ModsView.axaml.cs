using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using MMUCS.Desktop.ViewModels;

namespace MMUCS.Desktop.Views.Game;

/// <summary>The game window's Mods view (<see cref="ModsViewModel"/>), shown over the game.</summary>
public partial class ModsView : UserControl
{
    public ModsView() => InitializeComponent();

    /// <summary>Shows the _mods folder in the system's file manager.</summary>
    private async void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ModsViewModel { HasModsFolder: true } vm) return;
        await OpenFolderAsync(vm.LocalModsPath);
    }

    /// <summary>Shows the selected mod's folder in the system's file manager.</summary>
    private async void OnOpenSelectedModFolder(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ModsViewModel { SelectedMod.Folder: { Length: > 0 } folder } vm) return;

        if (!Directory.Exists(folder))
        {
            vm.Status = "Mod folder not found";
            return;
        }

        if (!await OpenFolderAsync(folder))
            vm.Status = $"Couldn't open {folder}";
    }

    private async Task<bool> OpenFolderAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || TopLevel.GetTopLevel(this) is not { } top)
            return false;

        if (await top.StorageProvider.TryGetFolderFromPathAsync(new Uri(path)) is { } folder)
            return await top.Launcher.LaunchFileAsync(folder);

        return false;
    }
}
