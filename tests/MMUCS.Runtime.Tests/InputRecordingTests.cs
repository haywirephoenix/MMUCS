using MMUCS.Runtime;
using Xunit;

namespace MMUCS.Runtime.Tests;

/// <summary>Recordings of the game window's inputs (<see cref="InputRecording"/>).</summary>
public class InputRecordingTests
{
    [Fact]
    public void A_debug_console_command_is_recorded_and_read_back_with_its_whole_line()
    {
        string path = Path.Combine(Path.GetTempPath(), $"mmucs-{Guid.NewGuid():N}.mmucs-replay");
        try
        {
            using (var recording = new InputRecording(path, 0, "game"))
            {
                recording.Key(10, 27);
                recording.Console(12, " room 9 2 ");
                recording.End(20);
            }
            var (boot, events) = InputRecording.Read(path);
            Assert.Equal(0, boot);
            var console = Assert.Single(events, e => e.Kind == "console");
            Assert.Equal(12, console.Jiffy);
            Assert.Equal("room 9 2", console.File);
        }
        finally { File.Delete(path); }
    }
}
