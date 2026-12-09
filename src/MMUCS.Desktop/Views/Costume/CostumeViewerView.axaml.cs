using Avalonia.Controls;
using MMUCS.Desktop.Controls;

namespace MMUCS.Desktop.Views.Costume;

/// <summary>The Costume viewer's panels: its lists as tabs over the preview.</summary>
public partial class CostumeViewerView : UserControl
{
    public CostumeViewerView()
    {
        InitializeComponent();
        _ = new SplitShare(Split, Splitter, 0, 2, columns: false, "CostumeLists", 0.48);
    }
}
