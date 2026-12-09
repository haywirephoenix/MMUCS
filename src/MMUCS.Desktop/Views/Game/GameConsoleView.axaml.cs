using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MMUCS.Desktop.ViewModels;

namespace MMUCS.Desktop.Views.Game;

/// <summary>
/// The debug console's view: Enter runs the line, Up and Down go through the history, Tab completes, and Esc asks
/// the window to close it (<see cref="CloseRequested"/>). The log keeps its end in sight as it grows.
/// </summary>
public partial class GameConsoleView : UserControl
{
    private GameConsoleViewModel _vm;

    public GameConsoleView()
    {
        InitializeComponent();
        InputBox.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        // Esc from anywhere in the console (the log too, after selecting in it).
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            CloseRequested?.Invoke();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>Esc in the console: the window closes it.</summary>
    public event Action CloseRequested;

    /// <summary>Puts the keys in the line to type in (posted, so it's after the console has shown).</summary>
    public void FocusInput() => Dispatcher.UIThread.Post(() =>
    {
        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text?.Length ?? 0;
        ScrollToEnd();
    }, DispatcherPriority.Input);

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) _vm.Appended -= OnAppended;
        _vm = DataContext as GameConsoleViewModel;
        if (_vm != null) _vm.Appended += OnAppended;
    }

    private void OnAppended() => Dispatcher.UIThread.Post(ScrollToEnd, DispatcherPriority.Background);

    private void ScrollToEnd() => OutputScroll.ScrollToEnd();

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        switch (e.Key)
        {
            case Key.Enter:
                _vm.Submit();
                e.Handled = true;
                break;
            case Key.Up:
                _vm.Recall(-1);
                InputBox.CaretIndex = InputBox.Text?.Length ?? 0;
                e.Handled = true;
                break;
            case Key.Down:
                _vm.Recall(+1);
                InputBox.CaretIndex = InputBox.Text?.Length ?? 0;
                e.Handled = true;
                break;
            case Key.Tab:
                if (_vm.Complete()) InputBox.CaretIndex = InputBox.Text?.Length ?? 0;
                e.Handled = true;
                break;
        }
    }
}
