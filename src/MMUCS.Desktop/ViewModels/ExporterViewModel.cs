using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core.Scumm;
using MMUCS.Desktop.Services;

namespace MMUCS.Desktop.ViewModels;

public enum ExportStep { Start = 0, Customize = 1, Path = 2, Process = 3, Complete = 4 }

public sealed record CostumeChoice(ScummBlock Block, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class StepItem(ExportStep step, string title) : ObservableObject
{
    public ExportStep Step { get; } = step;
    public string Title { get; } = title;
    [ObservableProperty] public partial bool IsCurrent { get; set; }
}

/// <summary>
/// Export wizard (port of the Godot ExporterContent): choose content → tune costume shading on a
/// live preview → pick a folder → run with progress/cancel → summary.
/// </summary>
public sealed partial class ExporterViewModel : ObservableObject
{
    private readonly ScummBlock _root;
    private readonly string _gameFile;
    private readonly AppSettings _settings;
    private CancellationTokenSource _cts;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanGoNext))] public partial ExportStep Step { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanGoNext))] public partial bool ExportBackgrounds { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanGoNext))] public partial bool ExportObjects { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanGoNext))] public partial bool ExportCostumes { get; set; }
    [ObservableProperty] public partial bool AllBackgroundPalettes { get; set; }
    [ObservableProperty] public partial bool ExportSheets { get; set; }

    /// <summary>Sheets are of costumes' cels and objects' images: there's nothing to put on one without them.</summary>
    public bool CanExportSheets => ExportObjects || ExportCostumes;

    partial void OnExportObjectsChanged(bool value) => OnPropertyChanged(nameof(CanExportSheets));
    partial void OnExportCostumesChanged(bool value) => OnPropertyChanged(nameof(CanExportSheets));
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanGoNext))] public partial bool ExportScripts { get; set; }
    [ObservableProperty] public partial bool ScriptOffsets { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanGoNext))] public partial bool ExportRoomData { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanGoNext))] public partial bool ExportCutscenes { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanGoNext))] public partial bool ExportAudio { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanGoNext))] public partial bool ExportFonts { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanGoNext))] public partial string OutputFolder { get; set; }

    [ObservableProperty] public partial CostumeChoice SelectedCostume { get; set; }
    [ObservableProperty] public partial double ProgressValue { get; set; }
    [ObservableProperty] public partial double ProgressMaximum { get; set; } = 1;
    [ObservableProperty] public partial string ProgressText { get; set; }
    [ObservableProperty] public partial string CurrentItem { get; set; }
    [ObservableProperty] public partial string SummaryText { get; set; }
    [ObservableProperty] public partial bool HasFailures { get; set; }

    public string SurveyText { get; }
    public IReadOnlyList<StepItem> Steps { get; } =
    [
        new StepItem(ExportStep.Start, "1  Content") { IsCurrent = true },
        new StepItem(ExportStep.Customize, "2  Costume shading"),
        new StepItem(ExportStep.Path, "3  Destination"),
        new StepItem(ExportStep.Process, "4  Export"),
        new StepItem(ExportStep.Complete, "5  Done"),
    ];

    /// <summary>Costume preview reuses the viewer's model (shader options, palette, cel list).</summary>
    public AkosViewModel Preview { get; } = new();
    public ObservableCollection<CostumeChoice> Costumes { get; } = [];

    public ExporterViewModel(ScummBlock root, string gameFile, AppSettings settings)
    {
        _root = root;
        _gameFile = gameFile;
        _settings = settings;

        ExportBackgrounds = settings.ExportBackgrounds;
        ExportObjects = settings.ExportObjects;
        ExportCostumes = settings.ExportCostumes;
        ExportSheets = settings.ExportSheets;
        AllBackgroundPalettes = settings.ExportAllBackgroundPalettes;
        ExportScripts = settings.ExportScripts;
        ScriptOffsets = settings.ExportScriptOffsets;
        ExportRoomData = settings.ExportRoomData;
        CutsceneCount = MMUCS.Core.Smush.SmushVideo.FindAll(gameFile).Count;
        ExportCutscenes = settings.ExportCutscenes && CutsceneCount > 0;
        BundleCount = MMUCS.Core.GameFiles.Find(gameFile, ".bun").Count;
        ExportAudio = settings.ExportAudio && BundleCount > 0;
        FontCount = MMUCS.Core.GameFiles.Find(gameFile, ".nut").Count;
        ExportFonts = settings.ExportFonts && FontCount > 0;
        OutputFolder = settings.LastExportFolder;

        Preview.AlphaEnabled = settings.CelAlphaEnabled;
        Preview.ShadowColorEnabled = settings.CelShadowColorEnabled;
        Preview.ShadowAmount = settings.CelShadowAmount;
        Preview.LinearFilter = settings.CelLinearFilter;

        var (rooms, objects, costumes, scripts) = ScummExporters.Survey(root);
        SurveyText = $"{rooms} rooms · {objects} objects · {costumes} costumes · {scripts:N0} scripts · {CutsceneCount} cutscenes · {BundleCount} audio bundles · {FontCount} fonts in the loaded project";

        foreach (var lflf in root.FindChildrenRecursive(ScummTag.LFLF))
        {
            RoomModel.TryCreate(lflf, out var room);
            string roomLabel = room == null ? "?" : room.RoomNo > 0 ? $"{room.RoomNo}. {room.Name}" : $"@0x{room.Room.Offset:X8}";
            foreach (var akos in lflf.Children.Where(c => c.Tag == ScummTag.AKOS))
            {
                Costumes.Add(new CostumeChoice(akos, $"{roomLabel}  —  AKOS @0x{akos.Offset:X8}"));
            }
        }
    }

    /// <summary>The .san cutscenes found beside the game or in its resource folder.</summary>
    public int CutsceneCount { get; }
    public bool HasCutscenes => CutsceneCount > 0;
    /// <summary>The .bun music and speech bundles found beside the game or in its resource folder.</summary>
    public int BundleCount { get; }
    public bool HasAudio => BundleCount > 0;
    /// <summary>The .nut fonts found beside the game or in its resource folder.</summary>
    public int FontCount { get; }
    public bool HasFonts => FontCount > 0;

    public bool IsStart => Step == ExportStep.Start;
    public bool IsCustomize => Step == ExportStep.Customize;
    public bool IsPath => Step == ExportStep.Path;
    public bool IsProcess => Step == ExportStep.Process;
    public bool IsComplete => Step == ExportStep.Complete;
    public bool IsRunning => Step == ExportStep.Process;
    public bool ShowBack => Step is ExportStep.Customize or ExportStep.Path;
    public bool ShowNext => Step is ExportStep.Start or ExportStep.Customize or ExportStep.Path;
    public string NextLabel => Step == ExportStep.Path ? "Export" : "Next";

    public bool CanGoNext => Step switch
    {
        ExportStep.Start => ExportBackgrounds || ExportObjects || ExportCostumes || ExportScripts || ExportRoomData || ExportCutscenes || ExportAudio || ExportFonts,
        ExportStep.Customize => true,
        ExportStep.Path => !string.IsNullOrWhiteSpace(OutputFolder),
        _ => false,
    };

    partial void OnStepChanged(ExportStep value)
    {
        foreach (var name in new[] { nameof(IsStart), nameof(IsCustomize), nameof(IsPath), nameof(IsProcess),
                     nameof(IsComplete), nameof(IsRunning), nameof(ShowBack), nameof(ShowNext), nameof(NextLabel) })
            OnPropertyChanged(name);

        foreach (var s in Steps) s.IsCurrent = s.Step == value;

        if (value == ExportStep.Customize && SelectedCostume == null)
            SelectedCostume = Costumes.FirstOrDefault();
        if (value != ExportStep.Customize)
            Preview.Stop();
    }

    partial void OnSelectedCostumeChanged(CostumeChoice value)
    {
        if (value != null) _ = Preview.LoadAsync(value.Block);
    }

    [RelayCommand]
    private async Task NextAsync()
    {
        if (!CanGoNext)
        {
            return;
        }

        switch (Step)
        {
            case ExportStep.Start:
                // Shading only affects costumes, so skip that step when they aren't exported.
                Step = ExportCostumes ? ExportStep.Customize : ExportStep.Path;
                break;
            case ExportStep.Customize:
                Step = ExportStep.Path;
                break;
            case ExportStep.Path:
                await RunAsync();
                break;
        }
    }

    [RelayCommand]
    private void Back()
    {
        Step = Step switch
        {
            ExportStep.Customize => ExportStep.Start,
            ExportStep.Path => ExportCostumes ? ExportStep.Customize : ExportStep.Start,
            _ => Step,
        };
    }

    [RelayCommand]
    private void Restart() => Step = ExportStep.Start;

    [RelayCommand]
    public void Cancel() => _cts?.Cancel();

    private async Task RunAsync()
    {
        SaveSettings();
        Step = ExportStep.Process;
        ProgressValue = 0;
        ProgressMaximum = 1;
        ProgressText = "Preparing…";
        CurrentItem = null;

        var options = new ExportOptions
        {
            Backgrounds = ExportBackgrounds,
            Objects = ExportObjects,
            Costumes = ExportCostumes,
            Sheets = ExportSheets,
            AllBackgroundPalettes = AllBackgroundPalettes,
            Scripts = ExportScripts,
            ScriptOffsets = ScriptOffsets,
            RoomData = ExportRoomData,
            Cutscenes = ExportCutscenes,
            Audio = ExportAudio,
            Fonts = ExportFonts,
            GameFile = _gameFile,
            CelConfig = new CelExportConfig
            {
                AlphaEnabled = Preview.AlphaEnabled,
                ShadowColorEnabled = Preview.ShadowColorEnabled,
                ShadowAmount = (float)Preview.ShadowAmount,
                UseLinearFilter = Preview.LinearFilter,
            },
        };

        _cts = new CancellationTokenSource();
        // Progress<T> captures the UI context, so reports arrive on the UI thread.
        var progress = new Progress<ExportProgress>(p =>
        {
            ProgressMaximum = Math.Max(1, p.Total);
            ProgressValue = p.Done;
            ProgressText = $"{p.Done:N0} / {p.Total:N0}";
            CurrentItem = p.Current;
        });

        var summary = await Task.Run(() =>
            ScummExporters.ExportProjectAsync(_root, OutputFolder, options, progress, _cts.Token));

        HasFailures = summary.Failures > 0;
        string verb = summary.Cancelled ? "Cancelled after writing" : "Wrote";
        SummaryText = $"{verb} {summary.FilesWritten:N0} files in {summary.Elapsed.TotalSeconds:0.0} s." +
                      (summary.Failures > 0 ? $"\n{summary.Failures:N0} items failed (see the debug log)." : "");
        Step = ExportStep.Complete;
    }

    public void SaveSettings()
    {
        _settings.ExportBackgrounds = ExportBackgrounds;
        _settings.ExportObjects = ExportObjects;
        _settings.ExportCostumes = ExportCostumes;
        _settings.ExportSheets = ExportSheets;
        _settings.ExportAllBackgroundPalettes = AllBackgroundPalettes;
        _settings.ExportScripts = ExportScripts;
        _settings.ExportScriptOffsets = ScriptOffsets;
        _settings.ExportRoomData = ExportRoomData;
        _settings.ExportCutscenes = ExportCutscenes;
        _settings.ExportAudio = ExportAudio;
        _settings.ExportFonts = ExportFonts;
        _settings.LastExportFolder = OutputFolder;
        _settings.CelAlphaEnabled = Preview.AlphaEnabled;
        _settings.CelShadowColorEnabled = Preview.ShadowColorEnabled;
        _settings.CelShadowAmount = Preview.ShadowAmount;
        _settings.CelLinearFilter = Preview.LinearFilter;
        _settings.Save();
    }
}
