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
/// One upscaler as the Modding Tools offer it (<see cref="NeuralUpscaler"/>: Real-ESRGAN, Real-CUGAN, waifu2x, or MMUCS's
/// built-in xBRZ and Trace, which have nothing to install),
/// shared by every tool that upscales: its program (the one chosen, the installed copy, or one on the PATH), the models
/// beside it, Install, which fetches its portable build, and Get, which fetches a ready-made model, both with the window's
/// progress and Cancel. Which model a tool runs is the tool's (<see cref="ModelUpscaleViewModel"/>). The program chosen is
/// kept through <paramref name="program"/>.
/// </summary>
public sealed partial class NeuralUpscalerViewModel : ObservableObject
{
    private readonly ModdingToolsViewModel _parent;
    private readonly Func<string> _savedProgram;
    private readonly Action<string> _saveProgram;

    internal NeuralUpscalerViewModel(ModdingToolsViewModel parent, NeuralUpscaler upscaler, (Func<string> Get, Action<string> Set) program)
    {
        _parent = parent;
        Upscaler = upscaler;
        (_savedProgram, _saveProgram) = program;
        Refresh();
    }

    public NeuralUpscaler Upscaler { get; }

    public string Title => Upscaler.Title;

    public override string ToString() => Upscaler.ToString();

    /// <summary>A model was fetched (its name): the tool that asked picks it.</summary>
    public event Action<string> ModelFetched;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgram), nameof(Status))]
    public partial string Program { get; set; }

    [ObservableProperty] public partial IReadOnlyList<UpscaleModel> Models { get; set; } = [];

    public bool HasProgram => Program != null;

    /// <summary>Whether it's part of MMUCS: no program to install or choose.</summary>
    public bool IsBuiltIn => Upscaler.IsBuiltIn;

    /// <summary>Whether it's a program of its own, installed or chosen.</summary>
    public bool IsExternal => !Upscaler.IsBuiltIn;

    public string Status => IsBuiltIn ? "Part of MMUCS, run on the CPU: nothing to install. xBRZ rounds pixel art's edges; Trace redraws it as smooth shapes."
        : Program == null
        ? Upscaler.DownloadUrl() == null
            ? $"{Title} has builds for Windows, Linux and macOS only."
            : Upscaler.InstallNote
        : $"Installed: {Program}";

    public bool CanInstall => _parent.IsIdle && Upscaler.DownloadUrl() != null;

    [ObservableProperty] public partial string InstallSummary { get; set; }

    /// <summary>Ready-made models it can fetch that aren't beside its program yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMissingModels), nameof(CanGetModel))]
    public partial IReadOnlyList<ExtraModel> MissingModels { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGetModel))]
    public partial ExtraModel SelectedMissing { get; set; }

    public bool HasMissingModels => MissingModels.Count > 0;
    public bool CanGetModel => _parent.IsIdle && Program != null && SelectedMissing != null;

    /// <summary>Looks for the program again (the one chosen, the installed copy, one on the PATH) and its models.</summary>
    public void Refresh()
    {
        Program = Upscaler.Find(_savedProgram());
        Models = Program == null ? [] : Upscaler.Models(Program);
        MissingModels = Program == null ? [] : [.. Upscaler.ExtraModels.Where(m => !Upscaler.HasModel(Program, m))];
        SelectedMissing = Utils.SelectByPriority(MissingModels);
    }

    /// <summary>Uses a program the user picked (its models beside it).</summary>
    public void ChooseProgram(string file)
    {
        _saveProgram(file);
        Refresh();
    }

    /// <summary>The parent's busy state changed.</summary>
    internal void BusyChanged()
    {
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanGetModel));
    }

    private static HttpClient Http()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MMUCS");
        return http;
    }

    /// <summary>Fetches the model chosen from <see cref="MissingModels"/> beside the program.</summary>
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
            using var http = Http();
            await Upscaler.InstallModelAsync(http, Program, model, progress, cts.Token);
            Refresh();
            InstallSummary = $"Fetched {model.Name}. It's its author's, under their own licence.";
            ModelFetched?.Invoke(model.Name);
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
            using var http = Http();
            await Upscaler.InstallAsync(http, progress, cts.Token);
            _saveProgram(null);
            Refresh();
            InstallSummary = Program == null ? "Installed, but its program wasn't found." : $"Installed, with {Models.Count} model{(Models.Count == 1 ? "" : "s")}.";
        }
        catch (OperationCanceledException) { InstallSummary = "Cancelled."; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            InstallSummary = $"Couldn't install: {ex.Message}";
        }
        finally { _parent.End(); }
    }
}
