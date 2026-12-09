using Avalonia.Controls;
using MMUCS.Desktop.ViewModels;

namespace MMUCS.Desktop.Controls;

/// <summary>
/// Two grid rows (or columns) either side of a splitter, sharing the space by proportion: the first one's
/// share is kept in <see cref="PanelLayout.Sizes"/> under <paramref name="key"/>, so a viewer's split
/// stays where it was put across runs, and goes back to <paramref name="defaultShare"/> on Layout ▸ Reset.
/// </summary>
public sealed class SplitShare
{
    private readonly Grid _grid;
    private readonly int _first, _second;
    private readonly bool _columns;
    private readonly GridSplitter _splitter;
    private readonly string _key;
    private readonly double _defaultShare;
    private bool _secondHidden;

    public SplitShare(Grid grid, GridSplitter splitter, int first, int second, bool columns, string key, double defaultShare)
    {
        _grid = grid;
        _splitter = splitter;
        _first = first;
        _second = second;
        _columns = columns;
        _key = key;
        _defaultShare = defaultShare;
        splitter.DragCompleted += (_, _) => Remember();
        if (PanelLayout.Current is { } layout)
        {
            layout.SizesReset += Apply;
        }

        Apply();
    }

    private double Share => PanelLayout.Current?.Sizes.TryGetValue(_key, out var v) == true && v is > 0 and < 1 ? v : _defaultShare;

    /// <summary>Hides the second part (its row or column takes no space) or shows it again at its share.</summary>
    public void SetSecondHidden(bool hidden)
    {
        _secondHidden = hidden;
        Apply();
    }

    public void Apply()
    {
        double share = Share;
        Set(_first, new GridLength(_secondHidden ? 1 : share, GridUnitType.Star));
        Set(_second, _secondHidden ? new GridLength(0) : new GridLength(1 - share, GridUnitType.Star));
        _splitter.IsVisible = !_secondHidden;
    }

    private void Remember()
    {
        double a = Actual(_first), b = Actual(_second);
        if (a + b > 0 && PanelLayout.Current is { } layout)
        {
            layout.Sizes[_key] = a / (a + b);
        }

        Apply(); // back to stars, so the split scales with its viewer
    }

    private double Actual(int i) => _columns ? _grid.ColumnDefinitions[i].ActualWidth : _grid.RowDefinitions[i].ActualHeight;

    private void Set(int i, GridLength length)
    {
        if (_columns)
        {
            _grid.ColumnDefinitions[i].Width = length;
        }
        else
        {
            _grid.RowDefinitions[i].Height = length;
        }
    }
}
