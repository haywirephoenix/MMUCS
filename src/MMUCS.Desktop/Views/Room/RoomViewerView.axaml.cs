using System;
using System.ComponentModel;
using Avalonia.Controls;
using MMUCS.Desktop.Controls;
using MMUCS.Desktop.ViewModels;

namespace MMUCS.Desktop.Views.Room;

/// <summary>The Room viewer's panels: the preview with the Objects list beside it.</summary>
public partial class RoomViewerView : UserControl
{
    private readonly SplitShare _split;
    private RoomViewModel _vm;

    public RoomViewerView()
    {
        InitializeComponent();
        _split = new SplitShare(Split, Splitter, 0, 2, columns: true, "RoomObjects", 0.78);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _vm?.PropertyChanged -= OnVmChanged;
        _vm = DataContext as RoomViewModel;
        _vm?.PropertyChanged += OnVmChanged;
        ApplyObjectsPanel();
    }

    private void OnVmChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RoomViewModel.ShowObjectsPanel))
        {
            ApplyObjectsPanel();
        }
    }

    private void ApplyObjectsPanel() => _split.SetSecondHidden(_vm is { ShowObjectsPanel: false });
}
