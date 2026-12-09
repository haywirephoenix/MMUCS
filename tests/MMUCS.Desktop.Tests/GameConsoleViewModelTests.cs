using System;
using System.Collections.Concurrent;
using MMUCS.Core.Diagnostics;
using MMUCS.Desktop.ViewModels;
using MMUCS.Runtime;
using MMUCS.Runtime.Scripts;
using Xunit;

namespace MMUCS.Desktop.Tests;

/// <summary>The game window's debug console as its view drives it: Enter, Up and Down, Tab, and the log beneath.</summary>
public class GameConsoleViewModelTests
{
    /// <summary>A console whose log lines wait in <paramref name="posted"/> (other tests log meanwhile, from their own threads).</summary>
    private static GameConsoleViewModel Console(out ScriptVm vm, out ConcurrentQueue<Action> posted)
    {
        vm = new ScriptVm(ScriptStore.Of(), new VmState(GameLimits.Comi));
        var queue = posted = new ConcurrentQueue<Action>();
        return new GameConsoleViewModel(new DebugConsole(vm), post: queue.Enqueue);
    }

    private static GameConsoleViewModel Console(out ScriptVm vm) => Console(out vm, out _);

    [Fact]
    public void Enter_runs_the_line_and_says_what_it_said()
    {
        using var console = Console(out var vm);
        console.Input = "var 100 5";
        console.Submit();
        Assert.Equal("", console.Input);
        Assert.Equal(5, vm.State[100]);
        Assert.EndsWith("> var 100 5\nvar100 = 5", console.Output);

        console.Input = "clear";
        console.Submit();
        Assert.Equal("", console.Output);
    }

    [Fact]
    public void Up_and_down_go_through_the_history_back_to_what_was_typed()
    {
        using var console = Console(out _);
        foreach (var line in new[] { "var 1", "var 2", "var 2" })
        {
            console.Input = line;
            console.Submit();
        }
        console.Input = "sc";
        console.Recall(-1);
        Assert.Equal("var 2", console.Input); // the repeat was kept once
        console.Recall(-1);
        Assert.Equal("var 1", console.Input);
        console.Recall(-1);
        Assert.Equal("var 1", console.Input);
        console.Recall(+1);
        console.Recall(+1);
        Assert.Equal("sc", console.Input);
    }

    [Fact]
    public void Tab_completes_one_fit_and_lists_several()
    {
        using var console = Console(out _);
        console.Input = "cam";
        Assert.True(console.Complete());
        Assert.Equal("camera ", console.Input);

        console.Input = "scr";
        Assert.True(console.Complete());
        Assert.Equal("script", console.Input); // as far as script and scripts agree
        Assert.EndsWith("script  scripts", console.Output);

        console.Input = "zzz";
        Assert.False(console.Complete());
        Assert.Equal("zzz", console.Input);
    }

    [Fact]
    public void The_app_s_log_shows_beneath_until_it_s_disposed()
    {
        var console = Console(out _, out var posted);
        Log.Warn("console test: a warning");
        while (posted.TryDequeue(out var post)) post();
        Assert.Contains("warning: console test: a warning", console.Output);
        console.Dispose();
        posted.Clear();
        Log.Info("console test: after");
        Assert.Empty(posted); // no longer listening
    }
}
