using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core;
using MMUCS.Core.Diagnostics;
using MMUCS.Desktop.Services;

namespace MMUCS.Desktop.ViewModels;

/// <summary>
/// The game window's Mods view: the mods in the _mods folder beside the game and those a repository offers
/// (<see cref="ModRepository"/>), to install, update and switch on or off one by one.
/// What it changes reaches the running game at once (<see cref="GameViewModel.ReloadMods"/>).
/// </summary>
public sealed partial class ModsViewModel : ObservableObject, IDisposable
{
    private static readonly HttpClient Http = CreateHttp();
    private readonly string _gameFile;
    private readonly AppSettings _settings;
    private readonly GameViewModel _game;
    private ModRepository.Index _index;
    private List<ModRepository.Entry> _tester = [];
    private bool _fetched, _disposed;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>How many downloads run at once; the rest wait their turn.</summary>
    private const int MaxDownloads = 3;
    private readonly SemaphoreSlim _downloadSlots = new(MaxDownloads);

    /// <summary>The downloads queued or under way, by mod id: kept here so they outlive <see cref="Rescan"/>'s new items.</summary>
    private readonly Dictionary<string, ModDownload> _downloads = new(StringComparer.OrdinalIgnoreCase);

    public ModsViewModel(string gameFile, AppSettings settings, GameViewModel game)
    {
        _gameFile = gameFile;
        _settings = settings;
        _game = game;
        RepositoryUrl = settings?.ModRepositoryUrl is { Length: > 0 } url ? url : ModRepository.DefaultUrl;
        TesterKey = settings?.ModTesterKey ?? "";
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MMUCS");
        return http;
    }

    /// <summary>Every mod known: installed, offered by the repository, or both.</summary>
    public ObservableCollection<ModItem> Mods { get; } = [];

    /// <summary>The mods the search and category filter leave.</summary>
    public IReadOnlyList<ModItem> FilteredMods => [.. Mods.Where(Shows)];

