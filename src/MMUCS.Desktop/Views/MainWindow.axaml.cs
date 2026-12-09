using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core.Diagnostics;
using MMUCS.Core.Scumm;
using MMUCS.Desktop.ViewModels;

namespace MMUCS.Desktop.Views;

public partial class MainWindow : Window
{
    private NativeMenu _recentMenu;
    private readonly System.Collections.Generic.List<(NativeMenuItem Item, Func<bool> IsOpen)> _toggleItems = [];
    /// <summary>The Window menu's Ctrl+1…0 and Ctrl+- shortcuts, by key (number-pad keys are mapped to these).</summary>
    private readonly System.Collections.Generic.Dictionary<Key, Action> _panelShortcuts = [];
    private PixelPoint _normalPosition;
    private Size _normalSize;
    private bool _placementApplied;
    private Avalonia.Threading.DispatcherTimer _autosave;
    private NativeMenuItem _reopenItem, _exportItem, _exportRoomItem, _exportCelsItem;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(DragDrop.DropEvent, OnDrop);
        // Tunnel so Ctrl+F works even when the tree or a text box has focus.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // Track the normal (un-maximized) bounds so a maximized window still saves a sensible size.
        PositionChanged += (_, _) => { if (WindowState == WindowState.Normal) { _normalPosition = Position; } };
        Opened += OnOpened;
        Closing += (_, _) =>
        {
            _autosave?.Stop();
            RememberColumnWidths();
            Vm?.SaveLayout(CurrentPlacement());
        };
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (WindowState == WindowState.Normal)
        {
            _normalSize = e.NewSize;
        }
    }

    // ── Window placement ─────────────────────────────────────────────────────

    private WindowPlacement CurrentPlacement()
    {
        bool normal = WindowState == WindowState.Normal;
        var pos = normal ? Position : _normalPosition;
        var size = normal ? Bounds.Size : _normalSize;
        return new WindowPlacement
        {
            X = pos.X,
            Y = pos.Y,
            Width = size.Width > 0 ? size.Width : Width,
            Height = size.Height > 0 ? size.Height : Height,
            Maximized = WindowState == WindowState.Maximized,
        };
    }

    /// <summary>Applies the saved placement before the window is shown, if it is still on a screen.</summary>
    private void ApplyPlacement(WindowPlacement p)
    {
        if (_placementApplied || p == null)
        {
            return;
        }

        _placementApplied = true;

        if (double.IsFinite(p.Width) && double.IsFinite(p.Height) && p.Width >= MinWidth && p.Height >= MinHeight)
        {
            Width = p.Width;
            Height = p.Height;
        }
        if (double.IsFinite(p.X) && double.IsFinite(p.Y))
        {
            var pos = new PixelPoint((int)p.X, (int)p.Y);
            if (IsOnScreen(pos))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = pos;
            }
        }
        _normalPosition = Position;
        _normalSize = new Size(Width, Height);
        if (p.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    /// <summary>True when a point near the window's top-left lands in some screen's working area.</summary>
    private bool IsOnScreen(PixelPoint topLeft)
    {
        var probe = new PixelPoint(topLeft.X + 40, topLeft.Y + 20);
        return Screens?.All.Any(s => s.WorkingArea.Contains(probe)) ?? true;
    }

    private void OnOpened(object sender, EventArgs e)
    {
        // Autosave: the layout is written whenever it changes (checked every few seconds), so it
        // survives the app being killed or stopped from a debugger, not just a normal close.
        _autosave = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _autosave.Tick += (_, _) => Vm?.SaveLayout(CurrentPlacement());
        _autosave.Start();
    }

    // ── Columns ──────────────────────────────────────────────────────────────

    /// <summary>Sizes the side columns from the layout; a column with no panel shown folds away with its splitter.</summary>
    private void ApplyColumns()
    {
        var panels = Vm?.Panels;
        if (panels == null)
        {
            return;
        }

        var cols = Columns.ColumnDefinitions;
        cols[0].Width = panels.IsLeftShown ? new GridLength(panels.LeftWidth) : new GridLength(0);
        cols[4].Width = panels.IsRightShown ? new GridLength(panels.RightWidth) : new GridLength(0);
        LeftColumn.IsVisible = LeftSplitter.IsVisible = panels.IsLeftShown;
        RightColumn.IsVisible = RightSplitter.IsVisible = panels.IsRightShown;
    }

    /// <summary>Keeps the side columns' widths after a splitter drag (saved with the layout).</summary>
    private void RememberColumnWidths()
    {
        var panels = Vm?.Panels;
        if (panels == null)
        {
            return;
        }

        var cols = Columns.ColumnDefinitions;
        if (panels.IsLeftShown && cols[0].ActualWidth > 0)
        {
            panels.LeftWidth = cols[0].ActualWidth;
        }

        if (panels.IsRightShown && cols[4].ActualWidth > 0)
        {
            panels.RightWidth = cols[4].ActualWidth;
        }
    }

    private void OnPanelsChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PanelLayout.IsLeftShown) or nameof(PanelLayout.IsRightShown)
            or nameof(PanelLayout.LeftWidth) or nameof(PanelLayout.RightWidth))
        {
            ApplyColumns();
        }
    }

    private MainWindowViewModel Vm => (MainWindowViewModel)DataContext;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        ApplyPlacement(vm.SavedMainWindow);
        vm.Panels.PropertyChanged += OnPanelsChanged;
        LeftSplitter.DragCompleted += (_, _) => RememberColumnWidths();
        RightSplitter.DragCompleted += (_, _) => RememberColumnWidths();
        ApplyColumns();
        BuildMenu();
        vm.RecentFiles.CollectionChanged += (_, _) => RebuildRecentMenu();
        vm.PropertyChanged += OnVmPropertyChanged;
        vm.Room.PropertyChanged += (_, _) => UpdateMenuState();
        vm.Costume.PropertyChanged += (_, _) => UpdateMenuState();
    }

    // ── Menu ─────────────────────────────────────────────────────────────────

    /// <summary>Cmd on macOS, Ctrl elsewhere.</summary>
    private static KeyGesture Shortcut(Key key, KeyModifiers extra = KeyModifiers.None) =>
        new(key, (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control) | extra);

    private static NativeMenuItem Item(string header, ICommand command, KeyGesture gesture = null) =>
        new(header) { Command = command, Gesture = gesture };

    /// <summary>
    /// One menu definition for every platform: NativeMenu shows in the macOS system menu bar and
    /// through NativeMenuBar inside the window elsewhere.
    /// </summary>
    private void BuildMenu()
    {
        var open = new AsyncRelayCommand(OpenAsync);
        var export = new AsyncRelayCommand(ShowExportWizardAsync);

        _recentMenu = [];
        _reopenItem = new NativeMenuItem("Reopen last file on startup")
        {
            ToggleType = MenuItemToggleType.CheckBox,
            Command = Vm.ToggleReopenLastFileOnStartupCommand,
        };
        _exportItem = Item("Export…", export, Shortcut(Key.E));
        _exportRoomItem = Item("Export room background…", new AsyncRelayCommand(ExportRoomAsync));
        _exportCelsItem = Item("Export costume cels…", new AsyncRelayCommand(ExportCelsAsync));

        var file = new NativeMenu();
        file.Items.Add(Item("Open…", open, Shortcut(Key.O)));
        file.Items.Add(new NativeMenuItem("Open Recent") { Menu = _recentMenu });
        file.Items.Add(_reopenItem);
        file.Items.Add(new NativeMenuItemSeparator());
        file.Items.Add(_exportItem);
        file.Items.Add(_exportRoomItem);
        file.Items.Add(_exportCelsItem);
        file.Items.Add(new NativeMenuItemSeparator());
        file.Items.Add(Item("Clear decode caches", new RelayCommand(ClearCaches)));
        if (!OperatingSystem.IsMacOS())
        {
            // macOS supplies Quit in the application menu.
            file.Items.Add(new NativeMenuItemSeparator());
            file.Items.Add(Item("Exit", new RelayCommand(Close)));
        }

        // Window: a checkbox per panel, ticked while it is shown. Unticking hides it; ticking brings it back.
        // Costume, Object, Metadata and Hex are Inspector sections: they fold and unfold there.
        var window = new NativeMenu();
        void Toggle(string title, Action toggle, Func<bool> isOpen, Key? key, Action shortcut)
        {
            var item = new NativeMenuItem(title)
            {
                ToggleType = MenuItemToggleType.CheckBox,
                Gesture = key is { } k ? Shortcut(k) : null,
            };
            item.Command = new RelayCommand(() =>
            {
                toggle();
                item.IsChecked = isOpen();
            });
            _toggleItems.Add((item, isOpen));
            window.Items.Add(item);
            if (key is { } digit)
            {
                // Caught in OnPreviewKeyDown, before a focused control can take the key (the room
                // canvas zooms on 1, for one); on macOS the system menu handles its key equivalents.
                _panelShortcuts[digit] = shortcut;
            }
        }
        // A tab's shortcut brings it forward, or hides it if it's already in front; the Inspector, Blocks and
        // the Inspector's sections toggle like their menu items.
        void PanelItem(string id, string title, Key key) =>
            Toggle(title, () => Vm.TogglePanel(id), () => Vm.IsPanelOpen(id), key, () => Vm.Panels.ToggleFront(id));
        void SectionItem(string section, string title, Key key) =>
            Toggle(title, () => Vm.ToggleSection(section), () => Vm.IsSectionOpen(section), key, () => Vm.ToggleSection(section));
        PanelItem(PanelLayout.RoomId, "Room", Key.D1);
        PanelItem(PanelLayout.ScriptId, "Script", Key.D2);
        PanelItem(PanelLayout.BlocksId, "Blocks", Key.D3);
        PanelItem(PanelLayout.InspectorId, "Inspector", Key.D4);
        window.Items.Add(new NativeMenuItemSeparator());
        SectionItem(MainWindowViewModel.CostumeSection, "Costume", Key.D5);
        SectionItem(MainWindowViewModel.ObjectSection, "Object", Key.D6);
        SectionItem(MainWindowViewModel.MetadataSection, "Metadata", Key.D7);
        SectionItem(MainWindowViewModel.HexSection, "Hex", Key.D8);
        window.Items.Add(new NativeMenuItemSeparator());
        window.Items.Add(Item("Media player", new RelayCommand(ShowMediaPlayer), Shortcut(Key.D9)));
        window.Items.Add(Item("Game", new RelayCommand(ShowGameWindow), Shortcut(Key.D0)));
        _moddingToolsItem = Item("Modding tools", new RelayCommand(ShowModdingTools), Shortcut(Key.OemMinus));
        window.Items.Add(_moddingToolsItem);
        _panelShortcuts[Key.D9] = ShowMediaPlayer;
        _panelShortcuts[Key.D0] = ShowGameWindow;
        _panelShortcuts[Key.OemMinus] = ShowModdingTools;
        window.Opening += (_, _) => UpdatePanelItems();

        var layout = new NativeMenu();
        layout.Items.Add(Item("Reset to default", new RelayCommand(Vm.ResetLayout)));

        var menu = new NativeMenu();
        menu.Items.Add(new NativeMenuItem("File") { Menu = file });
        menu.Items.Add(new NativeMenuItem("Window") { Menu = window });
        menu.Items.Add(new NativeMenuItem("Layout") { Menu = layout });
        NativeMenu.SetMenu(this, menu);

        // The in-window menu bar shows gestures but doesn't bind them; register them on the window.
        // (On macOS the system menu handles its own key equivalents.)
        if (!OperatingSystem.IsMacOS())
        {
            foreach (var item in file.Items.OfType<NativeMenuItem>())
            {
                if (item.Gesture != null && item.Command != null)
                {
                    KeyBindings.Add(new KeyBinding { Gesture = item.Gesture, Command = item.Command });
                }
            }
        }

        RebuildRecentMenu();
        UpdateMenuState();
        UpdatePanelItems();
    }

    private void RebuildRecentMenu()
    {
        if (_recentMenu == null)
        {
            return;
        }

        _recentMenu.Items.Clear();
        var recent = Vm.RecentFiles;
        if (recent.Count == 0)
        {
            _recentMenu.Items.Add(new NativeMenuItem("(none)") { IsEnabled = false });
            return;
        }

        foreach (var path in recent)
        {
            string p = path;
            _recentMenu.Items.Add(Item($"{Path.GetFileName(p)}   —   {Path.GetDirectoryName(p)}",
                new AsyncRelayCommand(() => Vm.OpenFileAsync(p))));
        }
        _recentMenu.Items.Add(new NativeMenuItemSeparator());
        _recentMenu.Items.Add(Item("Clear recent files", new RelayCommand(Vm.ClearRecentFiles)));
    }

    private void OnVmPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.HasProject) or nameof(MainWindowViewModel.ReopenLastFileOnStartup))
        {
            UpdateMenuState();
        }
    }

    /// <summary>Ticks the Window menu's panels that are shown and Inspector sections that are open.</summary>
    private void UpdatePanelItems()
    {
        foreach (var (item, isOpen) in _toggleItems)
        {
            item.IsChecked = isOpen();
        }
    }

    private void UpdateMenuState()
    {
        if (_reopenItem == null)
        {
            return;
        }

        _reopenItem.IsChecked = Vm.ReopenLastFileOnStartup;
        _exportItem.IsEnabled = Vm.HasProject;
        _moddingToolsItem?.IsEnabled = Vm.HasProject;
        _exportRoomItem.IsEnabled = Vm.Room.HasRoom;
        _exportCelsItem.IsEnabled = Vm.Costume.HasCostume;
    }

    // ── Keyboard / drag-drop ─────────────────────────────────────────────────

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool cmd = e.KeyModifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);
        if (cmd && !OperatingSystem.IsMacOS() && (e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Alt)) == 0
            && _panelShortcuts.TryGetValue(e.Key switch
            {
                >= Key.NumPad0 and <= Key.NumPad9 => Key.D0 + (e.Key - Key.NumPad0),
                Key.Subtract => Key.OemMinus,
                _ => e.Key,
            }, out var shortcut)
            // The Script view's own Ctrl+0 / Ctrl+- (reset and shrink its font) win while it has focus.
            && !(e.Key is Key.D0 or Key.NumPad0 or Key.OemMinus or Key.Subtract && e.Source is Controls.CodeView))
        {
            shortcut();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F && cmd)
        {
            Vm.ShowPanel(PanelLayout.BlocksId);
            Vm.RequestFilterFocus();
            e.Handled = true;
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        var file = e.DataTransfer.TryGetFiles()?.FirstOrDefault();
        var path = file?.TryGetLocalPath();
        if (path != null)
        {
            await Vm.OpenFileAsync(path);
        }
    }

    // ── Commands ─────────────────────────────────────────────────────────────

    private static readonly string[] ScummResourcePatterns = ["*.la0", "*.la1", "*.la2", "*.lab", "*.lec", "*.000", "*.001"];

    private async Task OpenAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open SCUMM resource",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("SCUMM resources") { Patterns = ScummResourcePatterns },
                FilePickerFileTypes.All,
            ],
        });

        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (path != null)
        {
            await Vm.OpenFileAsync(path);
        }
    }

    private async Task<string> PickFolderAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    private Views.Media.MediaPlayerWindow _mediaPlayer;

    /// <summary>Opens the media player for the loaded game, or brings it forward when it's open.</summary>
    private void ShowMediaPlayer()
    {
        if (_mediaPlayer != null) { _mediaPlayer.Activate(); return; }
        _mediaPlayer = new Views.Media.MediaPlayerWindow { DataContext = new MediaPlayerViewModel(Vm.GameFile, Vm.RootBlock, Vm.Settings) };
        _mediaPlayer.Closed += (_, _) => _mediaPlayer = null;
        _mediaPlayer.Show(this);
    }

    private ModdingToolsWindow _moddingTools;
    private NativeMenuItem _moddingToolsItem;

    /// <summary>Opens the Modding Tools window for the loaded game, or brings it forward when it's open.</summary>
    private void ShowModdingTools()
    {
        if (Vm.RootBlock == null) return;
        if (_moddingTools != null) { _moddingTools.Activate(); return; }
        _moddingTools = new ModdingToolsWindow { DataContext = new ModdingToolsViewModel(Vm.RootBlock, Vm.GameFile, Vm.Settings) };
        _moddingTools.Closed += (_, _) => _moddingTools = null;
        _moddingTools.Show(this);
    }

    private Views.Game.GameWindow _gameWindow;

    /// <summary>Opens the game window (a testing ground) for the loaded game, or brings it forward when it's open.</summary>
    private void ShowGameWindow()
    {
        if (_gameWindow != null) { _gameWindow.Activate(); return; }
        _gameWindow = new Views.Game.GameWindow { DataContext = new GameViewModel(Vm.RootBlock, Vm.GameFile, Vm.Settings) };
        _gameWindow.Closed += (_, _) => _gameWindow = null;
        _gameWindow.Show(this);
    }

    private async Task ShowExportWizardAsync()
    {
        if (Vm.RootBlock == null)
        {
            return;
        }

        var window = new ExporterWindow { DataContext = new ExporterViewModel(Vm.RootBlock, Vm.GameFile, Vm.Settings) };
        await window.ShowDialog(this);
    }

    private async Task ExportRoomAsync()
    {
        var folder = await PickFolderAsync("Export room background to…");
        if (folder != null)
        {
            Vm.Room.ExportBackground(folder);
        }
    }

    private async Task ExportCelsAsync()
    {
        var folder = await PickFolderAsync("Export costume cels to…");
        if (folder != null)
        {
            await Vm.Costume.ExportCelsAsync(folder);
        }
    }

    private static void ClearCaches()
    {
        ScummBackgroundCache.ClearDiskCache();
        AkosCelCache.ClearDiskCache();
        Log.Info("Decode caches cleared.");
    }
}
