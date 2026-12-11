using MMUCS.Runtime.Scripts;
using Xunit;

namespace MMUCS.Runtime.Tests;

/// <summary>Costumes the scripts lock and unlock (resourceRoutines 0x42 and 0x46), kept for the view's preload.</summary>
public class LockedCostumeTests
{
    [Fact]
    public void A_locked_costume_is_noted_until_it_s_unlocked()
    {
        var code = new Asm()
            .Push(1).Sub(0xaa, 0x42).Push(2).Sub(0xaa, 0x42).Push(33).Sub(0xaa, 0x42) // lock-costume 1, 2, 33
            .Push(33).Sub(0xaa, 0x46)                                                  // unlock-costume 33
            .End().Global(10);
        var vm = new ScriptVm(ScriptStore.Of(code), new VmState(GameLimits.Comi));
        vm.RunScript(10);
        Assert.Equal([1, 2], vm.State.LockedCostumes.Order());
    }
}
