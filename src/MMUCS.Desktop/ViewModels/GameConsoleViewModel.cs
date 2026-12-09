using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MMUCS.Core.Diagnostics;
using MMUCS.Runtime;

namespace MMUCS.Desktop.ViewModels;

/// <summary>
/// The game window's debug console (F12, Views/Game/GameConsoleView): a line to type <see cref="DebugConsole"/>'s commands
/// into, with history (Up, Down) and completion (Tab), over a log of what they said and of the app's log (the game's
/// lines, the verbose trace, warnings and errors), the last <see cref="MaxLines"/> lines of it.
/// </summary>
public sealed partial class GameConsoleViewModel : ObservableObject, IDisposable
{
    public const int MaxLines = 1000;

    private readonly DebugConsole _console;
    private readonly ScriptedGame _game;
    private readonly Action<Action> _post;
    private readonly LinkedList<string> _lines = new();
    private readonly List<string> _history = [];
    private int _historyAt;
    private string _typed;
    private bool _disposed;

    /// <param name="post">Where log lines from other threads are handed over to (the UI thread's dispatcher by default).</param>
    /// <param name="game">The game whose script faults are shown, each once (the verbose trace logs them itself).</param>
    public GameConsoleViewModel(DebugConsole console, ScriptedGame game = null, Action<Action> post = null)
    {
        _console = console;
        _game = game;
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        Log.Message += OnLog;
        if (game != null) game.Faulted += OnFault;
        Append("MMUCS debug console. Type help for the commands; F12 or Esc closes it.");
    }

    /// <summary>The log shown, oldest first.</summary>
    [ObservableProperty] public partial string Output { get; private set; } = "";

    /// <summary>The line being typed.</summary>
    [ObservableProperty] public partial string Input { get; set; } = "";

    /// <summary>Raised after <see cref="Output"/> grows, so the view keeps the end in sight.</summary>
    public event Action Appended;

    private void OnFault(string fault)
    {
        if (!_game.Verbose) _post(() => Append($"FAULT {fault}"));
    }

    private void OnLog(LogLevel level, string text)
    {
        string line = level switch { LogLevel.Warning => $"warning: {text}", LogLevel.Error => $"error: {text}", _ => text };
        _post(() => Append(line));
    }

    /// <summary>Adds lines to the end of the log, dropping the oldest past <see cref="MaxLines"/>.</summary>
    public void Append(string text)
    {
        if (_disposed || text == null) return;
        foreach (var line in text.Split('\n')) _lines.AddLast(line.TrimEnd('\r'));
        while (_lines.Count > MaxLines) _lines.RemoveFirst();
        Output = string.Join('\n', _lines);
        Appended?.Invoke();
    }

    /// <summary>Enter: runs the line typed (clear empties the log), keeps it in the history, and says what it said.</summary>
    public void Submit()
    {
        string line = Input?.Trim() ?? "";
        Input = "";
        _typed = null;
        if (line.Length == 0) return;
        if (_history.Count == 0 || _history[^1] != line) _history.Add(line);
        _historyAt = _history.Count;
        if (line.Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            _lines.Clear();
            Output = "";
            return;
        }
        Append($"> {line}");
        string said = _console.Execute(line);
        if (!string.IsNullOrEmpty(said)) Append(said);
    }

    /// <summary>Up (back, −1) or Down (on, +1) through the lines typed before; past the newest is what was being typed.</summary>
    public void Recall(int step)
    {
        if (_history.Count == 0) return;
        if (_historyAt == _history.Count) _typed = Input;
        _historyAt = Math.Clamp(_historyAt + step, 0, _history.Count);
        Input = _historyAt == _history.Count ? _typed ?? "" : _history[_historyAt];
    }

    /// <summary>
    /// Tab: completes the line when one thing fits, or as far as all that fit agree and lists them. Returns whether
    /// the line changed (the view puts the caret at its end).
    /// </summary>
    public bool Complete()
    {
        var fits = _console.Complete(Input ?? "");
        if (fits.Count == 0) return false;
        string common = fits.Aggregate((a, b) =>
        {
            int n = 0;
            while (n < a.Length && n < b.Length && char.ToLowerInvariant(a[n]) == char.ToLowerInvariant(b[n])) n++;
            return a[..n];
        });
        if (fits.Count == 1) common += " ";
        else Append(string.Join("  ", fits.Select(f => f[(f.LastIndexOf(' ') + 1)..])));
        if (common.Length <= (Input ?? "").Length) return false;
        Input = common;
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Log.Message -= OnLog;
        if (_game != null) _game.Faulted -= OnFault;
    }
}
