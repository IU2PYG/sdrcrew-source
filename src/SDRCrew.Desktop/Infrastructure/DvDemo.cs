using System;
using System.Linq;
using System.Threading.Tasks;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Infrastructure
{
    // Developer aid, active only when SDRCREW_DV_DEMO=1: replays a few decoded-event lines in the exact format
    // dsd-neo writes for DMR group calls (taken from real captures on 430.850 MHz) so the Voce digitale view -
    // events table, callsign resolution from the RadioID directory, "nominativi uditi" - can be exercised without
    // a conversation on the air.
    public static class DvDemo
    {
        // (lines of one transmission, seconds between repeats of the first line, repeats): a real call is decoded again
        // every few seconds while the operator keeps the PTT down.
        private static readonly (string[] Lines, int EverySeconds, int Repeats)[] Calls =
        {
            (new[] { "DMR TGT: 00022232; SRC: 02229545; CC: 15; Group;  Slot 2; " }, 3, 3),
            (new[] { "IP ID: 0001; OP: 0; SRC: 0:0 (Radio Network):(In Extended Header, UDP 10110); DST: 0:0 (Radio Network):(In Extended Header, UDP 10110)" }, 1, 1),
            (new[] { "DMR TGT: 00022232; SRC: 02223026; CC: 15; Group;  Slot 2; ", "Talker Alias: IW3BTS;" }, 3, 4),
            (new[] { "DMR TGT: 00000000; SRC: 00000000; CC: 15; Slot 2" }, 1, 1),
            (new[] { "DMR TGT: 00000222; SRC: 02223846; CC: 01; Group;  Slot 1; ", "Talker Alias: IZ2GMK    ALL;" }, 3, 2),
        };

        public static void StartIfRequested(ModuleManager manager)
        {
            if (Environment.GetEnvironmentVariable("SDRCREW_DV_DEMO") != "1") return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(4000);
                for (var i = 0; ; i++)
                {
                    var (lines, every, repeats) = Calls[i % Calls.Length];
                    for (var r = 0; r < repeats; r++)
                    {
                        manager.DigitalVoice.InjectEventLine(lines[0]);
                        if (r == 0) foreach (var extra in lines.Skip(1)) { await Task.Delay(600); manager.DigitalVoice.InjectEventLine(extra); }
                        await Task.Delay(every * 1000);
                    }
                    await Task.Delay(2500);
                }
            });
        }
    }
}
