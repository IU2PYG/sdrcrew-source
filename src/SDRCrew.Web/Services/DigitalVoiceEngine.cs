using System.Collections.Generic;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // Digital voice module (DMR, P25, NXDN, Yaesu System Fusion, M17, D-STAR), entirely native code: the dongle's
    // shared server -> channel filter (48 kHz) -> the receivers of Services/DigitalVoice/Native, all running side
    // by side (auto detect) -> decoded events + 8 kHz audio. No other program is started. Encrypted voice is only
    // reported, never decoded.
    public class DigitalVoiceEngine : IDisposable
    {
        // The vocoders' native 8 kHz, sent as stereo (L == R) to the subscribers, as the previous decoder did.
        public const int SampleRateHz = 8_000;
        public const int Channels = 2;

        private const int HubRate = 1_152_000;          // /24 = 48 kHz channel rate
        private const double TuneOffsetHz = 100_000;    // dongle tuned 100 kHz away: its own DC spike stays out of the channel

        private readonly EventBroadcaster _broadcaster;
        private readonly DmrUserDirectory _dmrUsers;

        private static readonly Regex TgtRegex = new(@"TGT:\s*(\d{1,9})", RegexOptions.Compiled);
        private static readonly Regex SrcRegex = new(@"SRC:\s*(\d{4,9})", RegexOptions.Compiled);
        private static readonly Regex DmrIdRegex = new(@"\b(\d{6,9})\b", RegexOptions.Compiled);
        private TcpClient? _client;
        private CancellationTokenSource? _cts;
        private volatile bool _running;
        private SDRCrew.Web.Services.DigitalVoice.NativeDvPipeline? _pipe;

        private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _subscribers = new();
        // plain FM listening of the channel (see FmMonitor): only computed while somebody listens
        private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _monitorSubscribers = new();
        private readonly SDRCrew.Web.Services.DigitalVoice.FmMonitor _fmMonitor = new();

        // Kept for the callers that filter start-up banners (the previous decoder wrote two fixed lines at start-up; the native one writes none).
        public static readonly System.Collections.Generic.HashSet<string> StartupBannerTexts = new(StringComparer.Ordinal)
        {
            "DSD-neo Started and Event History Initialized",
            "Any decoded voice calls or data calls display here",
        };

        // Raised on a background thread for every decoded event line (timestamp, callsign-enriched text).
        public event Action<string, string>? EventReceived;

        public bool IsRunning => _running;
        public int DeviceIndex { get; private set; }
        public long FrequencyHz { get; private set; }
        public int Gain { get; private set; }
        public int PpmError { get; private set; }
        /// <summary>The frequency the receiver is on now: the one chosen by the user, or the voice channel of a call followed by trunking.</summary>
        public long CurrentChannelHz { get; private set; }
        /// <summary>Follow the calls of a P25 trunked system: the frequency given at the start is its control channel.</summary>
        public bool TrunkingEnabled { get; set; }

        /// <summary>DMR time slot to listen to: 0 = automatic, 1 or 2.</summary>
        public int DmrSlotChoice { get => _dmrSlotChoice; set { _dmrSlotChoice = value; if (_pipe is { } p) p.DmrSlotChoice = value; } }
        private int _dmrSlotChoice;
        /// <summary>The slot whose voice has just started playing.</summary>
        public event Action<int>? DmrSlotHeard;
        /// <summary>Talkgroups to follow, separated by commas or spaces; empty means all of them.</summary>
        public string TrunkTalkgroups { get; set; } = "";
        /// <summary>The channels of a DMR trunked site, one per line: number and frequency (MHz).</summary>
        public string DmrChannelMap { get; set; } = "";

        public DigitalVoiceEngine(EventBroadcaster broadcaster, DmrUserDirectory dmrUsers)
        {
            _broadcaster = broadcaster;
            _dmrUsers = dmrUsers;
        }

        // gain: tuner gain in dB (1-49); 0 = automatic gain. ppmError: the dongle's crystal correction.
        public async Task StartAsync(int deviceIndex, long frequencyHz, int gain = 0, int ppmError = 0)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo voce digitale è già in esecuzione.", "The digital voice module is already running."));
            DeviceIndex = deviceIndex;
            FrequencyHz = frequencyHz;
            Gain = gain;
            PpmError = ppmError;

            var client = await RtlTcp.ConnectAsync(deviceIndex);
            _client = client;
            _cts = new CancellationTokenSource();
            _running = true;
            _lastSlotSeen.Clear(); _slotLines = 0; _audioPackets = 0;
            AppLog.Write("DV", $"avvio ricezione nativa: dongle #{deviceIndex}, {frequencyHz / 1e6:0.0000} MHz, guadagno {gain}, ppm {ppmError}");
            var token = _cts.Token;
            _ = Task.Run(() => ReadLoopAsync(client, token));
        }

        private async Task ReadLoopAsync(TcpClient client, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, HubRate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, Gain > 0 ? 1 : 0);
                    if (Gain > 0) RtlTcp.Send(stream, RtlTcp.CmdGain, Gain * 10);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, PpmError);
                    long centerHz = FrequencyHz - (long)TuneOffsetHz; long channelHz = FrequencyHz; CurrentChannelHz = channelHz;
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, centerHz);

                    var down = new SDRCrew.Web.Services.Dsp.ChannelDownconverter(HubRate, TuneOffsetHz, boxcar: 12, firDecimation: 2, cutoffHz: 7_500, taps: 63);
                    var pipe = new SDRCrew.Web.Services.DigitalVoice.NativeDvPipeline(InjectEventLine, OnDmrActivity, PublishAudio);
                    pipe.DmrSlotChoice = _dmrSlotChoice;
                    pipe.DmrSlotHeard += slot => DmrSlotHeard?.Invoke(slot);
                    _pipe = pipe;
                    foreach (var tr in pipe.Trunkers) tr.ControlHz = FrequencyHz; string? tgText = null, mapText = null;
                    // follows a transmitter (or a dongle) a few kHz off: the mixer moves so that the channel filter does not cut the signal
                    var centring = new SDRCrew.Web.Services.DigitalVoice.CarrierCentering();
                    const int frames = 24_000;                       // a multiple of 24: whole 48 kHz samples
                    var buffer = new byte[frames * 2];
                    var re = new float[frames / 24 + 4]; var im = new float[re.Length];
                    var lastStats = DateTime.UtcNow;
                    while (!token.IsCancellationRequested)
                    {
                        await RtlTcp.ReadExactAsync(stream, buffer, token);
                        var n = down.Process(buffer, frames, re, im);
                        if (centring.Process(re.AsSpan(0, n), im.AsSpan(0, n))) { down.SetOffsetHz(channelHz - centerHz + centring.CorrectionHz); _correctionHz = centring.CorrectionHz; }
                        pipe.Process(re.AsSpan(0, n), im.AsSpan(0, n));
                        foreach (var tr in pipe.Trunkers) { tr.Enabled = TrunkingEnabled; if (!TrunkingEnabled && tr.Following) tr.ReturnToControl("trunking turned off"); }
                        if (!ReferenceEquals(tgText, TrunkTalkgroups))
                        {
                            tgText = TrunkTalkgroups;
                            var wanted = new HashSet<int>(); foreach (var part in tgText.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)) if (int.TryParse(part, out var tg)) wanted.Add(tg);
                            foreach (var tr in pipe.Trunkers) { tr.Talkgroups.Clear(); foreach (var tg in wanted) tr.Talkgroups.Add(tg); }
                        }
                        if (!ReferenceEquals(mapText, DmrChannelMap)) { mapText = DmrChannelMap; pipe.DmrTrunker.SetChannels(mapText); pipe.NxdnTrunker.SetChannels(mapText); }
                        long? retune = null; foreach (var tr in pipe.Trunkers) retune ??= tr.TakeRetune();
                        if (retune is { } target)
                        {
                            // a channel close to the one the dongle is tuned to is reached by moving the mixer only; a far one needs the dongle itself retuned
                            var off = target - centerHz;
                            if (Math.Abs(off) is < 400_000 and > 30_000) down.SetOffsetHz(off);
                            else { centerHz = target - (long)TuneOffsetHz; RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, centerHz); down.SetOffsetHz(TuneOffsetHz); }
                            channelHz = target; CurrentChannelHz = target; centring.Reset(); _correctionHz = 0;
                        }
                        if (!_monitorSubscribers.IsEmpty) PublishMonitor(_fmMonitor.Process(re.AsSpan(0, n), im.AsSpan(0, n)));
                        if (DateTime.UtcNow - lastStats > TimeSpan.FromSeconds(30))
                        {
                            lastStats = DateTime.UtcNow;
                            AppLog.Write("DV", $"stato: DMR {pipe.DmrFrames}, P25 {pipe.P25Frames}, NXDN {pipe.NxdnFrames}, YSF {pipe.YsfFrames}, M17 {pipe.M17Frames}, D-STAR {pipe.DStarFrames}, dPMR {pipe.DpmrFrames}, P25p2 {pipe.P25Phase2Frames}, EDACS {pipe.EdacsFrames}, ProVoice {pipe.ProVoiceFrames}, X2 {pipe.X2TdmaFrames} frame; correzione di frequenza {centring.CorrectionHz:0} Hz; righe di chiamata {Interlocked.Read(ref _slotLines)}, pacchetti audio {Interlocked.Read(ref _audioPackets)}");
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (Exception ex) { AppLog.Write("DV", "ricezione interrotta: " + ex.Message); }
            finally { _running = false; _pipe = null; }
        }

        /// <summary>What the receivers have found since the start, in one line, for the log.</summary>
        public string Summary => _pipe is { } p ? $"DMR {p.DmrFrames}, P25 {p.P25Frames}, NXDN {p.NxdnFrames}, YSF {p.YsfFrames}, D-STAR {p.DStarFrames}, dPMR {p.DpmrFrames}, correzione {_correctionHz:0} Hz" : "nessun dato";
        private double _correctionHz;

        private void PublishMonitor(short[] mono)
        {
            var bytes = StereoBytes(mono);
            foreach (var kv in _monitorSubscribers) kv.Value.Writer.TryWrite(bytes);
        }

        private static byte[] StereoBytes(short[] mono)
        {
            var bytes = new byte[mono.Length * 4];
            for (var i = 0; i < mono.Length; i++) { var lo = (byte)(mono[i] & 0xFF); var hi = (byte)((mono[i] >> 8) & 0xFF); bytes[4 * i] = lo; bytes[4 * i + 1] = hi; bytes[4 * i + 2] = lo; bytes[4 * i + 3] = hi; }
            return bytes;
        }

        /// <summary>Audio of the plain FM demodulation of the channel (same format as <see cref="Subscribe"/>): the noise of a digital signal, or the silence of a free channel.</summary>
        public (Guid Id, ChannelReader<byte[]> Reader) SubscribeMonitor()
        {
            var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
            var id = Guid.NewGuid();
            _monitorSubscribers[id] = channel;
            return (id, channel.Reader);
        }

        public void UnsubscribeMonitor(Guid id)
        {
            if (_monitorSubscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
        }

        /// <summary>The decoder's own enrichment of an event line (callsign, talkgroup name), for callers that run the receivers on their own I/Q.</summary>
        public string Enrich(string text) => EnrichWithCallsign(text);

        private void PublishAudio(short[] mono)
        {
            var bytes = new byte[mono.Length * 4];
            for (var i = 0; i < mono.Length; i++) { var lo = (byte)(mono[i] & 0xFF); var hi = (byte)((mono[i] >> 8) & 0xFF); bytes[4 * i] = lo; bytes[4 * i + 1] = hi; bytes[4 * i + 2] = lo; bytes[4 * i + 3] = hi; }
            Interlocked.Increment(ref _audioPackets);
            foreach (var kv in _subscribers) kv.Value.Writer.TryWrite(bytes);
        }

        // Feeds one decoded-event line through the same callsign-enrichment and notification path as a real
        // dsd-neo line - for replaying a saved log and for the desktop demo generator.
        public void InjectEventLine(string text)
        {
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            var enriched = EnrichWithCallsign(text);
            _broadcaster.Publish("dv.event", new { timestamp, text = enriched });
            EventReceived?.Invoke(timestamp, enriched);
        }

        public void Stop()
        {
            _cts?.Cancel();
            _running = false;
            try { _client?.Dispose(); } catch { }
            _client = null;
            foreach (var kv in _subscribers) kv.Value.Writer.TryComplete();
            _subscribers.Clear();
            foreach (var kv in _monitorSubscribers) kv.Value.Writer.TryComplete();
            _monitorSubscribers.Clear();
        }

        public (Guid Id, ChannelReader<byte[]> Reader) Subscribe()
        {
            var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
            });
            var id = Guid.NewGuid();
            _subscribers[id] = channel;
            return (id, channel.Reader);
        }

        public void Unsubscribe(Guid id)
        {
            if (_subscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
        }

        // Appends "(CALLSIGN, City, Country)" after the first plausible DMR radio ID found in an
        // event line, resolved via RadioID.net's downloaded directory (DmrUserDirectory) - a
        // no-op (returns the line unchanged) for non-DMR events, unrecognized IDs, or while the
        // directory is still downloading/parsing on first run.
        private string EnrichWithCallsign(string text)
        {
            // The source radio ID identifies the station; the first long digit run in a DMR line is usually the
            // target talkgroup ("TGT: 00000222; SRC: 02223846"), so look at SRC first.
            var match = SrcRegex.Match(text);
            if (!match.Success) match = DmrIdRegex.Match(text);

            // talkgroup name (BrandMeister list), when the line carries a target
            var tgName = "";
            if (TgtRegex.Match(text) is { Success: true } tgt && uint.TryParse(tgt.Groups[1].Value, out var tgId)
                && _dmrUsers.TryLookupTalkgroup(tgId, out var name) && !string.IsNullOrWhiteSpace(name))
                tgName = $"TG {tgId}: {name}";

            var who = "";
            if (match.Success && uint.TryParse(match.Groups[1].Value, out var radioId)
                && _dmrUsers.TryLookup(radioId, out var info) && !string.IsNullOrEmpty(info.Callsign))
            {
                var location = string.Join(", ", new[] { info.City, info.Country }.Where(s => !string.IsNullOrEmpty(s)));
                who = location.Length > 0 ? $"{info.Callsign}, {location}" : info.Callsign;
            }
            var parts = new[] { who, tgName }.Where(x => x.Length > 0).ToList();
            return parts.Count > 0 ? $"{text} ({string.Join(" · ", parts)})" : text;
        }

        /// <summary>
        /// One readable line for the Panadapter's digital voice card from a receiver event: who is talking (callsign, name, city) and to which talkgroup for DMR, the callsigns of the other modes as
        /// they are; null for the technical lines ("DMR signal, 11 voice synchronisations", colour codes...), which say nothing to the listener.
        /// </summary>
        public string? DescribeEvent(string text)
        {
            if (text.Contains(" signal", StringComparison.Ordinal) && !text.Contains("TGT", StringComparison.Ordinal)) return null;
            if (text.StartsWith("DMR TGT", StringComparison.Ordinal))
            {
                var src = SrcRegex.Match(text); var tgt = TgtRegex.Match(text);
                if (!src.Success || !uint.TryParse(src.Groups[1].Value, out var radioId)) return null;
                var tg = "";
                if (tgt.Success && uint.TryParse(tgt.Groups[1].Value, out var tgId))
                    tg = _dmrUsers.TryLookupTalkgroup(tgId, out var tgName) && !string.IsNullOrWhiteSpace(tgName) ? $"TG {tgId} {tgName}" : $"TG {tgId}";
                if (_dmrUsers.TryLookup(radioId, out var info) && !string.IsNullOrEmpty(info.Callsign))
                {
                    var name = string.Join(" ", new[] { info.FirstName, info.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    var where = string.Join(", ", new[] { info.City, info.Country }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    return string.Join(" · ", new[] { info.Callsign, name, where, tg }.Where(x => x.Length > 0));
                }
                return string.Join(" · ", new[] { $"ID {radioId}", tg }.Where(x => x.Length > 0));
            }
            return text;
        }

        /// <summary>The repeater (from RadioID.net's list) that transmits on this frequency, or null: "IR2UGB · Brescia".</summary>
        public string? RepeaterAt(long frequencyHz)
        {
            // the Italian table first (the repeaters of the country the listener is in), then the world list of RadioID.net
            var hits = DigitalRepeaterTable.All.Where(r => Math.Abs(r.FrequencyHz - frequencyHz) <= 1_000).ToList();
            if (hits.Count > 0)
            {
                var it = hits[0];
                var place = _dmrUsers.Repeaters.FirstOrDefault(r => string.Equals(r.Callsign, it.Callsign, StringComparison.OrdinalIgnoreCase))?.City;
                return string.IsNullOrWhiteSpace(place) ? it.Callsign : it.Callsign + " · " + place;
            }
            DmrRepeaterInfo? best = null; var bestDiff = 3_000.0;
            foreach (var r in _dmrUsers.Repeaters)
            {
                var d = Math.Abs(r.FrequencyMHz * 1e6 - frequencyHz);
                if (d < bestDiff) { bestDiff = d; best = r; }
            }
            return best == null ? null : string.Join(" · ", new[] { best.Callsign, best.City }.Where(x => !string.IsNullOrWhiteSpace(x)));
        }

        private readonly Dictionary<int, (uint Tgt, uint Src, DateTime At)> _lastSlotSeen = new();
        private long _slotLines, _audioPackets;

        // Raised (background thread) while a DMR call is heard: slot, target talkgroup, source radio ID.
        public event Action<int, uint, uint>? DmrActivity;

        private void OnDmrActivity(int slot, uint tgt, uint src)
        {
            if (src == 0) return;
            Interlocked.Increment(ref _slotLines);
            var now = DateTime.Now;
            var cc = _pipe?.ColourCode ?? 0;
            lock (_lastSlotSeen)
            {
                var isNew = !_lastSlotSeen.TryGetValue(slot, out var prev) || prev.Src != src || prev.Tgt != tgt || now - prev.At > TimeSpan.FromSeconds(3);
                if (!isNew && now - prev.At < TimeSpan.FromMilliseconds(300)) return;
                _lastSlotSeen[slot] = (tgt, src, now);
                if (isNew)
                    InjectEventLine($"DMR TGT: {tgt:D8}; SRC: {src:D8}; CC: {cc:D2}; Group;  Slot {slot}");
            }
            DmrActivity?.Invoke(slot, tgt, src);
        }

        public void Dispose() => Stop();
    }
}
