using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Kiwi
{
    public class KiwiException : Exception
    {
        public KiwiException(string message) : base(message) { }
    }

    /// <summary>
    /// Client for the KiwiSDR / Web-888 websocket protocol (the one the receiver's own web page and kiwiclient speak):
    /// one socket "SND" (demodulated audio, 12 kHz mono 16-bit, the server does AGC/filter/demodulation) and one "W/F"
    /// (waterfall rows: 1024 bytes, dB = byte - 255, covering the zoomed band). Everything is text commands "SET ...";
    /// binary frames start with a 3-letter tag. Protocol verified live against a public Kiwi (v1.902) and against the
    /// reference client https://github.com/jks-prv/kiwiclient. Audio is requested uncompressed (SET compression=0),
    /// so no IMA-ADPCM decoder is needed.
    /// </summary>
    public sealed class KiwiClient : IDisposable
    {
        public const int WaterfallBins = 1024;
        public const double FullBandKHz = 30_000;

        private static readonly bool Diag = Environment.GetEnvironmentVariable("SDRCREW_KIWI_DIAG") == "1";
        private ClientWebSocket? _snd, _wf;
        private CancellationTokenSource? _cts;
        private readonly object _sendLock = new();
        private readonly TaskCompletionSource<string?> _authDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _wfAuthDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<short[], double>? Audio;            // PCM at AudioSampleRateHz, S-meter in dBm
        public event Action<byte[]>? WaterfallRow;               // WaterfallBins raw bytes (dB = value - 255)
        public event Action<string>? Status;                     // diagnostic / human-readable lines
        public event Action<string?>? Closed;                    // reason, null when closed by us

        public bool IsConnected { get; private set; }
        public bool HasWaterfall { get; private set; }
        public int AudioSampleRateHz { get; private set; } = 12_000;
        public string Version { get; private set; } = "";
        public int RxChannels { get; private set; }
        public double FreqOffsetKHz { get; private set; }
        public double CenterKHz { get; private set; } = 15_000;
        public double BandwidthKHz { get; private set; } = FullBandKHz;

        // Current receive settings (the server only keeps what we send)
        public double FrequencyKHz { get; private set; }
        public string Mode { get; private set; } = "usb";
        public int LowCut { get; private set; }
        public int HighCut { get; private set; }
        public int Zoom { get; private set; }
        public double WaterfallCenterKHz { get; private set; }

        /// <summary>Accepts "host", "host:port", "http://host:8073/", "ws://..." and returns host, port, tls.</summary>
        public static (string Host, int Port, bool Tls) ParseAddress(string text)
        {
            var t = (text ?? "").Trim();
            if (t.Length == 0) throw new KiwiException(Loc.T("Indirizzo del ricevitore mancante.", "Receiver address missing."));
            var tls = false;
            var schemeEnd = t.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd >= 0)
            {
                var scheme = t[..schemeEnd].ToLowerInvariant();
                tls = scheme is "https" or "wss";
                t = t[(schemeEnd + 3)..];
            }
            var slash = t.IndexOfAny(new[] { '/', '?', '#' });
            if (slash >= 0) t = t[..slash];
            var port = tls ? 443 : 8073;
            var colon = t.LastIndexOf(':');
            if (colon > 0 && int.TryParse(t[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536)
            {
                port = p; t = t[..colon];
            }
            if (t.Length == 0 || t.Contains(' ')) throw new KiwiException(Loc.T("Indirizzo del ricevitore non valido.", "Invalid receiver address."));
            return (t, port, tls);
        }

        public async Task ConnectAsync(string address, string password, double frequencyKHz, string mode, int lowCut, int highCut, bool waterfall, CancellationToken ct)
        {
            var (host, port, tls) = ParseAddress(address);
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = _cts.Token;
            var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var scheme = tls ? "wss" : "ws";

            _snd = new ClientWebSocket();
            await ConnectSocket(_snd, new Uri($"{scheme}://{host}:{port}/kiwi/{stamp}/SND"), token);
            _ = Task.Run(() => ReceiveLoop(_snd, isSound: true, token));
            Send(_snd, "SET auth t=kiwi p=" + (string.IsNullOrEmpty(password) ? "#" : password));
            Send(_snd, "SET ident_user=SDRCrew");

            string? problem;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                try { problem = await _authDone.Task.WaitAsync(timeout.Token); }
                catch (OperationCanceledException) { throw new KiwiException(Loc.T("Il ricevitore non risponde.", "The receiver is not responding.")); }
            }
            if (problem != null) { Dispose(); throw new KiwiException(problem); }

            IsConnected = true;
            Send(_snd, "SET compression=0");
            Send(_snd, "SET AR OK in=12000 out=44100");
            Send(_snd, "SET agc=1 hang=0 thresh=-100 slope=6 decay=1000 manGain=50");
            SetTune(frequencyKHz, mode, lowCut, highCut);

            if (waterfall)
            {
                try
                {
                    _wf = new ClientWebSocket();
                    await ConnectSocket(_wf, new Uri($"{scheme}://{host}:{port}/kiwi/{stamp}/W/F"), token);
                    _ = Task.Run(() => ReceiveLoop(_wf, isSound: false, token));
                    Send(_wf, "SET auth t=kiwi p=" + (string.IsNullOrEmpty(password) ? "#" : password));
                    Send(_wf, "SET ident_user=SDRCrew");
                    Send(_wf, "SET maxdb=-10 mindb=-110");
                    Send(_wf, "SET wf_speed=2");
                    Send(_wf, "SET wf_comp=0");
                    Send(_wf, "SET interp=13");
                    HasWaterfall = true;
                    SetWaterfallView(0, FullBandKHz / 2);
                }
                catch (Exception ex)
                {
                    HasWaterfall = false;
                    Status?.Invoke(Loc.T("Cascata non disponibile su questo ricevitore: ", "Waterfall not available on this receiver: ") + ex.Message);
                }
            }
            _ = Task.Run(() => KeepAliveLoop(token));
        }

        private static async Task ConnectSocket(ClientWebSocket ws, Uri uri, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            try { await ws.ConnectAsync(uri, timeout.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new KiwiException(Loc.T("Connessione scaduta: il ricevitore non risponde.", "Connection timed out: the receiver is not responding.")); }
            catch (WebSocketException ex)
            { throw new KiwiException(Loc.T("Connessione non riuscita: ", "Connection failed: ") + (ex.InnerException?.Message ?? ex.Message)); }
        }

        /// <summary>Tunes the audio channel. Frequency is the displayed (dial) frequency in kHz.</summary>
        public void SetTune(double frequencyKHz, string mode, int lowCut, int highCut)
        {
            FrequencyKHz = frequencyKHz; Mode = mode; LowCut = lowCut; HighCut = highCut;
            if (_snd == null) return;
            var baseband = frequencyKHz - FreqOffsetKHz;
            Send(_snd, string.Create(CultureInfo.InvariantCulture, $"SET mod={mode} low_cut={lowCut} high_cut={highCut} freq={baseband:F3}"));
        }

        /// <summary>Zoom 0 = the whole 0-30 MHz band in 1024 bins; every step halves the span. Centre is in kHz (displayed frequency).</summary>
        public void SetWaterfallView(int zoom, double centerKHz)
        {
            Zoom = Math.Clamp(zoom, 0, 14);
            var span = FullBandKHz / Math.Pow(2, Zoom);
            var cf = Math.Clamp(centerKHz - FreqOffsetKHz, span / 2, FullBandKHz - span / 2);
            WaterfallCenterKHz = cf + FreqOffsetKHz;
            if (_wf != null && HasWaterfall)
                Send(_wf, string.Create(CultureInfo.InvariantCulture, $"SET zoom={Zoom} cf={cf:F3}"));
        }

        public double WaterfallSpanKHz => FullBandKHz / Math.Pow(2, Zoom);

        private void Send(ClientWebSocket ws, string text)
        {
            if (ws.State != WebSocketState.Open) return;
            var bytes = Encoding.ASCII.GetBytes(text);
            lock (_sendLock)
            {
                try { ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult(); }
                catch { /* the receive loop reports the broken connection */ }
            }
        }

        private async Task KeepAliveLoop(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(1000, token);
                    if (_snd != null) Send(_snd, "SET keepalive");
                    if (_wf != null) Send(_wf, "SET keepalive");
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task ReceiveLoop(ClientWebSocket ws, bool isSound, CancellationToken token)
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            string? reason = null;
            try
            {
                while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    message.SetLength(0);
                    ValueWebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(buffer.AsMemory(), token);
                        if (r.MessageType == WebSocketMessageType.Close) { reason = Loc.T("Il ricevitore ha chiuso la connessione.", "The receiver closed the connection."); return; }
                        message.Write(buffer, 0, r.Count);
                    } while (!r.EndOfMessage);

                    var data = message.GetBuffer();
                    var len = (int)message.Length;
                    if (len < 3) continue;
                    var tag = Encoding.ASCII.GetString(data, 0, 3);
                    if (Diag && !isSound) Status?.Invoke($"[diag] W/F-socket {tag} len={len} " + (tag == "MSG" ? Encoding.UTF8.GetString(data, 4, Math.Min(60, len - 4)) : ""));
                    switch (tag)
                    {
                        case "SND" when isSound && len > 10: HandleSound(data, len); break;
                        case "W/F" when !isSound && len > 16 + WaterfallBins - 1: HandleWaterfall(data, len); break;
                        case "MSG": HandleMessage(Encoding.UTF8.GetString(data, 4, Math.Max(0, len - 4)), isSound); break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { reason = Loc.T("Connessione interrotta: ", "Connection lost: ") + ex.Message; }
            finally
            {
                if (isSound && !token.IsCancellationRequested)
                {
                    IsConnected = false;
                    _authDone.TrySetResult(reason ?? Loc.T("Connessione chiusa.", "Connection closed."));
                    Closed?.Invoke(reason ?? Loc.T("Connessione chiusa.", "Connection closed."));
                }
            }
        }

        private void HandleSound(byte[] data, int len)
        {
            // "SND" flags(1) seq(u32 LE) smeter(u16 BE) then 16-bit big-endian samples
            var flags = data[3];
            if ((flags & 0x10) != 0) return;               // compressed frame: we asked for none, ignore if the server insists
            var smeter = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(8, 2));
            var rssi = 0.1 * smeter - 127;
            var count = (len - 10) / 2;
            if (count <= 0) return;
            var pcm = new short[count];
            for (var i = 0; i < count; i++) pcm[i] = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(10 + 2 * i, 2));
            Audio?.Invoke(pcm, rssi);
        }

        private void HandleWaterfall(byte[] data, int len)
        {
            // "W/F" pad(1) x_bin(u32) flags_zoom(u32) seq(u32) then 1024 bytes
            var row = new byte[WaterfallBins];
            Buffer.BlockCopy(data, 16, row, 0, Math.Min(WaterfallBins, len - 16));
            WaterfallRow?.Invoke(row);
        }

        private void HandleMessage(string text, bool isSound)
        {
            foreach (var pair in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var name = eq < 0 ? pair : pair[..eq];
                var value = eq < 0 ? "" : pair[(eq + 1)..];
                switch (name)
                {
                    case "badp":
                        var problem = value switch
                        {
                            "0" => null,
                            "1" => Loc.T("Il ricevitore richiede una password (o quella inserita è sbagliata).", "The receiver needs a password (or the one entered is wrong)."),
                            "2" => Loc.T("Il ricevitore sta ancora determinando la rete locale: riprova tra poco.", "The receiver is still determining its local network: try again shortly."),
                            "5" => Loc.T("Il ricevitore sta aggiornando il suo database: riprova tra poco.", "The receiver is updating its database: try again shortly."),
                            _ => Loc.T("Accesso rifiutato dal ricevitore (codice " + value + ").", "Access refused by the receiver (code " + value + ")."),
                        };
                        if (isSound) _authDone.TrySetResult(problem);
                        else _wfAuthDone.TrySetResult(problem == null);
                        break;
                    case "too_busy":
                        if (isSound) _authDone.TrySetResult(Loc.T($"Ricevitore occupato: tutti i {value} canali sono in uso.", $"Receiver busy: all {value} channels are in use."));
                        break;
                    case "down":
                        if (isSound) _authDone.TrySetResult(Loc.T("Il ricevitore è spento o in manutenzione.", "The receiver is down or under maintenance."));
                        break;
                    case "redirect":
                        if (isSound) _authDone.TrySetResult(Loc.T("Il ricevitore chiede di usare un altro indirizzo.", "The receiver asks for a different address."));
                        break;
                    case "sample_rate":
                        if (isSound && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sr) && sr > 1000)
                            AudioSampleRateHz = (int)Math.Round(sr / 1000.0) * 1000;   // 11998.86 -> 12000
                        break;
                    case "freq_offset":
                        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fo)) FreqOffsetKHz = fo;
                        break;
                    case "version_maj": Version = value; break;
                    case "version_min": Version += "." + value; break;
                    case "rx_chans": if (int.TryParse(value, out var rc)) RxChannels = rc; break;
                    case "center_freq":
                        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cfHz)) CenterKHz = cfHz / 1000; break;
                    case "bandwidth":
                        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var bwHz)) BandwidthKHz = bwHz / 1000; break;
                }
            }
        }

        public void Dispose()
        {
            IsConnected = false;
            try { _cts?.Cancel(); } catch { }
            foreach (var ws in new[] { _snd, _wf })
            {
                if (ws == null) continue;
                try { ws.Abort(); ws.Dispose(); } catch { }
            }
            _snd = null; _wf = null;
        }
    }
}