    /// <summary>What the category filter can pick.</summary>
    public IReadOnlyList<string> Categories { get; } = ["All", "Installed", "Updates", "Tester", "Widescreen", "Scripts", "Music", "Images", "Hi-res", "Other"];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(FilteredMods))]
    public partial string SearchQuery { get; set; } = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(FilteredMods))]
    public partial string SelectedCategoryFilter { get; set; } = "All";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInstalled), nameof(ShowInstallButton))]
    [NotifyCanExecuteChangedFor(nameof(InstallSelectedCommand))]
    public partial ModItem SelectedMod { get; set; }

    /// <summary>Whether a mod is picked, so its buttons show.</summary>
    public bool ShowInstallButton => SelectedMod is not null;

    /// <summary>Whether the picked mod is in the _mods folder, so it has a folder to open.</summary>
    public bool IsInstalled => SelectedMod is { IsInstalled: true };

    /// <summary>What happened last: a fetch, an install, or why it failed.</summary>
    [ObservableProperty] public partial string Status { get; set; }

    /// <summary>Whether the repository is being read.</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RefreshRepoCommand))]
    public partial bool IsBusy { get; set; }

    /// <summary>The page shown: 0 the mods, 1 Settings.</summary>
    [ObservableProperty] public partial int ActiveTabIndex { get; set; }

    /// <summary>The repository's mods.json (kept in the settings).</summary>
    [ObservableProperty] public partial string RepositoryUrl { get; set; }

    /// <summary>The repository's name, as its mods.json gives it, once it's been read.</summary>
    [ObservableProperty] public partial string RepositoryName { get; set; }

    partial void OnRepositoryUrlChanged(string value)
    {
        if (_settings == null || _settings.ModRepositoryUrl == value) return;
        _settings.ModRepositoryUrl = value;
        _settings.Save();
    }

    /// <summary>
    /// Opens the repository's encrypted tester list (kept in the settings): its mods show, and install, in place of the
    /// public ones unless those are newer. Changing it reads the repository again.
    /// </summary>
    [ObservableProperty] public partial string TesterKey { get; set; }

    partial void OnTesterKeyChanged(string value)
    {
        if (_settings == null || _settings.ModTesterKey == value) return;
        _settings.ModTesterKey = value;
        _settings.Save();
        if (_fetched) _ = RefreshRepoAsync();
    }

    /// <summary>The _mods folder beside the game.</summary>
    public string LocalModsPath => GameMods.Folder(_gameFile) ?? "(no game open)";

    /// <summary>Whether the _mods folder is there yet.</summary>
    public bool HasModsFolder => GameMods.Folder(_gameFile) is { } f && Directory.Exists(f);

    /// <summary>The view came up: the installed mods are read again, and the repository the first time.</summary>
    public void Shown()
    {
        Rescan();
        if (!_fetched) _ = RefreshRepoAsync();
    }

    private bool Shows(ModItem m)
    {
        if (!string.IsNullOrWhiteSpace(SearchQuery) &&
            !(m.Name.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase) || m.Id.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase) ||
              m.Description.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase)))
            return false;
        return SelectedCategoryFilter switch
        {
            "Installed" => m.IsInstalled,
            "Updates" => m.HasUpdate,
            "Tester" => m.IsTester,
            "Widescreen" or "Scripts" or "Music" or "Images" or "Hi-res" or "Other" => m.Category.Contains(SelectedCategoryFilter, StringComparison.OrdinalIgnoreCase),
            _ => true,
        };
    }

    /// <summary>Merges the installed mods with the repository's into <see cref="Mods"/>, keeping the selection.</summary>
    private void Rescan()
    {
        string selected = SelectedMod?.Id;
        var installed = ModRepository.Scan(_gameFile).ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        var offered = (_index?.Mods ?? []).GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        // A tester version takes the public one's place unless the public one is newer (a tie goes to the tester one,
        // so a build can be tried before its version is raised).
        foreach (var t in _tester)
            if (!offered.TryGetValue(t.Id, out var pub) || !ModRepository.IsNewer(pub.Version, t.Version))
                offered[t.Id] = t;
        Mods.Clear();
        foreach (string id in installed.Keys.Union(offered.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            Mods.Add(new ModItem(this, installed.GetValueOrDefault(id), offered.GetValueOrDefault(id), _downloads.GetValueOrDefault(id)));
        OnPropertyChanged(nameof(FilteredMods));
        OnPropertyChanged(nameof(HasModsFolder));
        SelectedMod = Mods.FirstOrDefault(m => m.Id.Equals(selected, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A mod was switched on or off (its checkbox): written to its mod.json and shown in the game.</summary>
    internal void SetEnabled(ModItem mod, bool enabled)
    {
        if (mod.Folder == null) return;
        try
        {
            ModRepository.SetEnabled(mod.Folder, enabled);
            string others = enabled ? TurnOffOtherScales(mod.Id) : "";
            _game.ReloadMods();
            Status = $"{mod.Name} {(enabled ? "on" : "off")}{others}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"{mod.Name}: couldn't write its mod.json: {ex.Message}";
        }
    }

    /// <summary>
    /// Turns off, and unticks, the other scales of hi-res mod <paramref name="id"/>'s pack that are on
    /// (<see cref="ModRepository.TurnOffOtherScales"/>): switching a 2× copy on turns its 4× mod off, and the other way
    /// round. Gives what to add to the status line.
    /// </summary>
    private string TurnOffOtherScales(string id)
    {
        var off = ModRepository.TurnOffOtherScales(_gameFile, id);
        foreach (var m in off)
            Mods.FirstOrDefault(i => i.Id.Equals(m.Id, StringComparison.OrdinalIgnoreCase))?.TurnedOff();
        return off.Count == 0 ? "" : $", {string.Join(", ", off.Select(m => m.Name))} off";
    }

    private void SetTab(int index) => ActiveTabIndex = index;

    /// <summary>Opens the Settings tab.</summary>
    [RelayCommand]
    private void OpenSettings() => SetTab(1);

    /// <summary>Returns from Settings to the main Mods tab.</summary>
    [RelayCommand]
    private void BackToMain() => SetTab(0);

    [RelayCommand(CanExecute = nameof(CanFetch))]
    private Task RefreshRepo() => RefreshRepoAsync();

    private bool CanFetch() => !IsBusy;

    private async Task RefreshRepoAsync()
    {
        if (!Uri.TryCreate(RepositoryUrl, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http"))
        {
            Status = "The repository address isn't a web address (Settings)";
            return;
        }
        IsBusy = true;
        Status = $"Reading {url.Host}…";
        try
        {
            _index = await ModRepository.FetchAsync(Http, url, _cts.Token);
            _fetched = true;
            RepositoryName = _index.Name;
            Status = $"{_index.Name}: {_index.Mods.Count} mod{(_index.Mods.Count == 1 ? "" : "s")}{await FetchTesterAsync()}";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            Status = $"Couldn't read the repository: {ex.Message}";
            Log.Warn($"Mods: {url}: {ex.Message}");
        }
        finally { IsBusy = false; }
        if (!_disposed) Rescan();
    }

    /// <summary>Reads the repository's tester list when there's a key, and says what it found (for the status line).</summary>
    private async Task<string> FetchTesterAsync()
    {
        _tester = [];
        if (string.IsNullOrWhiteSpace(TesterKey)) return "";
        if (_index.Tester == null) return "; it has no tester mods";
        try
        {
            _tester = await ModRepository.FetchTesterAsync(Http, _index.Tester, TesterKey.Trim(), _cts.Token);
            return $", {_tester.Count} tester mod{(_tester.Count == 1 ? "" : "s")}";
        }
        catch (InvalidDataException) { return "; the tester key doesn't open its tester mods"; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Log.Warn($"Mods: {_index.Tester}: {ex.Message}");
            return $"; couldn't read its tester mods: {ex.Message}";
        }
    }

    /// <summary>Settings' Test: reads the repository and says what it offers.</summary>
    [RelayCommand]
    private Task TestRepoConnection() => RefreshRepoAsync();

    /// <summary>Settings' Default: back to MMUCS's own repository.</summary>
    [RelayCommand]
    private void ResetRepository() => RepositoryUrl = ModRepository.DefaultUrl;

    /// <summary>The install button: queues the picked mod's download.</summary>
    [RelayCommand(CanExecute = nameof(CanInstall))]
    private void InstallSelected()
    {
        if (SelectedMod is { } mod) Download(mod);
    }

    private bool CanInstall() => SelectedMod is { Offered: not null, Download: null };

    /// <summary>
    /// Queues <paramref name="mod"/>'s download from the repository (nothing if it's already queued). Up to
    /// <see cref="MaxDownloads"/> run at once; its list entry shows the progress, and the list is read again when it's done.
    /// </summary>
    internal void Download(ModItem mod)
    {
        if (_disposed || mod.Offered is not { } entry || _downloads.ContainsKey(mod.Id)) return;
        var download = new ModDownload(CancellationTokenSource.CreateLinkedTokenSource(_cts.Token));
        _downloads[mod.Id] = download;
        mod.Download = download;
        InstallSelectedCommand.NotifyCanExecuteChanged();
        _ = RunDownloadAsync(mod.Id, mod.Name, entry, download);
    }

    /// <summary>Stops <paramref name="mod"/>'s download, queued or under way.</summary>
    internal void CancelDownload(ModItem mod)
    {
        if (_downloads.TryGetValue(mod.Id, out var download)) download.Cancel();
    }

    private async Task RunDownloadAsync(string id, string name, ModRepository.Entry entry, ModDownload download)
    {
        bool slot = false;
        Status = $"{name} {entry.Version} queued";
        try
        {
            await _downloadSlots.WaitAsync(download.Token);
            slot = true;
            download.IsQueued = false;
            Status = $"Downloading {name} {entry.Version}…";
            await ModRepository.DownloadAsync(Http, entry, _gameFile, new Progress<double>(p => download.Progress = p),
                TesterKey?.Trim(), download.Token);
            Status = $"{name} {entry.Version} installed";
            _game.ReloadMods();
        }
        catch (OperationCanceledException) when (download.Token.IsCancellationRequested)
        {
            if (!_disposed) Status = $"{name}: download stopped";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            Status = $"Couldn't install {name}: {ex.Message}";
            Log.Warn($"Mods: {entry.Zip}: {ex.Message}");
        }
        finally
        {
            if (slot && !_disposed) _downloadSlots.Release();
            _downloads.Remove(id);
            download.Dispose();
        }
        if (_disposed) return;
        Rescan();
        // A hi-res mod that lands on turns its pack's other scales off, as ticking it would.
        if (Mods.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is { Installed.Enabled: true } landed)
            try
            {
                if (TurnOffOtherScales(landed.Id) is { Length: > 0 } others)
                {
                    _game.ReloadMods();
                    Status += others;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Status = $"{name}: couldn't turn its other scales off: {ex.Message}";
            }
        InstallSelectedCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Makes the _mods folder beside the game.</summary>
    [RelayCommand]
    private void CreateModsFolder()
    {
        try
        {
            Status = $"Made {ModRepository.CreateFolder(_gameFile)}";
            OnPropertyChanged(nameof(HasModsFolder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { Status = ex.Message; }
    }

    /// <summary>Reads the _mods folder again (after mods were copied in by hand).</summary>
    [RelayCommand]
    private void ReadFolder() { Rescan(); _game.ReloadMods(); Status = "Read the mods folder again"; }

    /// <summary>Back to the game.</summary>
    [RelayCommand]
    private void Close() => _game.ShowMods = false;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
        _downloadSlots.Dispose();
    }
}

/// <summary>A mod's download, queued or under way: what its list entry's bar and status show.</summary>
public sealed partial class ModDownload(CancellationTokenSource cts) : ObservableObject, IDisposable
{
    public CancellationToken Token { get; } = cts.Token;

    /// <summary>Waiting for a free slot.</summary>
    [ObservableProperty] public partial bool IsQueued { get; set; } = true;

    /// <summary>The share downloaded (0–1).</summary>
    [ObservableProperty] public partial double Progress { get; set; }

    public void Cancel() { try { cts.Cancel(); } catch (ObjectDisposedException) { } }

    public void Dispose() => cts.Dispose();
}

/// <summary>A mod in the Mods view: installed, offered by the repository, or both.</summary>
public sealed partial class ModItem : ObservableObject
{
    private readonly ModsViewModel _owner;
    private bool _enabled;
    private ModDownload _download;

    public ModItem(ModsViewModel owner, ModRepository.Installed installed, ModRepository.Entry offered, ModDownload download = null)
    {
        _owner = owner;
        Installed = installed;
        Offered = offered;
        Download = download;
        // A new mod being downloaded shows ticked: it'll be on when it lands.
        _enabled = installed?.Enabled ?? download != null;
    }

    /// <summary>Its download, while one is queued or under way.</summary>
    public ModDownload Download
    {
        get => _download;
        set
        {
            if (_download == value) return;
            _download?.PropertyChanged -= OnDownloadChanged;
            _download = value;
            value?.PropertyChanged += OnDownloadChanged;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsDownloading));
            OnPropertyChanged(nameof(InstallStatus));
        }
    }

    /// <summary>Whether a download is queued or under way, so its entry's bar shows.</summary>
    public bool IsDownloading => Download != null;

    private void OnDownloadChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e) => OnPropertyChanged(nameof(InstallStatus));

    public ModRepository.Installed Installed { get; }
    public ModRepository.Entry Offered { get; }

    public string Id => Installed?.Id ?? Offered.Id;
    public string Name => Offered?.Name ?? Installed.Name;
    public string Category => Offered?.Category ?? Installed.Category;
    public string Description => Offered?.Description is { Length: > 0 } d ? d : Installed?.Description ?? "";
    public string Folder => Installed?.Folder;
    public bool IsInstalled => Installed != null;
    /// <summary>Whether the version offered is a tester version, from the repository's encrypted tester list.</summary>
    public bool IsTester => Offered is { Tester: true };

    public bool HasUpdate => IsInstalled && Offered != null && ModRepository.IsNewer(Offered.Version, Installed.Version);

    /// <summary>The version installed, and the repository's when it's newer.</summary>
    public string Version => !IsInstalled ? Offered.Version : HasUpdate ? $"{Show(Installed.Version)} → {Offered.Version}" : Show(Installed.Version);

    private static string Show(string version) => string.IsNullOrEmpty(version) ? "—" : version;

    public string InstallStatus => Download is { } d ? d.IsQueued ? "Queued" : $"{d.Progress:0%}"
        : !IsInstalled ? IsTester ? "Tester" : "Available" : HasUpdate ? IsTester ? "Tester update" : "Update" : Offered == null ? "Local" : "Installed";

    /// <summary>What the install button says for it.</summary>
    public string InstallLabel => (!IsInstalled ? "Install" : HasUpdate ? "Update" : "Reinstall") + (IsTester ? " tester version" : "");

    /// <summary>The download's size, when the repository gives it.</summary>
    public string Size => Offered is { Size: > 0 } o ? o.Size >= 1 << 20 ? $"{o.Size / (double)(1 << 20):0.#} MB" : $"{Math.Max(1, o.Size / 1024)} KB" : "";

    /// <summary>
    /// On or off (its mod.json's "enabled"): switching writes it and shows it in the game.
    /// Ticking one that isn't installed downloads it (on when it lands); unticking it again stops that download.
    /// </summary>
    public bool IsEnabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            if (!IsInstalled)
            {
                if (Offered == null) return;
                _enabled = value;
                OnPropertyChanged();
                if (value) _owner.Download(this);
                else _owner.CancelDownload(this);
                return;
            }
            _enabled = value;
            OnPropertyChanged();
            _owner.SetEnabled(this, value);
        }
    }

    /// <summary>Shows it off, its mod.json already written (another scale of its pack was switched on).</summary>
    internal void TurnedOff()
    {
        if (!_enabled) return;
        _enabled = false;
        OnPropertyChanged(nameof(IsEnabled));
    }

    /// <summary>Whether its checkbox can be used: it's installed, or the repository offers it to download.</summary>
    public bool CanToggle => IsInstalled || Offered != null;
}
