using Avalonia.Controls;
using MMUCS.Desktop.Controls;

namespace MMUCS.Desktop.Views.ObjectImage;

/// <summary>The Object viewer's panels: its states above the preview.</summary>
public partial class ObjectViewerView : UserControl
{
    public ObjectViewerView()
    {
        InitializeComponent();
        _ = new SplitShare(Split, Splitter, 0, 2, columns: false, "ObjectStates", 0.35);
    }
}
