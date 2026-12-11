using MMUCS.Player.Rooms;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>The game view's actor frames rendered on workers (<see cref="ActorFrames"/>).</summary>
public class ActorFramesTests
{
    [Fact]
    public void A_frame_renders_once_on_a_worker_the_actor_stands_in_its_last_meanwhile_and_clearing_drops_one_on_its_way()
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
        Assert.Null(frames.StandIn(3, 7)); // nothing shown yet: the view holds the frame
        go.Set();
        Assert.True(rendered.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(frames.TryGet("walk:1", out var got));
        Assert.Same(image, got);
        Assert.Equal(1, renders);

        frames.Shown(3, 7, image);
        Assert.Same(image, frames.StandIn(3, 7));
        Assert.Null(frames.StandIn(3, 8)); // another costume: not a stand-in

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
