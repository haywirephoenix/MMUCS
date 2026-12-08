using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core.Imaging.Upscaling;

namespace MMUCS.Desktop.ViewModels;

/// <summary>
/// One neural upscaler as the SVG cels tool offers it (<see cref="NeuralUpscaler"/>: Real-ESRGAN or Real-CUGAN): its program
/// (the one chosen, the installed copy, or one on the PATH), its models and the one chosen, and Install, which fetches its
/// portable build with the Modding Tools window's progress and Cancel. The program and model chosen are kept through
/// <paramref name="program"/> and <paramref name="model"/>.
/// </summary>
public sealed partial class NeuralUpscalerViewModel : ObservableObject
{
    private readonly ModdingToolsViewModel _parent;
    private readonly Func<string> _savedProgram;
    private readonly Action<string> _saveProgram;
    private readonly Action<string> _saveModel;
    private readonly string _defaultModel;
    private bool _ready;

    internal NeuralUpscalerViewModel(ModdingToolsViewModel parent, NeuralUpscaler upscaler, string defaultModel,
                                     (Func<string> Get, Action<string> Set) program, (Func<string> Get, Action<string> Set) model)
    {
        _parent = parent;
        Upscaler = upscaler;
        _defaultModel = defaultModel;
        (_savedProgram, _saveProgram) = program;
        _saveModel = model.Set;
        Refresh();
        Model = Models.FirstOrDefault(m => m.Name == model.Get()) ?? Model;
        _ready = true;
    }

    public NeuralUpscaler Upscaler { get; }

    public string Title => Upscaler.Title;

    /// <summary>A setting changed that changes the picture (the model, or the program).</summary>
    public event Action Changed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgram), nameof(Status), nameof(IsReady))]
    public partial string Program { get; set; }

    [ObservableProperty] public partial IReadOnlyList<UpscaleModel> Models { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    public partial UpscaleModel Model { get; set; }

    public bool HasProgram => Program != null;

    /// <summary>Whether it can run: a program, and a model chosen.</summary>
    public bool IsReady => Program != null && Model != null;

    /// <summary>The scale it's run at: the model's (4 where it has that).</summary>
    public int Scale => Model?.PreferredScale ?? 4;

    public string Status => Program == null
        ? Upscaler.DownloadUrl() == null
            ? $"{Title} has builds for Windows, Linux and macOS only."
            : $"Not installed. Install fetches its portable build ({Upscaler.Release}, {Upscaler.DownloadSize}, from its GitHub release) into {Upscaler.InstallFolder}. It runs on the GPU through Vulkan."
        : $"Installed: {Program}";

    public bool CanInstall => _parent.IsIdle && Upscaler.DownloadUrl() != null;

    [ObservableProperty] public partial string InstallSummary { get; set; }

    partial void OnModelChanged(UpscaleModel value)
    {
        if (!_ready) return;
        _saveModel(value?.Name);
        Changed?.Invoke();
    }

    /// <summary>Looks for the program again (the one chosen, the installed copy, one on the PATH) and its models.</summary>
    public void Refresh()
    {
        Program = Upscaler.Find(_savedProgram());
        var previous = Model?.Name;
        bool ready = _ready;
        _ready = false;
        Models = Program == null ? [] : Upscaler.Models(Program);
        MissingModels = Program == null ? [] : [.. Upscaler.ExtraModels.Where(m => !Upscaler.HasModel(Program, m))];
        SelectedMissing = MissingModels.FirstOrDefault();
        Model = Models.FirstOrDefault(m => m.Name == previous) ?? Models.FirstOrDefault(m => m.Name == _defaultModel) ?? Models.FirstOrDefault();
        _ready = ready;
    }

    /// <summary>Uses a program the user picked (its models beside it).</summary>
    public void ChooseProgram(string file)
    {
        _saveProgram(file);
        Refresh();
        Changed?.Invoke();
    }

    /// <summary>The parent's busy state changed.</summary>
    internal void BusyChanged()
    {
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanGetModel));
    }

    /// <summary>Ready-made models it can fetch that aren't beside its program yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMissingModels), nameof(CanGetModel))]
    public partial IReadOnlyList<ExtraModel> MissingModels { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGetModel))]
    public partial ExtraModel SelectedMissing { get; set; }

    public bool HasMissingModels => MissingModels.Count > 0;
    public bool CanGetModel => _parent.IsIdle && Program != null && SelectedMissing != null;

    /// <summary>Fetches the model chosen from <see cref="MissingModels"/> beside the program, and picks it.</summary>
    [RelayCommand]
    public async Task GetModelAsync()
    {
        if (!CanGetModel) return;
        var model = SelectedMissing;
        using var cts = _parent.Begin(indeterminate: true);
        _parent.ProgressText = $"Fetching {model.Name}…";
        var progress = new Progress<(long Done, long? Total)>(p =>
            _parent.ProgressText = $"Fetching {model.Name}… {p.Done / 1048576.0:0.0} MB of about {model.Size}");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("MMUCS");
            await Upscaler.InstallModelAsync(http, Program, model, progress, cts.Token);
            Refresh();
            Model = Models.FirstOrDefault(m => m.Name == model.Name) ?? Model;
            InstallSummary = $"Fetched {model.Name}. It's its author's, under their own licence.";
        }
        catch (OperationCanceledException) { InstallSummary = "Cancelled."; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            InstallSummary = $"Couldn't fetch {model.Name}: {ex.Message}";
        }
        finally { _parent.End(); }
    }

    [RelayCommand]
    public async Task InstallAsync()
    {
        if (!CanInstall) return;
        using var cts = _parent.Begin(indeterminate: true);
        _parent.ProgressText = $"Fetching {Title}…";
        var progress = new Progress<(long Done, long? Total)>(p =>
        {
            if (p.Total is long total)
            {
                _parent.ProgressIndeterminate = false;
                _parent.ProgressMaximum = total;
                _parent.ProgressValue = p.Done;
            }
            _parent.ProgressText = $"Fetching {Title}… {p.Done / 1048576.0:0.0} MB" + (p.Total is long t ? $" of {t / 1048576.0:0.0} MB" : "");
        });
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("MMUCS");
            await Upscaler.InstallAsync(http, progress, cts.Token);
            _saveProgram(null);
            Refresh();
            InstallSummary = Program == null ? "Installed, but its program wasn't found." : $"Installed, with {Models.Count} model{(Models.Count == 1 ? "" : "s")}.";
            Changed?.Invoke();
        }
        catch (OperationCanceledException) { InstallSummary = "Cancelled."; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            InstallSummary = $"Couldn't install: {ex.Message}";
        }
        finally { _parent.End(); }
    }
}
