using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Tetra
{
    public record TetraCellInfo(int CellId, long CarrierHz, int LocationArea);
    public record TetraNetworkInfo(int Mcc, int Mnc, long DownlinkHz, long UplinkHz, int LocationArea, bool AirEncryption);
    public record TetraSsiActivity(long Ssi, string Usage, bool Encrypted, DateTime LastSeenUtc)
    {
        public int Count { get; set; } = 1;
    }
    // SDS = Short Data Service, TETRA's SMS-like text/status messages. Only messages whose text actually decoded to something are kept.
    /// <summary>A call seen on the cell: <see cref="Kind"/> 0 = not known whether group or individual (no D-SETUP heard), 1 = group call (the addressed SSI is a GSSI), 2 = individual call (the addressed SSI is an ISSI).</summary>
    public record TetraCallInfo(int CallId, long CallingIssi, long AddressedSsi, int Kind, DateTime LastSeenUtc);
    public record TetraSdsMessage(DateTime ReceivedUtc, long CallingSsi, long CalledSsi, string MessageType, string Text, bool Encrypted);
    /// <summary>The last position reported by one radio (SSI) and the points it came through: only radios that send location reports in the clear appear.</summary>
    public record TetraTrack(long Ssi, DateTime LastSeenUtc, Native.TetraPosition Position, int Reports, IReadOnlyList<(double Lat, double Lon)> Trail);

    /// <summary>
    /// TETRA receive chain, entirely native code (Services/Tetra/Native, written from ETSI EN 300 392-2 and EN 300 395-2): the dongle's server -> channel filter -> pi/4-DQPSK demodulator ->
    /// burst synchronisation -> channel decoding -> MAC layer (SYNC, SYSINFO, SSI addresses, neighbour cells, short data messages) and, for traffic channels, speech decoding to 8 kHz PCM.
    /// No other program is started. Encrypted traffic is never processed beyond noticing that it is encrypted: there is no attempt at decryption anywhere in this code.
    /// </summary>
    public sealed class TetraEngine : IDisposable
    {
        public const int PcmSampleRateHz = 8000;

        private Native.TetraSpeechDecoder? _speech;
        private Native.TetraReceiver? _native;
        private long _lastTraffic, _lastSpeech; private DateTime _lastSpeechAt;
        private TcpClient? _nativeClient;
        private volatile int _gainTenthsDb;

        /// <summary>The RF gain slider moved: applies to the running reception at once (and to the start in progress).</summary>
        public void SetGain(int gainTenthsDb)
        {
            _gainTenthsDb = gainTenthsDb;
            try
            {
                if (_nativeClient is not { Connected: true } client) return;
                var v = (uint)Math.Max(0, gainTenthsDb);
                client.GetStream().Write(new byte[] { 0x04, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }, 0, 5);
            }
            catch { /* the connection is closing */ }
        }
        private CancellationTokenSource? _cts;
        private readonly object _lock = new();
        private readonly ConcurrentDictionary<long, TetraSsiActivity> _ssiActivity = new();
        private readonly ConcurrentDictionary<int, TetraCellInfo> _neighbourCells = new();
        private readonly List<TetraSdsMessage> _sdsMessages = new();
        private readonly object _sdsLock = new();
        private readonly ConcurrentDictionary<long, TetraTrack> _tracks = new();
        private TetraNetworkInfo? _network;

        public bool IsRunning { get; private set; }
        public long FrequencyHz { get; private set; }
        public TetraNetworkInfo? Network { get; private set; }
        public IReadOnlyCollection<TetraCellInfo> NeighbourCells => _neighbourCells.Values.ToList();
        public IReadOnlyCollection<TetraSsiActivity> SsiActivity => _ssiActivity.Values.OrderByDescending(a => a.LastSeenUtc).Take(200).ToList();
        public IReadOnlyCollection<TetraSdsMessage> SdsMessages { get { lock (_sdsLock) return _sdsMessages.ToList(); } }
        /// <summary>Radios that reported their GPS position (Location Information Protocol), most recent first.</summary>
        public IReadOnlyCollection<TetraTrack> Tracks => _tracks.Values.OrderByDescending(t => t.LastSeenUtc).ToList();
        public bool VoiceEncrypted { get; private set; }
        public bool VoiceActive { get; private set; }
        public bool VoiceCodecAvailable => true;     // the speech decoder is part of the program (Native/TetraSpeechDecoder)
        public long BurstCount { get; private set; }
        public long CrcOkCount { get; private set; }

        public event Action<byte[], int>? Audio;             // 8 kHz mono 16-bit PCM, little-endian
        public event Action<string>? StatusChanged;
        public event Action? InfoChanged;

        public async Task StartAsync(int deviceIndex, long frequencyHz, int gainTenthsDb, int ppmError = 0)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il TETRA è già in ascolto.", "TETRA is already listening."));

            FrequencyHz = frequencyHz;
            _network = null; Network = null; VoiceEncrypted = false; VoiceActive = false; BurstCount = 0; CrcOkCount = 0;
            _ssiActivity.Clear(); _neighbourCells.Clear(); _tracks.Clear();
            lock (_sdsLock) _sdsMessages.Clear();

            var port = await RtlTcpHub.Instance.EnsureAsync(deviceIndex);
            _cts = new CancellationTokenSource();

            _native = new Native.TetraReceiver(); _speech = null; _lastTraffic = _lastSpeech = 0; _lastSpeechAt = DateTime.MinValue;
            Hook(_native);

            _gainTenthsDb = gainTenthsDb;
            _ = Task.Run(() => NativeDemodLoop(port, frequencyHz, gainTenthsDb, ppmError, _cts.Token));

            IsRunning = true;
            StatusChanged?.Invoke(Loc.T($"In ascolto su {frequencyHz / 1e6:0.0000} MHz", $"Listening on {frequencyHz / 1e6:0.0000} MHz"));
        }

        public void Stop()
        {
            lock (_lock)
            {
                _cts?.Cancel();
                IsRunning = false;
                try { _nativeClient?.Dispose(); } catch { } _nativeClient = null;
                _speech = null; VoiceActive = false;
                _native = null;
            }
        }

        // ----- what the native receiver reports -----

        private void Hook(Native.TetraReceiver rx)
        {
            rx.SyncReceived += s =>
            {
                var old = _network;
                _network = new TetraNetworkInfo(s.Mcc, s.Mnc, old?.DownlinkHz ?? 0, old?.UplinkHz ?? 0, old?.LocationArea ?? 0, old?.AirEncryption ?? false);
                Network = _network; InfoChanged?.Invoke();
            };
            rx.SysinfoReceived += si =>
            {
                var old = _network;
                _network = new TetraNetworkInfo(old?.Mcc ?? 0, old?.Mnc ?? 0, si.DownlinkHz, si.UplinkHz ?? 0, si.LocationArea, si.AirInterfaceEncryption);
                Network = _network; InfoChanged?.Invoke();
            };
            rx.NetworkBroadcastReceived += nb =>
            {
                foreach (var c in nb.Neighbours)
                    _neighbourCells[c.CellId] = new TetraCellInfo(c.CellId, c.FrequencyHz ?? 0, c.LocationArea ?? _network?.LocationArea ?? 0);
                if (nb.Neighbours.Count > 0) InfoChanged?.Invoke();
            };
            rx.MacPduReceived += (pdu, _) =>
            {
                if (pdu.Type != Native.TetraMacType.Resource || pdu.NullPdu) return;
                var ssi = pdu.Ssi;
                if (ssi == 0 || ssi == 16777215 || pdu.AddressType is not (1 or 3 or 4 or 5 or 6 or 7)) return;
                var usage = pdu.Encrypted ? "encrypted" : "MAC-RESOURCE";
                _ssiActivity.AddOrUpdate(ssi,
                    _ => new TetraSsiActivity(ssi, usage, pdu.Encrypted, DateTime.UtcNow),
                    (_, old) => { old.Count++; return old with { Usage = usage, Encrypted = pdu.Encrypted, LastSeenUtc = DateTime.UtcNow, Count = old.Count }; });
                InfoChanged?.Invoke();
            };
            rx.SdsReceived += sds =>
            {
                if (sds.Position is { } pos)
                {
                    // a message that carries only coordinates goes to the map, not to the message list
                    RecordPosition(sds.CallingSsi, pos);
                    InfoChanged?.Invoke();
                    return;
                }
                if (sds.Text is not { Length: > 0 } text)
                {
                    NoteUnreadSds(sds);
                    return;
                }
                lock (_sdsLock)
                {
                    _sdsMessages.Insert(0, new TetraSdsMessage(DateTime.UtcNow, sds.CallingSsi, sds.AddressedSsi, sds.Kind, text, sds.Encrypted));
                    if (_sdsMessages.Count > 100) _sdsMessages.RemoveAt(_sdsMessages.Count - 1);
                }
                InfoChanged?.Invoke();
            };
            rx.CallEventReceived += OnCallEvent;
            rx.SpeechSlotReceived += (a, b) => OnSpeechSlot(a, b);
        }

        // A message the engine could not turn into text or a position (another protocol, a long location report, encrypted): it goes to the log, once a minute for each kind,
        // so that a report of "no more positions" can be told apart from a network that sends something else.
        private readonly Dictionary<string, DateTime> _unreadSdsLogged = new();
        private void NoteUnreadSds(Native.TetraSdsData sds)
        {
            var key = sds.Encrypted ? "encrypted" : sds.Kind;
            lock (_unreadSdsLogged)
            {
                if (_unreadSdsLogged.TryGetValue(key, out var last) && (DateTime.UtcNow - last).TotalSeconds < 60) return;
                _unreadSdsLogged[key] = DateTime.UtcNow;
            }
            var head = string.Concat(sds.UserData.Take(16).Select(b => b.ToString("X2")));
            StatusChanged?.Invoke(sds.Encrypted
                ? Loc.T($"SDS cifrato da {sds.CallingSsi}: non leggibile", $"Encrypted SDS from {sds.CallingSsi}: not readable")
                : Loc.T($"SDS non letto da {sds.CallingSsi}: tipo {sds.Kind}, {sds.UserData.Length} byte, inizio {head}", $"Unread SDS from {sds.CallingSsi}: kind {sds.Kind}, {sds.UserData.Length} bytes, starts {head}"));
        }

        private readonly object _callLock = new(); private TetraCallInfo? _currentCall;
        /// <summary>The call the cell talked about last (set-up, floor grant), or null when none was heard in the last 20 seconds.</summary>
        public TetraCallInfo? CurrentCall { get { lock (_callLock) return _currentCall != null && (DateTime.UtcNow - _currentCall.LastSeenUtc).TotalSeconds < 20 ? _currentCall : null; } }

        private void OnCallEvent(Native.TetraCallEvent e)
        {
            lock (_callLock)
            {
                var old = _currentCall is { } c && c.CallId == e.CallId ? c : null;
                switch (e.Kind)
                {
                    case "setup": _currentCall = new TetraCallInfo(e.CallId, e.CallingSsi, e.AddressedSsi, e.Group ? 1 : 2, DateTime.UtcNow); break;
                    case "release": if (old != null) _currentCall = old with { LastSeenUtc = DateTime.UtcNow.AddSeconds(-60) }; break;
                    default:   // connect / tx-granted: keeps what the set-up said and adds the transmitting radio
                        _currentCall = new TetraCallInfo(e.CallId, e.CallingSsi != 0 ? e.CallingSsi : old?.CallingIssi ?? 0, old?.AddressedSsi ?? e.AddressedSsi, old?.Kind ?? 0, DateTime.UtcNow); break;
                }
            }
            InfoChanged?.Invoke();
        }

        private void RecordPosition(long ssi, Native.TetraPosition pos)
        {
            _tracks.AddOrUpdate(ssi,
                _ => new TetraTrack(ssi, DateTime.UtcNow, pos, 1, new List<(double, double)> { (pos.Latitude, pos.Longitude) }),
                (_, old) =>
                {
                    var trail = old.Trail.ToList(); var last = trail[^1];
                    if (Math.Abs(last.Lat - pos.Latitude) > 0.00005 || Math.Abs(last.Lon - pos.Longitude) > 0.00005) trail.Add((pos.Latitude, pos.Longitude));
                    if (trail.Count > 300) trail.RemoveAt(0);
                    return new TetraTrack(ssi, DateTime.UtcNow, pos, old.Reports + 1, trail);
                });
        }

        /// <summary>Dev aid (SDRCREW_DEMO=1): a few made-up radios around Milan, so the map can be seen without a network.</summary>
        public void LoadDemoPositions()
        {
            void Walk(long ssi, double lat, double lon, double dLat, double dLon, double? speed, double? heading, int steps)
            {
                for (var i = 0; i < steps; i++) RecordPosition(ssi, new Native.TetraPosition(lat + dLat * i, lon + dLon * i, speed, heading, "< 20 m", 0));
            }
            Walk(1001234, 45.4642, 9.1900, 0.0006, 0.0009, 38, 55, 12);
            Walk(1005678, 45.4780, 9.2300, -0.0008, -0.0002, 22, 255, 9);
            Walk(1009911, 45.4421, 9.1520, 0, 0, 0, null, 1);
            Walk(2003344, 45.5011, 9.1470, 0.0002, 0.0008, 61, 80, 15);
            // neighbour cells too (dev aid): two with a carrier, one whose band the network has not said
            _neighbourCells[3] = new TetraCellInfo(3, 392_412_500, 1201); _neighbourCells[7] = new TetraCellInfo(7, 392_437_500, 1201); _neighbourCells[12] = new TetraCellInfo(12, 0, 1202);
            InfoChanged?.Invoke();
        }

        /// <summary>The position as one line of text for the message list: "45.46420, 9.19000 · 30 km/h · 90°".</summary>
        public static string FormatPosition(Native.TetraPosition p)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            var text = p.Latitude.ToString("0.00000", ci) + ", " + p.Longitude.ToString("0.00000", ci);
            if (p.SpeedKmh is { } v) text += " · " + v.ToString("0", ci) + " km/h";
            if (p.HeadingDegrees is { } h) text += " · " + h.ToString("0", ci) + "°";
            return text;
        }

        /// <summary>
        /// Dongle -> our front end (filter to the 25 kHz channel) -> our demodulator -> the receiver. A first second and a half of signal is used to find the carrier's exact
        /// frequency (6,25 kHz grid and dongle error); afterwards the residual error measured by the demodulator keeps correcting it.
        /// </summary>
        private async Task NativeDemodLoop(int port, long carrierHz, int gainTenthsDb, int ppmError, CancellationToken ct)
        {
            const int Rate = 1_800_000;
            try
            {
                using var client = new TcpClient(); _nativeClient = client;
                await client.ConnectAsync(IPAddress.Loopback, port, ct);
                var stream = client.GetStream();
                void Send(byte cmd, uint v) { var b = new byte[] { cmd, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }; stream.Write(b, 0, 5); }
                Send(0x02, Rate); Send(0x03, 1); Send(0x04, (uint)Math.Max(0, _gainTenthsDb)); Send(0x05, unchecked((uint)ppmError));
                Send(0x01, (uint)(carrierHz - 500_000));
                await Task.Delay(300, ct);
                async Task ReadAll(byte[] buf) { var off = 0; while (off < buf.Length) { var n = await stream.ReadAsync(buf.AsMemory(off), ct); if (n == 0) throw new IOException("rtl_tcp closed the connection"); off += n; } }

                // An SDRplay server serves one program at a time: if another tab holds the dongle, nothing arrives here and the tuner never gets the commands above.
                // Better to say so than to wait for ever.
                try
                {
                    using var first = CancellationTokenSource.CreateLinkedTokenSource(ct); first.CancelAfter(TimeSpan.FromSeconds(12));
                    var one = new byte[2]; var got = 0; while (got < one.Length) { var n = await stream.ReadAsync(one.AsMemory(got), first.Token); if (n == 0) throw new IOException("rtl_tcp closed the connection"); got += n; }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException(Loc.T("la chiavetta non manda dati: probabilmente un'altra scheda la sta usando (un RSP serve un programma alla volta). Ferma le altre schede e riavvia il TETRA.",
                                                "the dongle sends no data: another tab is probably using it (an RSP serves one program at a time). Stop the other tabs and start TETRA again."));
                }
                var settle = new byte[Rate]; await ReadAll(settle);
                var capture = new byte[(int)(Rate * 2 * 1.5)]; await ReadAll(capture);
                var (bi, bq) = Native.TetraAcquire.ToBaseband(capture, Rate);
                var shift = Native.TetraAcquire.FindShift(bi, bq, out var sync, out _);
                var fe = new Native.TetraFrontEnd(Rate, 500_000 + (shift ?? 0));
                StatusChanged?.Invoke(shift != null
                    ? Loc.T($"Portante agganciata (scarto {shift} Hz), rete MCC {sync?.Mcc} MNC {sync?.Mnc}", $"Carrier locked (offset {shift} Hz), network MCC {sync?.Mcc} MNC {sync?.Mnc}")
                    : Loc.T("Nessun sincronismo TETRA nei primi secondi: continuo ad ascoltare…", "No TETRA synchronisation in the first seconds: still listening…"));

                var demod = new Native.TetraDemodulator(Native.TetraFrontEnd.OutputRateHz);
                var block = new byte[2 * 90_000]; var bits = new List<byte>(); var sinceAfc = 0;
                while (!ct.IsCancellationRequested)
                {
                    await ReadAll(block);
                    var (xi, xq) = fe.Process(block);
                    bits.Clear(); demod.Process(xi, xq, bits);
                    if (bits.Count > 0)
                    {
                        var rx = _native; if (rx == null) break;
                        rx.ProcessBits(bits.ToArray());
                        BurstCount = rx.SyncBlocks + rx.AachBlocks; CrcOkCount = rx.SignallingBlocks;
                        UpdateVoiceFlags();
                    }
                    // automatic frequency control: the demodulator measures the carrier error left (valid within about 2 kHz)
                    if (++sinceAfc >= 10 && demod.PhaseError < 0.5)
                    {
                        sinceAfc = 0;
                        if (Math.Abs(demod.FrequencyOffsetHz) > 40) fe.SetOffset(fe.OffsetHz + demod.FrequencyOffsetHz * 0.5);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                StatusChanged?.Invoke(Loc.T("Ricezione TETRA interrotta: ", "TETRA reception stopped: ") + ex.Message);
            }
        }

        // ----- voice: speech slots from our own receiver -> our speech decoder -> 8 kHz PCM -----

        private void OnSpeechSlot(byte[] frameA, byte[] frameB)
        {
            _lastSpeechAt = DateTime.UtcNow;
            _speech ??= new Native.TetraSpeechDecoder();
            var pcm = new byte[2 * 240 * 2];
            for (var f = 0; f < 2; f++)
            {
                var y = _speech.Decode(f == 0 ? frameA : frameB);
                for (var i = 0; i < 240; i++) { pcm[(f * 240 + i) * 2] = (byte)y[i]; pcm[(f * 240 + i) * 2 + 1] = (byte)(y[i] >> 8); }
            }
            VoiceActive = true; VoiceEncrypted = false;
            Audio?.Invoke(pcm, pcm.Length);
        }

        /// <summary>Once a second or so: is there traffic that does not read as speech (encrypted or too weak)? Is speech still arriving?</summary>
        private void UpdateVoiceFlags()
        {
            var n = _native; if (n == null) return;
            var traffic = n.TrafficBursts; var speech = n.SpeechSlots;
            if (traffic - _lastTraffic >= 25)
            {
                var dt = traffic - _lastTraffic; var ds = speech - _lastSpeech;
                // many traffic bursts and almost none readable as speech: on a cell that offers air-interface encryption this is encrypted traffic (never processed further)
                if (ds * 5 < dt && n.Sysinfo?.AirInterfaceEncryption == true) VoiceEncrypted = true;
                _lastTraffic = traffic; _lastSpeech = speech;
            }
            if (VoiceActive && (DateTime.UtcNow - _lastSpeechAt).TotalSeconds > 3) VoiceActive = false;
        }

        public void Dispose() => Stop();
    }
}
