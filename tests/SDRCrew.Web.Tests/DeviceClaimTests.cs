using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class DeviceClaimTests
    {
        [Fact]
        public void A_module_with_its_own_engine_is_stopped_when_another_tab_takes_its_dongle()
        {
            var m = new ModuleManager(new EventBroadcaster(), new DmrUserDirectory());
            var running = true; var stopped = 0;
            m.RegisterOutside(ModuleKind.Tetra, () => running ? 5 : -1, () => { running = false; stopped++; m.ReleaseOutside(5, ModuleKind.Tetra); });
            m.ClaimOutside(5, ModuleKind.Tetra);
            Assert.Equal(ModuleKind.Tetra, m.GetAssignments()[5]);

            // refused: nothing changes, and the second one is told the dongle is busy
            m.ResolveBusyDevice = (_, _, _) => false;
            Assert.Throws<System.InvalidOperationException>(() => m.ClaimOutside(5, ModuleKind.Ais));
            Assert.Equal(0, stopped);

            // accepted: the first is stopped, the second gets the dongle
            m.ResolveBusyDevice = (device, holder, requester) => device == 5 && holder == ModuleKind.Tetra && requester == ModuleKind.Ais;
            m.ClaimOutside(5, ModuleKind.Ais);
            Assert.Equal(1, stopped);
            Assert.False(m.GetAssignments().ContainsKey(5) && m.GetAssignments()[5] == ModuleKind.Tetra);
        }

        [Fact]
        public void A_claim_of_a_stopped_module_is_dropped()
        {
            var m = new ModuleManager(new EventBroadcaster(), new DmrUserDirectory());
            var running = true;
            m.RegisterOutside(ModuleKind.Tetra, () => running ? 7 : -1, () => running = false);
            m.ClaimOutside(7, ModuleKind.Tetra);
            running = false;                         // the engine died on its own
            m.ResolveBusyDevice = (_, _, _) => throw new System.Exception("no question expected");
            m.ClaimOutside(7, ModuleKind.Ais);       // no question, no error
        }
    }
}
