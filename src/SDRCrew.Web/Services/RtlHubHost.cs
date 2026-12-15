using System;
using System.Threading;

namespace SDRCrew.Web.Services
{
    // Entry point of the helper process that owns one dongle ("SDRCrew.exe --rtl-hub <index>"): the same rtl_tcp
    // server the app can run in-process, but in a process of its own with next to no managed allocation.
    // Why a separate process: the RTL2832U only buffers about a millisecond of samples, so anything that keeps
    // the USB reader from calling read again for a few ms drops samples - and DAB decodes frame-synchronously,
    // so a single dropped block costs a second of audio. In the app process the reader shares the GC and the
    // scheduler with the UI, the DSP and the audio; measured there: a sample loss every 1-5 s while decoding a
    // DAB+ station. It also keeps a native crash inside libusb from taking the whole application down.
    //
    // Protocol with the parent, over the standard streams: first stdout line "READY <port>" (or "ERROR <text>"),
    // then the parent closes stdin (or writes "quit") when it wants the dongle released.
    public static class RtlHubHost
    {
        public static int Run(int deviceIndex)
        {
            try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.High; } catch { }
            try { System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency; } catch { }

            RtlDeviceServer server;
            try { server = RtlDeviceServer.Open(deviceIndex, asyncMode: true); }
            catch (Exception ex)
            {
                Console.Out.WriteLine("ERROR " + ex.Message.Replace('\n', ' '));
                Console.Out.Flush();
                return 2;
            }

            // "time machine": SDRCREW_TIMEMACHINE_MIN=<minutes> (set by the parent from the settings) keeps the last minutes of the stream on disk
            if (int.TryParse(Environment.GetEnvironmentVariable("SDRCREW_TIMEMACHINE_MIN"), out var tmMinutes) && tmMinutes > 0)
            {
                try { server.EnableRing(tmMinutes, System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SDRCrew-timemachine", $"ring_{deviceIndex}.iq8")); }
                catch (Exception ex) { Console.Error.WriteLine("time machine: " + ex.Message); }
            }

            Console.Out.WriteLine("READY " + server.Port);
            Console.Out.Flush();

            // Watch the device: if it is lost (unplugged, USB error) leave, so the parent sees the exit and reopens.
            var deviceLost = new ManualResetEventSlim();
            var watcher = new Thread(() =>
            {
                while (!deviceLost.IsSet)
                {
                    if (!server.IsAlive) { deviceLost.Set(); return; }
                    Thread.Sleep(500);
                }
            }) { IsBackground = true };
            watcher.Start();

            // Level of the stream for the parent's S-meters: one "LEVEL ..." line every 300 ms while a client is streaming.
            var reporter = new Thread(() =>
            {
                while (!deviceLost.IsSet)
                {
                    Thread.Sleep(300);
                    var r = server.Reading;
                    if (r != null && (DateTime.UtcNow - r.AtUtc).TotalSeconds < 1.5) { Console.Out.WriteLine(r.ToLine()); Console.Out.Flush(); }
                }
            }) { IsBackground = true };
            reporter.Start();

            // Parent gone or asked us to quit: stdin ends / "quit".
            var quit = new ManualResetEventSlim();
            var stdinReader = new Thread(() =>
            {
                try
                {
                    string? line;
                    while ((line = Console.In.ReadLine()) != null)
                    {
                        line = line.Trim();
                        if (line == "quit") break;
                        // "save <seconds> <path of the .sigmf-data file>": the parent wants the last seconds of the stream
                        if (line.StartsWith("save ", StringComparison.Ordinal))
                        {
                            var rest = line.Substring(5).Trim(); var sp = rest.IndexOf(' ');
                            try
                            {
                                if (sp < 0 || !double.TryParse(rest.Substring(0, sp), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var secs)) throw new FormatException("save <seconds> <path>");
                                var path = rest.Substring(sp + 1).Trim();
                                var bytes = server.SaveRing(secs, path);
                                Console.Out.WriteLine("SAVED " + bytes + " " + path); Console.Out.Flush();
                            }
                            catch (Exception ex) { Console.Out.WriteLine("SAVEERR " + ex.Message.Replace('\n', ' ')); Console.Out.Flush(); }
                        }
                    }
                }
                catch { }
                quit.Set();
            }) { IsBackground = true };
            stdinReader.Start();

            WaitHandle.WaitAny(new[] { deviceLost.WaitHandle, quit.WaitHandle });
            var lost = deviceLost.IsSet;
            try { server.Dispose(); } catch { }
            return lost ? 3 : 0;
        }
    }
}
