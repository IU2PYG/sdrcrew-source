using System;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Client of Hamlib's rigctld (TCP, default port 4532): sets the receive frequency (F), the split transmit frequency (I) and the mode (M) of a radio.
    /// Only the commands a satellite pass needs; every call returns true when rigctld answers "RPRT 0".
    /// </summary>
    public sealed class RigctldClient : IDisposable
    {
        private readonly TcpClient _tcp = new(); private StreamReader? _r; private StreamWriter? _w;
        public string? LastError { get; private set; }

        public async Task<bool> ConnectAsync(string host, int port, int timeoutMs = 3000)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeoutMs); await _tcp.ConnectAsync(host, port, cts.Token);
                var s = _tcp.GetStream(); _r = new StreamReader(s); _w = new StreamWriter(s) { NewLine = "\n", AutoFlush = true }; return true;
            }
            catch (Exception ex) { LastError = ex.Message; return false; }
        }

        private async Task<string?> AskAsync(string command, int timeoutMs = 3000)
        {
            if (_w == null || _r == null) return null;
            try { await _w.WriteLineAsync(command); using var cts = new CancellationTokenSource(timeoutMs); return await _r.ReadLineAsync(cts.Token); }
            catch (Exception ex) { LastError = ex.Message; return null; }
        }

        private async Task<bool> SetAsync(string command) { var a = await AskAsync(command); if (a == null) return false; if (a.StartsWith("RPRT 0", StringComparison.Ordinal)) return true; LastError = a; return false; }

        public Task<bool> SetFrequencyAsync(double hz) => SetAsync("F " + Math.Round(hz).ToString("0", CultureInfo.InvariantCulture));
        /// <summary>Transmit frequency of a radio working split (rigctld "I").</summary>
        public Task<bool> SetSplitTxFrequencyAsync(double hz) => SetAsync("I " + Math.Round(hz).ToString("0", CultureInfo.InvariantCulture));
        public Task<bool> SetModeAsync(string mode, int passbandHz = 0) => SetAsync($"M {mode} {passbandHz.ToString(CultureInfo.InvariantCulture)}");
        /// <summary>CTCSS tone sent by the radio (rigctld "C", in tenths of Hz).</summary>
        public Task<bool> SetCtcssToneAsync(double hz) => SetAsync("C " + Math.Round(hz * 10).ToString("0", CultureInfo.InvariantCulture));
        public async Task<double?> GetFrequencyAsync() { var a = await AskAsync("f"); return a != null && double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null; }

        public void Dispose() { try { _tcp.Dispose(); } catch { } }
    }

    /// <summary>
    /// Doppler correction of a radio during a pass: the receive frequency follows the satellite (nominal + shift) and, for a transponder or FM repeater,
    /// the transmit frequency is moved the other way so the satellite hears the nominal uplink. A radio is only touched when the target moved by at least
    /// <see cref="StepHz"/> (rigs retune audibly and slowly). <paramref name="shift"/> gives the Doppler shift in Hz at a frequency in MHz (positive while approaching).
    /// </summary>
    public sealed class RadioDopplerTracker
    {
        public double StepHz { get; set; } = 25;
        private double _lastRx = double.NaN, _lastTx = double.NaN;
        public int Updates { get; private set; }
        /// <summary>A second radio that carries the uplink alone (its own frequency is set, not a split); null = the first radio works split.</summary>
        public RigctldClient? TxRig { get; set; }
        /// <summary>Linear transponder: the operator's position inside the passband in kHz (added to the downlink); the uplink follows it, the other way when <see cref="Invert"/>.</summary>
        public double OffsetKHz { get; set; }
        public bool Invert { get; set; }

        public async Task<bool> UpdateAsync(RigctldClient rig, double downMHz, double upMHz, Func<double, double> shift)
        {
            var ok = true;
            var rx = downMHz * 1e6 + OffsetKHz * 1e3 + shift(downMHz);
            if (double.IsNaN(_lastRx) || Math.Abs(rx - _lastRx) >= StepHz) { ok &= await rig.SetFrequencyAsync(rx); if (ok) { _lastRx = rx; Updates++; } }
            if (upMHz > 0)
            {
                var tx = upMHz * 1e6 + (Invert ? -OffsetKHz : OffsetKHz) * 1e3 - shift(upMHz);
                if (double.IsNaN(_lastTx) || Math.Abs(tx - _lastTx) >= StepHz)
                {
                    var o = TxRig != null ? await TxRig.SetFrequencyAsync(tx) : await rig.SetSplitTxFrequencyAsync(tx);
                    ok &= o; if (o) { _lastTx = tx; Updates++; }
                }
            }
            return ok;
        }
    }
}
