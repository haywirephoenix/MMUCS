using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using MMUCS.Core;
using MMUCS.Core.Diagnostics;

namespace MMUCS.Desktop.ViewModels;

/// <summary>Main window position/size, persisted with the layout.</summary>
public sealed class WindowPlacement
{
    public double X { get; set; } = double.NaN;
    public double Y { get; set; } = double.NaN;
    public double Width { get; set; } = double.NaN;
    public double Height { get; set; } = double.NaN;
    public bool Maximized { get; set; }
}

/// <summary>One panel of the main window: a tab in its column, shown or hidden from the Window menu.</summary>
public sealed partial class PanelItem(string id, string title) : ObservableObject
{
    public string Id { get; } = id;
    public string Title { get; } = title;

    [ObservableProperty] public partial bool IsShown { get; set; }

    /// <summary>Given new content while another tab of its column is in front (drawn as a dot on the tab).</summary>
    [ObservableProperty] public partial bool IsUpdated { get; set; }
}

/// <summary>
/// The main window's fixed arrangement: Blocks on the left, the Room and Script viewers as tabs in the
/// middle and the Inspector on the right (which has the Metadata, Costume / Object and Hex sections).
/// Panels don't move; the Window menu shows and hides them, and a column with nothing shown folds away.
/// </summary>
public sealed partial class PanelLayout : ObservableObject
{
    public const string BlocksId = "Blocks", RoomId = "Room", ScriptId = "Script", InspectorId = "Inspector";

    /// <summary>Each column's panels, in tab order.</summary>
    public static readonly string[] LeftIds = [BlocksId];
    public static readonly string[] CenterIds = [RoomId, ScriptId];
    public static readonly string[] RightIds = [InspectorId];
    public static readonly string[] PanelIds = [.. LeftIds, .. CenterIds, .. RightIds];

    /// <summary>Shown on first run and after Layout ▸ Reset.</summary>
    public static readonly string[] DefaultShown = [BlocksId, RoomId, ScriptId, InspectorId];

    public const double DefaultLeftWidth = 300, DefaultRightWidth = 400;

    /// <summary>The main window's layout, where the viewers keep their splitter positions (see Controls/SplitShare).</summary>
    public static PanelLayout Current { get; set; }

    public PanelLayout()
    {
        Blocks = Add(BlocksId, "Blocks");
        Room = Add(RoomId, "Room");
        Script = Add(ScriptId, "Script");
        Inspector = Add(InspectorId, "Inspector");
        Reset();
    }

    private readonly Dictionary<string, PanelItem> _panels = [];

