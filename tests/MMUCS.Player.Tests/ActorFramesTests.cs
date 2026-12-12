using MMUCS.Player.Rooms;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>The game view's actor frames rendered on workers (<see cref="ActorFrames"/>).</summary>
public class ActorFramesTests
{
    [Fact]
    public void A_frame_renders_once_on_a_worker_the_actor_stands_in_its_last_meanwhile_a_costume_before_briefly_where_it_was_and_clearing_drops_one_on_its_way()
    {
        var frames = new ActorFrames();
        var image = new RoomSceneBuilder.ActorImage(null, null, 1, 2);
        using var go = new ManualResetEventSlim();
        using var rendered = new ManualResetEventSlim();
        frames.Rendered += rendered.Set;
        int renders = 0;
        RoomSceneBuilder.ActorImage Render()
        {
            Interlocked.Increment(ref renders);
            go.Wait();
            return image;
        }
        frames.Render("walk:1", Render);
        frames.Render("walk:1", Render); // on its way already
        Assert.False(frames.TryGet("walk:1", out _));
        Assert.Null(frames.StandIn(3, 7)); // nothing shown yet: the view renders it in the capture
        go.Set();
        Assert.True(rendered.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(frames.TryGet("walk:1", out var got));
        Assert.Same(image, got);
        Assert.Equal(1, renders);

        frames.Shown(3, 7, image, x: 150, y: 342, left: -20, top: -60, scale: 0.8f, scaleY: 0.75f);
        Assert.Same(image, frames.StandIn(3, 7));
        Assert.Equal(new ActorFrames.Placement(7, 150, 342, -20, -60, 0.8f, 0.75f), frames.ShownAt(3)); // a stand-in is drawn as it was shown (for a costume switch, where too)
        Assert.Equal(0, frames.TakeSwitches()); // in its own costume: no switch
        // A costume just put on: the last frame of the one before, only for a moment, and counted, so the view holds its frame.
        Assert.Same(image, frames.StandIn(3, 8));
        Assert.Equal(1, frames.TakeSwitches());
        Assert.Equal(0, frames.TakeSwitches());
        Thread.Sleep(TimeSpan.FromSeconds(ActorFrames.MaxSwitchSeconds + 0.1));
        Assert.Null(frames.StandIn(3, 8));
        Assert.Equal(0, frames.TakeSwitches());
        // A stand-in shown isn't the actor's own frame; its own one, in the new costume, is.
        frames.Shown(3, 8, image, standIn: true, x: 320, y: 240);
        Assert.Null(frames.StandIn(3, 8));
        Assert.Equal(new ActorFrames.Placement(7, 150, 342, -20, -60, 0.8f, 0.75f), frames.ShownAt(3));
        var walking = new RoomSceneBuilder.ActorImage(null, null, 5, 6);
        frames.Shown(3, 8, walking);
        Assert.Same(walking, frames.StandIn(3, 8));
        frames.Shown(3, 7, image);

        // Cleared while one renders (the mods read again): it isn't kept.
        go.Reset();
        rendered.Reset();
        frames.Render("walk:2", Render);
        frames.Clear();
        go.Set();
        for (int i = 0; i < 100 && frames.TryGet("walk:2", out _) == false && renders < 2; i++) Thread.Sleep(10);
        Thread.Sleep(50);
        Assert.False(frames.TryGet("walk:2", out _));
        Assert.Null(frames.StandIn(3, 7));
    }
}
