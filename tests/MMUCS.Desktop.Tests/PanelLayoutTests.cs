using MMUCS.Desktop.ViewModels;
using Xunit;

namespace MMUCS.Desktop.Tests;

/// <summary>The main window's fixed panels: shown and hidden from the Window menu, saved between runs.</summary>
public class PanelLayoutTests
{
    [Fact]
    public void Default_shows_blocks_the_room_and_script_viewers_and_the_inspector()
    {
        var layout = new PanelLayout();
        foreach (var id in PanelLayout.PanelIds)
            Assert.Equal(System.Array.IndexOf(PanelLayout.DefaultShown, id) >= 0, layout.IsShown(id));
        Assert.True(layout.IsFront(PanelLayout.BlocksId));
        Assert.True(layout.IsFront(PanelLayout.RoomId));
    }

    [Fact]
    public void Hiding_the_tab_in_front_brings_back_another_and_showing_one_brings_it_forward()
    {
        var layout = new PanelLayout();
        layout.Toggle(PanelLayout.RoomId);
        Assert.False(layout.IsShown(PanelLayout.RoomId));
        Assert.True(layout.IsFront(PanelLayout.ScriptId));
        layout.Show(PanelLayout.RoomId);
        Assert.True(layout.IsFront(PanelLayout.RoomId));
    }

    [Fact]
    public void A_shortcut_brings_a_tab_forward_then_hides_it_and_toggles_the_inspector()
    {
        var layout = new PanelLayout();
        layout.ToggleFront(PanelLayout.ScriptId); // behind Room: comes forward
        Assert.True(layout.IsFront(PanelLayout.ScriptId));
        layout.ToggleFront(PanelLayout.ScriptId); // in front: hidden, Room comes back
        Assert.False(layout.IsShown(PanelLayout.ScriptId));
        Assert.True(layout.IsFront(PanelLayout.RoomId));
        layout.ToggleFront(PanelLayout.ScriptId); // hidden: shown in front
        Assert.True(layout.IsFront(PanelLayout.ScriptId));

        layout.ToggleFront(PanelLayout.InspectorId);
        Assert.False(layout.IsRightShown);
        layout.ToggleFront(PanelLayout.InspectorId);
        Assert.True(layout.IsRightShown);
    }

    [Fact]
    public void Inspector_sections_and_unknown_ids_are_not_panels()
    {
        var layout = new PanelLayout();
        foreach (var id in new[] { "Costume", "Object", "Metadata", "Hex", null })
        {
            Assert.False(layout.IsShown(id));
            layout.Show(id);
            layout.Activate(id);
        }
        Assert.True(layout.IsFront(PanelLayout.RoomId));
    }

    [Fact]
    public void A_column_with_nothing_shown_folds_away()
    {
        var layout = new PanelLayout();
        layout.Hide(PanelLayout.BlocksId);
        Assert.False(layout.IsLeftShown);
        layout.Hide(PanelLayout.InspectorId);
        Assert.False(layout.IsRightShown);
        layout.Show(PanelLayout.BlocksId);
        Assert.True(layout.IsLeftShown);
        layout.Hide(PanelLayout.RoomId);
        layout.Hide(PanelLayout.ScriptId);
        Assert.False(layout.IsCenterShown);
    }

    [Fact]
    public void A_tab_behind_another_gets_a_dot_until_it_comes_forward()
    {
        var layout = new PanelLayout();
        layout.MarkUpdated(PanelLayout.ScriptId);
        Assert.True(layout.Script.IsUpdated);
        layout.MarkUpdated(PanelLayout.RoomId); // in front: no dot
        Assert.False(layout.Room.IsUpdated);
        layout.Activate(PanelLayout.ScriptId);
        Assert.False(layout.Script.IsUpdated);
    }

    [Fact]
    public void Saved_layout_comes_back_and_reset_restores_the_default()
    {
        var layout = new PanelLayout();
        layout.Hide(PanelLayout.InspectorId);
        layout.Activate(PanelLayout.ScriptId);
        layout.LeftWidth = 222;
        layout.Sizes["CostumeLists"] = 0.3;
        var json = System.Text.Json.JsonSerializer.Serialize(layout.Capture(new WindowPlacement { Width = 1000, Height = 700 }),
            new System.Text.Json.JsonSerializerOptions { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });
        var file = System.Text.Json.JsonSerializer.Deserialize<PanelLayout.LayoutFile>(json,
            new System.Text.Json.JsonSerializerOptions { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });

        var restored = new PanelLayout();
        restored.Apply(file);
        Assert.False(restored.IsShown(PanelLayout.InspectorId));
        Assert.False(restored.IsRightShown);
        Assert.True(restored.IsFront(PanelLayout.ScriptId));
        Assert.Equal(222, restored.LeftWidth);
        Assert.Equal(0.3, restored.Sizes["CostumeLists"]);

        restored.Reset();
        Assert.True(restored.IsShown(PanelLayout.InspectorId));
        Assert.True(restored.IsFront(PanelLayout.RoomId));
        Assert.Equal(PanelLayout.DefaultLeftWidth, restored.LeftWidth);
        Assert.Empty(restored.Sizes);
    }

    [Fact]
    public void A_layout_with_panels_that_moved_to_the_inspector_still_loads()
    {
        const string saved = """{ "Version": 2, "Shown": [ "Blocks", "Hex", "Room", "Costume" ], "Left": "Hex", "Center": "Costume" }""";
        var layout = new PanelLayout();
        layout.Apply(System.Text.Json.JsonSerializer.Deserialize<PanelLayout.LayoutFile>(saved));
        Assert.True(layout.IsFront(PanelLayout.BlocksId));
        Assert.True(layout.IsFront(PanelLayout.RoomId));
        Assert.False(layout.IsShown(PanelLayout.ScriptId));
        Assert.False(layout.IsShown(PanelLayout.InspectorId));
    }

    [Fact]
    public void A_docking_layout_file_keeps_only_the_window_placement()
    {
        const string old = """{ "Version": 1, "MainWindow": { "X": 10, "Y": 20, "Width": 1200, "Height": 800, "Maximized": false }, "Root": { "Kind": "split" } }""";
        var file = System.Text.Json.JsonSerializer.Deserialize<PanelLayout.LayoutFile>(old);
        Assert.Equal(1200, file.MainWindow.Width);

        var layout = new PanelLayout();
        layout.Apply(file);
        foreach (var id in PanelLayout.PanelIds)
            Assert.Equal(System.Array.IndexOf(PanelLayout.DefaultShown, id) >= 0, layout.IsShown(id));
    }
}
