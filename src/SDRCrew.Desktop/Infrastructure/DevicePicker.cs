using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Models;

namespace SDRCrew.Desktop.Infrastructure
{
    // Which receiver a tab selects when its list is (re)filled. The one used last time wins if it is still there and
    // usable; otherwise the first receiver that really works (so a user who swapped the RTL dongle for an SDRplay is
    // not left on the unplugged dongle - or on a "not connected" placeholder of another receiver type).
    public static class DevicePicker
    {
        public static DeviceInfo? Pick(IEnumerable<DeviceInfo> devices, int savedIndex)
        {
            var list = devices as IList<DeviceInfo> ?? devices.ToList();
            var saved = list.FirstOrDefault(d => d.Index == savedIndex);
            if (saved is { Usable: true }) return saved;
            return list.FirstOrDefault(d => d.Usable) ?? saved ?? list.FirstOrDefault();
        }
    }
}