    private PanelItem Add(string id, string title)
    {
        var p = new PanelItem(id, title);
        p.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PanelItem.IsShown)) OnShownChanged(p); };
        _panels[id] = p;
        return p;
    }

    public PanelItem Blocks { get; }
    public PanelItem Room { get; }
    public PanelItem Script { get; }
    public PanelItem Inspector { get; }

    public PanelItem this[string id] => id != null && _panels.TryGetValue(id, out var p) ? p : null;

    /// <summary>The tab in front in the left and middle columns (indices into <see cref="LeftIds"/> and <see cref="CenterIds"/>).</summary>
    [ObservableProperty] public partial int LeftIndex { get; set; }
    [ObservableProperty] public partial int CenterIndex { get; set; }

    /// <summary>The side columns' widths (pixels), kept across runs.</summary>
    [ObservableProperty] public partial double LeftWidth { get; set; } = DefaultLeftWidth;
    [ObservableProperty] public partial double RightWidth { get; set; } = DefaultRightWidth;

    /// <summary>Whether each column has anything shown (an empty column folds away).</summary>
    public bool IsLeftShown => LeftIds.Any(id => _panels[id].IsShown);
    public bool IsCenterShown => CenterIds.Any(id => _panels[id].IsShown);
    public bool IsRightShown => RightIds.Any(id => _panels[id].IsShown);

    /// <summary>Splitter positions inside the viewers (e.g. the Costume viewer's tabs over its preview), by name.</summary>
    public Dictionary<string, double> Sizes { get; } = [];

    public event Action SizesReset;

    partial void OnLeftIndexChanged(int value) => ClearUpdated(LeftIds, value);
    partial void OnCenterIndexChanged(int value) => ClearUpdated(CenterIds, value);

    private void ClearUpdated(string[] ids, int index)
    {
        if (index >= 0 && index < ids.Length)
        {
            _panels[ids[index]].IsUpdated = false;
        }
    }

    public bool IsShown(string id) => this[id]?.IsShown == true;

    /// <summary>Shows a panel and brings its tab to the front.</summary>
    public void Show(string id)
    {
        if (this[id] is not { } p)
        {
            return;
        }

        p.IsShown = true;
        Activate(id);
    }

    public void Hide(string id) => this[id]?.IsShown = false;

    public void Toggle(string id)
    {
        if (IsShown(id))
        {
            Hide(id);
        }
        else
        {
            Show(id);
        }
    }

    /// <summary>A panel's shortcut: hides it when it's in front, otherwise shows it and brings it forward.</summary>
    public void ToggleFront(string id)
    {
        if (IsFront(id))
        {
            Hide(id);
        }
        else
        {
            Show(id);
        }
    }

    /// <summary>Brings a shown panel's tab to the front (no-op when hidden).</summary>
    public void Activate(string id)
    {
        if (!IsShown(id))
        {
            return;
        }

        if (Array.IndexOf(LeftIds, id) is var l and >= 0)
        {
            LeftIndex = l;
        }
        else if (Array.IndexOf(CenterIds, id) is var c and >= 0)
        {
            CenterIndex = c;
        }
    }

    /// <summary>Whether a panel is shown with its tab in front.</summary>
    public bool IsFront(string id)
    {
        if (!IsShown(id))
        {
            return false;
        }

        if (Array.IndexOf(LeftIds, id) is var l and >= 0)
        {
            return LeftIndex == l;
        }

        if (Array.IndexOf(CenterIds, id) is var c and >= 0)
        {
            return CenterIndex == c;
        }

        return true; // alone in its column
    }

    /// <summary>Puts a dot on a panel's tab when it got new content while behind another tab.</summary>
    public void MarkUpdated(string id)
    {
        if (this[id] is { IsShown: true } p && !IsFront(id))
        {
            p.IsUpdated = true;
        }
    }

    private void OnShownChanged(PanelItem p)
    {
        if (!p.IsShown)
        {
            p.IsUpdated = false;
            // The tab in front was hidden: the first shown one of its column comes forward.
            if (Array.IndexOf(LeftIds, p.Id) == LeftIndex)
            {
                LeftIndex = FirstShown(LeftIds, LeftIndex);
            }
            else if (Array.IndexOf(CenterIds, p.Id) == CenterIndex)
            {
                CenterIndex = FirstShown(CenterIds, CenterIndex);
            }
        }
        else if (Array.IndexOf(LeftIds, p.Id) is var l and >= 0 && !_panels[LeftIds[LeftIndex]].IsShown)
        {
            LeftIndex = l;
        }
        else if (Array.IndexOf(CenterIds, p.Id) is var c and >= 0 && !_panels[CenterIds[CenterIndex]].IsShown)
        {
            CenterIndex = c;
        }

        OnPropertyChanged(nameof(IsLeftShown));
        OnPropertyChanged(nameof(IsCenterShown));
        OnPropertyChanged(nameof(IsRightShown));
    }

    private int FirstShown(string[] ids, int fallback)
    {
        for (int i = 0; i < ids.Length; i++)
        {
            if (_panels[ids[i]].IsShown)
            {
                return i;
            }
        }

        return fallback;
    }

    /// <summary>The default arrangement: the default panels shown, the default widths.</summary>
    public void Reset()
    {
        foreach (var p in _panels.Values)
        {
            p.IsShown = DefaultShown.Contains(p.Id);
        }

        LeftIndex = 0;
        CenterIndex = 0;
        LeftWidth = DefaultLeftWidth;
        RightWidth = DefaultRightWidth;
        Sizes.Clear();
        SizesReset?.Invoke();
    }

    // ── Saving ───────────────────────────────────────────────────────────────

    /// <summary>layout.json: the main window's placement, which panels are shown and the splitter positions.</summary>
    public sealed class LayoutFile
    {
        public int Version { get; set; }
        public WindowPlacement MainWindow { get; set; }
        public List<string> Shown { get; set; }
        public string Left { get; set; }
        public string Center { get; set; }
        public double LeftWidth { get; set; } = double.NaN;
        public double RightWidth { get; set; } = double.NaN;
        public Dictionary<string, double> Sizes { get; set; }
    }

    /// <summary>2: fixed panels. Files from the docking layouts (1) only give the window placement.</summary>
    public const int CurrentVersion = 2;

    private static string FilePath => Path.Combine(CorePaths.Root, "layout.json");
    private static string _lastWritten;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public LayoutFile Capture(WindowPlacement mainWindow) => new()
    {
        Version = CurrentVersion,
        MainWindow = mainWindow,
        Shown = [.. PanelIds.Where(IsShown)],
        Left = LeftIds[LeftIndex],
        Center = CenterIds[CenterIndex],
        LeftWidth = LeftWidth,
        RightWidth = RightWidth,
        Sizes = new Dictionary<string, double>(Sizes),
    };

    /// <summary>Applies a saved arrangement; anything missing or from an older file keeps the default.</summary>
    public void Apply(LayoutFile file)
    {
        if (file is not { Version: CurrentVersion })
        {
            return;
        }

        if (file.Shown != null)
        {
            foreach (var p in _panels.Values)
            {
                p.IsShown = file.Shown.Contains(p.Id);
            }
        }

        if (file.Left != null && Array.IndexOf(LeftIds, file.Left) is var l and >= 0 && IsShown(file.Left))
        {
            LeftIndex = l;
        }

        if (file.Center != null && Array.IndexOf(CenterIds, file.Center) is var c and >= 0 && IsShown(file.Center))
        {
            CenterIndex = c;
        }

        if (double.IsFinite(file.LeftWidth) && file.LeftWidth > 0)
        {
            LeftWidth = file.LeftWidth;
        }

        if (double.IsFinite(file.RightWidth) && file.RightWidth > 0)
        {
            RightWidth = file.RightWidth;
        }

        Sizes.Clear();
        foreach (var (k, v) in file.Sizes ?? [])
        {
            if (double.IsFinite(v) && v > 0)
            {
                Sizes[k] = v;
            }
        }
    }

    public void Save(WindowPlacement mainWindow)
    {
        try
        {
            string json = JsonSerializer.Serialize(Capture(mainWindow), JsonOptions);
            if (json == _lastWritten && File.Exists(FilePath))
            {
                return; // unchanged since the last write
            }

            Directory.CreateDirectory(CorePaths.Root);
            File.WriteAllText(FilePath, json);
            _lastWritten = json;
        }
        catch (Exception ex)
        {
            Log.Warn($"Layout could not be saved: {ex.Message}");
        }
    }

    public static LayoutFile Read()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<LayoutFile>(File.ReadAllText(FilePath), JsonOptions) : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Saved layout ignored: {ex.Message}");
            return null;
        }
    }
}
