using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SDRCrew.Web.Models;

namespace SDRCrew.Web.Services
{
    // Enumerates RTL-SDR dongles in-process through librtlsdr (rtlsdr.dll) - no rtl_test.exe child
    // process, and no USB traffic at all for a dongle the hub already holds open.
    public class DeviceEnumerator
    {
        // A busy device's USB strings can't be read (the descriptor read needs to open it), and the
        // hub keeps the dongle open nearly all the time - remember the name seen while it was free.
        private static readonly Dictionary<int, string> KnownNames = new();

        // busyIndices: devices something currently has open (a module, or the hub). Those are
        // reported usable without touching them - they obviously work.
        public Task<List<DeviceInfo>> EnumerateAsync(IReadOnlySet<int>? busyIndices = null)
        {
            busyIndices ??= new HashSet<int>();
            return Task.Run(() =>
            {
                var result = new List<DeviceInfo>();
                var count = RtlSdrNative.IsAvailable ? (int)RtlSdrNative.rtlsdr_get_device_count() : 0;
                for (var i = 0; i < count; i++)
                {
                    var busy = busyIndices.Contains(i);
                    string? name = null;
                    var usable = busy;

                    if (!busy)
                    {
                        // Free device: read its USB strings, and probe that the driver lets us open it
                        // (a stock TV-tuner driver instead of WinUSB fails here - see AppPaths/Zadig).
                        name = RtlSdrNative.UsbDescription((uint)i);
                        if (RtlSdrNative.rtlsdr_open(out var dev, (uint)i) == 0)
                        {
                            RtlSdrNative.rtlsdr_close(dev);
                            usable = true;
                        }
                    }

                    lock (KnownNames)
                    {
                        if (name != null) KnownNames[i] = name;
                        else KnownNames.TryGetValue(i, out name);
                    }

                    result.Add(new DeviceInfo
                    {
                        Index = i,
                        Name = name ?? RtlSdrNative.DeviceName((uint)i) ?? $"Device {i}",
                        Usable = usable,
                    });
                }

                // Airspy / HackRF / SDRplay found through SoapySDR: indices 100 and up, served by the hub like a dongle
                var soapy = Soapy.SoapyDevices.Enumerate(busyIndices);
                foreach (var d in soapy)
                    result.Add(new DeviceInfo { Index = d.Index, Name = d.Label, Usable = true });
                // the receiver types that are not plugged in stay in the list too, so they can be picked like in other SDR programs
                foreach (var (idx, name) in Soapy.SoapyDevices.NotConnected(soapy))
                    result.Add(new DeviceInfo { Index = idx, Name = name, Usable = false });
                // recordings and rtl_tcp servers on the network, and the Perseus
                foreach (var (idx, s) in Sources.ExtraSources.All())
                    result.Add(new DeviceInfo { Index = idx, Name = Sources.ExtraSources.NameOf(idx), Usable = true });
                var cfg = Sources.ExtraSources.Load();
                // the Perseus shows only once a plug-in was chosen in the Sources tab (the others would see an entry that means nothing to them)
                // ... or as soon as one is plugged in (read directly over USB: nothing to set up)
                if (Perseus.PerseusServer.IsPresent())
                    result.Add(new DeviceInfo { Index = Sources.ExtraSources.PerseusIndex, Name = "Perseus  (USB)", Usable = true });
                else if (!string.IsNullOrWhiteSpace(cfg.PerseusExtioPath))
                {
                    var perseusOk = System.IO.File.Exists(cfg.PerseusExtioPath);
                    result.Add(new DeviceInfo { Index = Sources.ExtraSources.PerseusIndex, Name = "Perseus" + (perseusOk ? "  (ExtIO)" : Loc.T("  (file ExtIO non trovato)", "  (ExtIO file not found)")), Usable = perseusOk });
                }
                return result;
            });
        }
    }
}
