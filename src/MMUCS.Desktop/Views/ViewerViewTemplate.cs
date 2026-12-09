using System;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.VisualTree;
using MMUCS.Desktop.ViewModels;
using MMUCS.Desktop.Views.Costume;
using MMUCS.Desktop.Views.ObjectImage;
using MMUCS.Desktop.Views.Room;

namespace MMUCS.Desktop.Views;

/// <summary>
/// Shows the Costume and Object viewers (in their tabs and in the Inspector) with one long-lived view
/// each, so the viewer's scroll, zoom and tabs are kept when it moves between the two or its tab comes
/// forward again.
/// </summary>
public sealed class ViewerViewTemplate : IDataTemplate
{
    private static readonly ConditionalWeakTable<object, Control> Views = [];

    private static Control Create(object data) => data switch
    {
        AkosViewModel akos => new CostumeViewerView { DataContext = akos },
        ObjectImageViewModel obj => new ObjectViewerView { DataContext = obj },
        RoomViewModel room => new RoomViewerView { DataContext = room },
        _ => null,
    };

    public bool Match(object data) => data is AkosViewModel or ObjectImageViewModel or RoomViewModel;

    /// <summary>A new host each time; the shared view moves into whichever host is on screen.</summary>
    public Control Build(object param) => Match(param) ? new ViewerViewHost(Views.GetValue(param, Create)) : null;
}

/// <summary>
/// Holds a viewer's shared view while it's on screen. A view can only be in one tree, so the host
/// attached last takes it from the one that had it.
/// </summary>
internal sealed class ViewerViewHost(Control view) : Decorator
{
    private readonly Control _view = view;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Take the view after this attach pass ends: moving a subtree mid-attach isn't safe.
        Avalonia.Threading.Dispatcher.UIThread.Post(TryTake);
    }

    private void TryTake()
    {
        if (ReferenceEquals(Child, _view) || TopLevel.GetTopLevel(this) == null)
        {
            return;
        }

        if (_view.GetVisualParent() is ViewerViewHost previous)
        {
            previous.Child = null;
        }
        else if (_view.GetVisualParent() is ContentPresenter presenter)
        {
            presenter.Content = null;
        }

        if (_view.GetVisualParent() == null && _view.Parent == null)
        {
            Child = _view;
        }
    }
}
