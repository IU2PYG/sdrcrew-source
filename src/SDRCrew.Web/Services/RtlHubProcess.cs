using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // Parent-side handle of a helper process started with RtlHubHost (see there for why it is a process).
    internal sealed class RtlHubProcess : IRtlServer
    {
        private readonly Process _process;
        private bool _disposed;
        private readonly Holder _holder;

        private sealed class Holder { public volatile HubReading? Reading; public volatile TaskCompletionSource<string>? Saved; }
        public HubReading? Reading => _holder.Reading;

        public int Port { get; }
        public bool IsAlive => !_disposed && !_process.HasExited;

        /// <summary>
        /// librtlsdr reported a failed tuner initialisation while the device was being opened ("r82xx_init: failed=-9" and the
        /// I2C write errors before it). It does not fail the open, but the tuner is then half configured: the dongle has to
        /// be reopened (or replugged) before anything measured through it can be trusted.
        /// </summary>
        public bool TunerInitFailed => Volatile.Read(ref _tunerInitFailed) != 0;
        private int _tunerInitFailed;

        private RtlHubProcess(Process process, int port, bool tunerInitFailed, Holder holder)
        {
            _holder = holder;
            _process = process;
            Port = port;
            _tunerInitFailed = tunerInitFailed ? 1 : 0;
        }

        public static async Task<RtlHubProcess> StartAsync(int deviceIndex, ProcessStartInfo psi, string? errorPrefix = null)
        {
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;

            var process = Process.Start(psi) ?? throw new InvalidOperationException(Loc.T("Impossibile avviare il processo del dongle.", "Cannot start the dongle process."));
            var initFailed = 0;
            var holder = new Holder();
            var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                if (e.Data.StartsWith("READY ") || e.Data.StartsWith("ERROR ")) ready.TrySetResult(e.Data);
                else if (e.Data.StartsWith("SAVED ") || e.Data.StartsWith("SAVEERR ")) holder.Saved?.TrySetResult(e.Data);
                else if (e.Data.StartsWith("LEVEL ")) { if (HubReading.FromLine(e.Data) is { } r) holder.Reading = r; }
                else Console.WriteLine(e.Data); // the helper's own log lines, keep them visible
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                Console.Error.WriteLine("[rtl hub proc] " + e.Data);
                if (e.Data.Contains("r82xx_init: failed", StringComparison.Ordinal)) Interlocked.Exchange(ref initFailed, 1);
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.EnableRaisingEvents = true;
            process.Exited += (_, __) => ready.TrySetResult("ERROR " + Loc.T("il processo del dongle è terminato (codice ", "the dongle process ended (code ") + SafeExit(process) + ")");

            // opening the dongle retries for up to ~12 s inside the helper
            var finished = await Task.WhenAny(ready.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            var line = finished == ready.Task ? ready.Task.Result : "ERROR " + Loc.T("timeout nell'apertura del dongle", "timeout opening the dongle");
            if (line.StartsWith("READY ") && int.TryParse(line.AsSpan(6), out var port))
            {
                // The init messages are printed before READY but arrive on a separate stream: give them a moment.
                await Task.Delay(300);
                return new RtlHubProcess(process, port, Volatile.Read(ref initFailed) != 0, holder);
            }

            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw new InvalidOperationException((errorPrefix ?? Loc.T("Impossibile connettersi a rtl_tcp: dongle non disponibile o driver non WinUSB (vedi Zadig). ", "Cannot connect to rtl_tcp: dongle not available or driver is not WinUSB (see Zadig). ")) + (line.StartsWith("ERROR ") ? line[6..] : line));
        }

        private static int SafeExit(Process p) { try { return p.ExitCode; } catch { return -1; } }

        /// <summary>Writes a line to the helper's standard input ("gui" shows the Perseus plug-in's settings window).</summary>
        public bool SendLine(string line)
        {
            try { _process.StandardInput.WriteLine(line); _process.StandardInput.Flush(); return true; } catch { return false; }
        }

        /// <summary>Asks the helper to save the last <paramref name="seconds"/> of the time machine as a SigMF recording; returns the bytes saved.</summary>
        public async Task<long> SaveRingAsync(double seconds, string dataPath)
        {
            var wait = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _holder.Saved = wait;
            if (!SendLine("save " + seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " " + dataPath)) throw new InvalidOperationException(Loc.T("Il programma del dongle non risponde.", "The dongle's program is not answering."));
            var done = await Task.WhenAny(wait.Task, Task.Delay(TimeSpan.FromSeconds(90)));
            if (done != wait.Task) throw new TimeoutException(Loc.T("Salvataggio troppo lungo.", "Saving took too long."));
            var r = wait.Task.Result;
            if (r.StartsWith("SAVEERR ")) throw new InvalidOperationException(r[8..]);
            return long.TryParse(r.Split(' ')[1], out var n) ? n : 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (!_process.HasExited)
                {
                    try { _process.StandardInput.WriteLine("quit"); _process.StandardInput.Flush(); } catch { }
                    if (!_process.WaitForExit(4000)) _process.Kill(entireProcessTree: true);
                }
            }
            catch { }
            try { _process.Dispose(); } catch { }
        }
    }
}
