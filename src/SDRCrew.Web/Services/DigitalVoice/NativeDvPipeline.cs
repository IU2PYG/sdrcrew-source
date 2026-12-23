using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.DigitalVoice.Native;

namespace SDRCrew.Web.Services.DigitalVoice
{
    /// <summary>
    /// All the native digital voice receivers side by side on one 48 kHz baseband channel (the "auto detect" of the Digital Voice tab): DMR, P25 phase 1, NXDN (4800 and 2400 baud),
    /// Yaesu System Fusion, M17, D-STAR and dPMR. Whichever decodes real frames reports them as event lines; the voice of one protocol at a time (the first to speak, held until it has been silent for
    /// 1.5 s) is passed on as 8 kHz mono audio. No other program is involved. Encrypted voice is never decoded: it is only reported.
    /// </summary>
    public sealed class NativeDvPipeline
    {
        public const int SampleRateHz = 48_000;

        private readonly Action<string> _event; private readonly Action<int, uint, uint> _dmrActivity; private readonly Action<short[]> _audio;
        private readonly DmrReceiver _dmr = new(SampleRateHz);
        private readonly GmskDemodulator _gmsk9600 = new(SampleRateHz, 9600);
        private readonly EdacsReceiver _edacs = new();
        private readonly X2TdmaReceiver _x2 = new();
        private readonly DmrDataAssembler _dmrData = new();
        private readonly DmrTalkerInfo _talker = new();
        private readonly M17Receiver _m17 = new(); private readonly P25Receiver _p25 = new(); private readonly NxdnReceiver _nxdn96 = new(), _nxdn48 = new(); private readonly YsfReceiver _ysf = new(); private readonly DStarReceiver _dstar = new(); private readonly DpmrReceiver _dpmr = new(); private readonly P25Phase2Receiver _p25p2 = new(); private readonly HdqpskDemodulator _demod6000 = new(48000); private readonly System.Collections.Generic.List<float> _levels6000 = new();
        private int _p25Wacn = -1, _p25System = -1, _p25p2Channel; private long _p25p2Heard;
        private readonly AmbePlus2Decoder[] _dmrAmbe = { new(), new(), new() };
        private readonly List<float> _levels = new();
        private readonly Dictionary<string, DateTime> _lastLine = new();
        private string _owner = ""; private DateTime _ownerAt = DateTime.MinValue;
        private bool _p25Encrypted;

        /// <summary>Follows the calls of a P25 trunked system when it is enabled (the engine does the tuning).</summary>
        public P25Trunker Trunker { get; } = new();
        /// <summary>The same for a DMR trunked system (Tier III, Connect Plus), with the channel list given by the user.</summary>
        public DmrTrunker DmrTrunker { get; } = new();
        /// <summary>Both followers: only one of them follows a call at a time.</summary>
        public NxdnTrunker NxdnTrunker { get; } = new();
        public System.Collections.Generic.IReadOnlyList<TrunkerBase> Trunkers => _trunkers ??= new TrunkerBase[] { Trunker, DmrTrunker, NxdnTrunker };
        private TrunkerBase[]? _trunkers;

        /// <summary>The D-STAR receiver, for diagnostics and tests.</summary>
        public DStarReceiver DStar => _dstar;
        /// <summary>The DMR receiver, for diagnostics and tests.</summary>
        public DmrReceiver Dmr => _dmr;

        public int ColourCode => _dmr.ColourCode ?? 0;

        /// <summary>Per protocol: how many frames were decoded (for the log and the status line).</summary>
        public long DmrFrames => _dmr.VoiceBursts + _dmr.DataBursts;
        public long P25Frames => _p25.Frames;
        public long NxdnFrames => _nxdn96.Frames + _nxdn48.Frames;
        public long YsfFrames => _ysf.Frames;
        public long DStarFrames => _dstar.Frames;
        public long M17Frames => _m17.Frames;
        public long DpmrFrames => _dpmr.Frames;
        public long EdacsFrames => _edacs.Frames;
        public long ProVoiceFrames => _edacs.VoiceFrames;
        public long X2TdmaFrames => _x2.Frames;
        public long P25Phase2Frames => _p25p2.Frames;

        public NativeDvPipeline(Action<string> eventLine, Action<int, uint, uint> dmrActivity, Action<short[]> audio)
        {
            _event = eventLine; _dmrActivity = dmrActivity; _audio = audio;
            _dmr.LinkControlReceived += lc =>
            {
                if (lc.Terminator || lc.Target == 0 && lc.Source == 0) return;
                var slot = lc.Slot is 1 or 2 ? lc.Slot : 1;
                if (!DmrCallConfirmed(slot, lc)) return;
                _dmrActivity(slot, (uint)lc.Target, (uint)lc.Source);
            };
            _dmr.VoiceBurstReceived += OnDmrVoice;
            _dmr.DataBlockReceived += b => _dmrData.Burst(b.Slot, b.DataType, b.Bits);
            _dmr.TalkerInfoReceived += (slot, lc) => { if (_talker.Add(slot, lc) is { } line) Line($"DMR slot {(slot is 1 or 2 ? slot : 1)} {line}", 20); };
            _dmr.CsbkReceived += c => { if (c.CrcOk && c.Name.Length > 0) Line($"DMR control channel (slot {(c.Slot is 1 or 2 ? c.Slot : 1)}, colour code {c.ColourCode}): {c.Name}"+ (c.Target is { } t ? $", to {t}" : "") + (c.Source is { } sr ? $", from {sr}" : ""), 30); };
            _dmr.BurstReceived += b => { if (b.Kind == DmrBurstKind.DataSync && b.DataType is 1 or 2 && b.PayloadOk) _talker.Reset(b.Slot); };
            _dmrData.MessageReceived += (slot, text) => Line($"DMR slot {(slot is 1 or 2 ? slot : 1)} {text}", 10);
            _dmr.BurstReceived += OnDmrBurst;
            _p25.LinkControlReceived += lc =>
            {
                if (lc.Text.Length > 0) { Line($"P25 NAC {lc.Nac:X3} link control: {lc.Text}", 30); return; }
                _p25Encrypted = lc.Encrypted; Line($"P25 NAC {lc.Nac:X3}: {lc}", 3);
            };
            _p25.HeaderReceived += h => { _p25Encrypted = h.Encrypted; Line($"P25 NAC {h.Nac:X3} header: {h}", 3); };
            _p25.EncryptionSyncReceived += es => { _p25Encrypted = es.Encrypted; };
            _p25.TsbkReceived += t => { if (t.Mfid <= 1 && P25ControlText.Describe(t.Bytes) is { Length: > 0 } text) Line($"P25 NAC {t.Nac:X3} control channel: {text}", 30); };
            _p25.VoiceReceived += v => { Trunker.OnVoice(); if (!_p25Encrypted) Voice("P25", v.Pcm); };
            _p25.TsbkReceived += Trunker.OnTsbk;
            Trunker.Info += text => Line(text, 0);
            DmrTrunker.Info += text => Line(text, 0);
            NxdnTrunker.Info += text => Line(text, 0);
            foreach (var tr in Trunkers) { var self = tr; tr.OtherBusy = () => Trunkers.Any(o => !ReferenceEquals(o, self) && o.Following); }
            _dmr.CsbkReceived += DmrTrunker.OnCsbk;
            _dmr.VoiceBurstReceived += _ => DmrTrunker.OnVoice();
            Hook(_nxdn96); Hook(_nxdn48);
            _ysf.CallReceived += c => Line($"YSF {c.Source} -> {c.Destination}", 4);
            _ysf.VoiceReceived += v => Voice("YSF", v.Pcm);
            _m17.LsfReceived += l => Line("M17 " + l, 4);
            _m17.VoiceReceived += v => Voice("M17", v.Pcm);
            _dstar.HeaderReceived += h => Line("D-STAR " + h, 4);
            _dstar.TextReceived += t => Line("D-STAR message: " + t, 4);
            _dstar.PositionReceived += (who, lat, lon) => Line("D-STAR position: " + who + " " + lat.ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture) + ", " + lon.ToString("0.00000", System.Globalization.CultureInfo.InvariantCulture), 4);
            _dstar.VoiceReceived += v => Voice("D-STAR", v.Pcm);
            _dpmr.CallReceived += c => { if (c.Calling.Length > 0 || c.Called.Length > 0) Line("dPMR " + c, 4); };
            _dpmr.CallEnded += () => Line("dPMR end of transmission", 4);
            _dpmr.VoiceReceived += pcm => Voice("dPMR", pcm);
            _edacs.MessageReceived += m => Line("EDACS " + m, 4);
            _edacs.VoiceReceived += pcm => Voice("ProVoice", pcm);
            _x2.CallReceived += c => Line("X2-TDMA " + c, 4);
            _x2.VoiceReceived += pcm => Voice("X2-TDMA", pcm);
            // the phase 1 control channel gives the code that descrambles the phase 2 voice channels of the same system
            _p25.TsbkReceived += t => { if (t.Wacn > 0) { _p25Wacn = t.Wacn; _p25System = t.SystemId; } if (_p25Wacn > 0) _p25p2.SetNetwork(_p25Wacn, _p25System, t.Nac); };
            _p25p2.CallReceived += c => { if (c.Group >= 0) Line("P25 phase 2 " + c, 4); };
            _p25p2.NetworkReceived += (w, s, n) => Line($"P25 phase 2: WACN {w:X5} sys {s:X3} NAC {n:X3}", 60);
            _p25p2.VoiceReceived += (channel, pcm) =>
            {
                // two conversations share the carrier: one is followed until it has been silent for a while
                if (channel != _p25p2Channel && _p25p2.Frames - _p25p2Heard < 3) return;
                _p25p2Channel = channel; _p25p2Heard = _p25p2.Frames; Trunker.OnVoice(); Voice("P25 phase 2", pcm);
            };
        }

        // The link control of a call header is protected by a Reed-Solomon code and is believed at once. The one embedded in the voice superframes only has a 5 bit checksum: a damaged one
        // passes now and then (1 in 31) with an invented source and talkgroup, and every such line used to open a new row of the Transmissions table. An embedded one is therefore believed only when it
        // repeats what is already established on the slot, or when the same new pair is seen twice in a row.
        private readonly Dictionary<int, (int Tgt, int Src, DateTime At)> _dmrCall = new();
        private readonly Dictionary<int, (int Tgt, int Src, DateTime At, int Count)> _dmrCandidate = new();
        private bool DmrCallConfirmed(int slot, DmrLinkControl lc)
        {
            var now = DateTime.UtcNow;
            if (!lc.Embedded) { _dmrCall[slot] = (lc.Target, lc.Source, now); _dmrCandidate.Remove(slot); return true; }
            if (_dmrCall.TryGetValue(slot, out var cur) && cur.Tgt == lc.Target && cur.Src == lc.Source && (now - cur.At).TotalSeconds < 10) { _dmrCall[slot] = (cur.Tgt, cur.Src, now); return true; }
            if (_dmrCandidate.TryGetValue(slot, out var c) && c.Tgt == lc.Target && c.Src == lc.Source && (now - c.At).TotalSeconds < 10)
            {
                if (c.Count + 1 >= 2) { _dmrCall[slot] = (lc.Target, lc.Source, now); _dmrCandidate.Remove(slot); return true; }
                _dmrCandidate[slot] = (c.Tgt, c.Src, now, c.Count + 1); return false;
            }
            _dmrCandidate[slot] = (lc.Target, lc.Source, now, 1);
            return false;
        }

        // A DMR signal is reported as soon as it is clearly there, even before any call (who talks to whom) has been read: a data burst whose slot type passed its Golay code (that also gives the colour
        // code), or several synchronised voice bursts in a few seconds. The Frequency sweep and the channel scanner count any such line as "something digital is here"; the Transmissions table
        // ignores it (it has no source ID). Without this a carrier whose call headers were missed was thrown away as "no digital signal".
        private readonly Queue<DateTime> _dmrSyncTimes = new();
        private readonly Dictionary<int, DateTime> _dmrCcSeen = new();
        private void OnDmrBurst(DmrBurst b)
        {
            var now = DateTime.UtcNow;
            if (b.Kind == DmrBurstKind.DataSync && b.ColourCode >= 0 && b.DataType >= 0)
            {
                // noise on another kind of channel (a D-STAR repeater, say) passes the Golay check now and then with a random colour code: it counts only when the same colour code is read twice within 10 s
                if (_dmrCcSeen.TryGetValue(b.ColourCode, out var prev) && (now - prev).TotalSeconds <= 10) Line($"DMR signal, colour code {b.ColourCode:D2}", 60);
                _dmrCcSeen[b.ColourCode] = now;
                return;
            }
            if (b.Kind != DmrBurstKind.VoiceSync) return;
            _dmrSyncTimes.Enqueue(now); while (_dmrSyncTimes.Count > 0 && (now - _dmrSyncTimes.Peek()).TotalSeconds > 20) _dmrSyncTimes.Dequeue();
            if (_dmrSyncTimes.Count >= 6) Line($"DMR signal, {_dmrSyncTimes.Count} voice synchronisations", 60);
        }

        private void Hook(NxdnReceiver rx)
        {
            rx.MessageReceived += m => { if (m.Detail.Length > 0) Line("NXDN control channel " + m, 30); else if (m.Source >= 0 || m.Name.StartsWith("VCALL", StringComparison.Ordinal)) Line("NXDN " + m, 3); };
            rx.MessageReceived += NxdnTrunker.OnMessage;
            rx.VoiceReceived += v => { NxdnTrunker.OnVoice(); Voice("NXDN", v.Pcm); };
        }

        // one event line per distinct text within the quiet time (a call is repeated in every superframe)
        private void Line(string text, int quietSeconds)
        {
            var now = DateTime.UtcNow;
            if (_lastLine.TryGetValue(text, out var at) && (now - at).TotalSeconds < quietSeconds) return;
            _lastLine[text] = now; if (_lastLine.Count > 200) _lastLine.Clear();
            _event(text);
        }

        private void Voice(string owner, short[] pcm)
        {
            var now = DateTime.UtcNow;
            if (_owner != owner && (now - _ownerAt).TotalSeconds < 1.5) return;      // another protocol is speaking
            _owner = owner; _ownerAt = now; EmitAudio(pcm);
        }

        // The voice is played by a sound player that fills its queue and, when the queue runs dry, goes silent until it has filled it again: one lost voice burst (60 ms) used to become a
        // gap of a third of a second. The clock below is the moment the audio sent so far runs out; when a burst arrives later than that, the missing time is sent as silence first, so the
        // player's queue keeps its level and the loss stays as short as it really was (what a hardware vocoder does with a lost frame).
        private DateTime _audioClock = DateTime.MinValue;
        private void EmitAudio(short[] pcm)
        {
            var now = DateTime.UtcNow;
            var late = (now - _audioClock).TotalMilliseconds;
            if (_audioClock == DateTime.MinValue || late >= 600) _audioClock = now;                      // a new call
            else if (late > 30) { _audio(Conceal(late)); _audioClock = now; }                           // one or more lost bursts: the last frame fading out (up to 120 ms), then silence
            else if (late > 0) _audioClock = now;
            _audioClock = _audioClock.AddMilliseconds(pcm.Length / 8.0);
            if (pcm.Length >= 80) _lastFrame = pcm;
            _audio(pcm);
        }

        // Packet-loss concealment: a hole of a few tens of ms in the speech is much less noticeable as the last frame repeated and fading than as a hard silence
        private short[] _lastFrame = Array.Empty<short>();
        private short[] Conceal(double ms)
        {
            var n = (int)(ms * 8); var o = new short[n];
            if (_lastFrame.Length == 0 || ms > 120) return o;
            var pos = 0; var g = 0.6;
            while (pos < n) { var len = Math.Min(_lastFrame.Length, n - pos); for (var i = 0; i < len; i++) o[pos + i] = (short)(_lastFrame[i] * g); pos += len; g *= 0.6; }
            return o;
        }

        private readonly Queue<int> _ccRecent = new();
        private int _dmrSlot;
        private readonly long[] _dmrLastBurst = new long[3];
        private void OnDmrVoice(DmrVoiceBurst b)
        {
            if (b.Privacy == true) return;                                              // privacy (scrambling) flag: reported by the link control, never decoded
            // A synchronisation pattern that fits by chance in noise starts a "superframe" that no repeater sent, and its 60 ms blips of vocoder noise were then repeated and faded by the concealment
            // ("robotic stutter"). So a superframe plays only when something says it is real: it starts exactly where the one before says (whole superframes of 6 x 288 symbols, which noise does
            // not do), or one of its embedded fields reads the colour code of the repeater. Its bursts wait until then. Once accepted, all of its bursts play: on a weak signal the colour code of a
            // single burst is often misread, and dropping those bursts threw away three quarters of the speech of a real weak recording.
            if (b.ColourCode >= 0) { _ccRecent.Enqueue(b.ColourCode); if (_ccRecent.Count > 24) _ccRecent.Dequeue(); }
            var sl = Math.Clamp(b.Slot, 0, 2);
            var pending = _dmrPending[sl];
            if (b.Index == 0)
            {
                // compared with the last few superframes of either slot: on a weak signal the slot number itself is often misread
                _dmrConfirmed[sl] = _dmrStarts.Any(prev => { var d = b.SymbolIndex - prev; var n = (long)Math.Round(d / 1728.0); return n is >= 1 and <= 6 && Math.Abs(d - n * 1728) <= 4; });
                _dmrStarts.Enqueue(b.SymbolIndex); if (_dmrStarts.Count > 6) _dmrStarts.Dequeue();
                // the superframe waiting on this slot is proven real by this one when they are whole superframes apart: it plays now, so the first one of a chain is not lost
                if (_dmrConfirmed[sl] && pending.Count > 0)
                {
                    var d = b.SymbolIndex - pending[0].SymbolIndex; var n = (long)Math.Round(d / 1728.0);
                    if (n is >= 1 and <= 6 && Math.Abs(d - n * 1728) <= 4) foreach (var held in pending) PlayDmr(held);
                }
                pending.Clear();
            }
            else if (!_dmrConfirmed[sl] && b.ColourCode >= 0 && (_ccRecent.Count < 8 || b.ColourCode == _ccRecent.GroupBy(x => x).OrderByDescending(g => g.Count()).First().Key))
                _dmrConfirmed[sl] = true;
            if (!_dmrConfirmed[sl]) { if (pending.Count < 6) pending.Add(b); return; }
            foreach (var held in pending) PlayDmr(held);
            pending.Clear();
            PlayDmr(b);
        }

        private readonly List<DmrVoiceBurst>[] _dmrPending = { new(), new(), new() };
        private readonly Queue<long> _dmrStarts = new();
        private readonly bool[] _dmrConfirmed = new bool[3];

        /// <summary>Which DMR time slot is played: 0 = automatic (whoever starts first), 1 or 2 = only that one.</summary>
        public int DmrSlotChoice { get => _dmrSlotChoice; set => _dmrSlotChoice = value is 1 or 2 ? value : 0; }
        private volatile int _dmrSlotChoice;

        /// <summary>The slot (1 or 2; direct mode counts as 1) whose voice has just started playing.</summary>
        public event Action<int>? DmrSlotHeard;
        private int _heardSlot; private DateTime _heardAt;

        private void PlayDmr(DmrVoiceBurst b)
        {
            var choice = _dmrSlotChoice;
            if (choice != 0 && b.Slot != 0 && b.Slot != choice) return;             // direct mode has no slot number: always played
            var now = DateTime.UtcNow;
            if (_owner != "DMR" && (now - _ownerAt).TotalSeconds < 1.5) return;
            if (choice == 0 && _owner == "DMR" && _dmrSlot != b.Slot && (now - _ownerAt).TotalSeconds < 1.5) return;   // the other time slot is being listened to
            _dmrSlot = b.Slot;
            var heard = b.Slot == 2 ? 2 : 1;
            if (heard != _heardSlot || (now - _heardAt).TotalSeconds > 1.5) { _heardSlot = heard; DmrSlotHeard?.Invoke(heard); }
            _heardAt = now;
            var si = Math.Clamp(b.Slot, 0, 2);
            var dec = _dmrAmbe[si];
            // a burst whose synchronisation was lost leaves a hole of 3 vocoder frames (60 ms) in the audio: fill it with the faded previous frame so the speech does not jump
            if (_dmrLastBurst[si] > 0)
            {
                var missed = (int)Math.Round((b.SymbolIndex - _dmrLastBurst[si]) / 288.0) - 1;
                if (missed >= 1 && missed <= 4) for (var m = 0; m < missed * 3; m++) Voice("DMR", dec.Conceal());
            }
            _dmrLastBurst[si] = b.SymbolIndex;
            foreach (var f in b.VocoderBits) Voice("DMR", dec.Decode(f));
        }

        // "<PROTOCOL> signal" lines for the protocols that have no DMR-style burst event: valid frames (CRC / FEC passed, none on noise) counted over a few seconds
        private readonly Dictionary<string, (long Count, DateTime At, int Run)> _frameWatch = new();
        private void WatchFrames(string name, long count, int needed)
        {
            var now = DateTime.UtcNow;
            if (!_frameWatch.TryGetValue(name, out var w)) { _frameWatch[name] = (count, now, 0); return; }
            if (count == w.Count) { if ((now - w.At).TotalSeconds > 10) _frameWatch[name] = (count, now, 0); return; }
            var run = (now - w.At).TotalSeconds <= 10 ? w.Run + (int)Math.Min(count - w.Count, 50) : (int)Math.Min(count - w.Count, 50);
            _frameWatch[name] = (count, now, run);
            if (run >= needed) { Line(name + " signal", 60); _frameWatch[name] = (count, now, 0); }
        }

        private readonly DsdNeoChannel _p25In = DsdNeoChannel.P25(), _nxdn96In = DsdNeoChannel.Nxdn96(), _nxdn48In = DsdNeoChannel.Nxdn48(), _ysfIn = DsdNeoChannel.Ysf(), _m17In = DsdNeoChannel.M17(), _dpmrIn = DsdNeoChannel.Dpmr(), _x2In = DsdNeoChannel.X2Tdma();
        private readonly List<float> _p25Levels = new(), _nxdn96Levels = new(), _nxdn48Levels = new(), _ysfLevels = new(), _m17Levels = new(), _dpmrLevels = new(), _x2Levels = new();
        private DsdNeoFrontEnd? _wide, _narrow;
        private DsdNeoFrontEnd _front12k5 => _wide ??= new DsdNeoFrontEnd(48000, DsdNeoFrontEnd.Cutoff12k5, d => { _p25In.Push(d, _p25Levels); _nxdn96In.Push(d, _nxdn96Levels); _ysfIn.Push(d, _ysfLevels); _m17In.Push(d, _m17Levels); _x2In.Push(d, _x2Levels); });
        private DsdNeoFrontEnd _front6k25 => _narrow ??= new DsdNeoFrontEnd(48000, DsdNeoFrontEnd.Cutoff6k25, d => { _nxdn48In.Push(d, _nxdn48Levels); _dpmrIn.Push(d, _dpmrLevels); });

        // as DSD-neo, which names a signal from its synchronisation words, before any frame is decoded: two P25 words, or three of YSF, close together
        private long _p25Syncs, _ysfSyncs; private readonly List<DateTime> _p25SyncAt = new(), _ysfSyncAt = new();
        private void WatchSyncs(string name, long count, ref long seen, List<DateTime> at, int needed, double seconds)
        {
            if (count == seen) return;
            var now = DateTime.UtcNow;
            for (var k = Math.Min(count - seen, needed); k > 0; k--) at.Add(now);
            seen = count; at.RemoveAll(t => (now - t).TotalSeconds > seconds);
            if (at.Count >= needed) { Line(name + " signal", 60); at.Clear(); }
        }

        /// <summary>Feeds one block of baseband I/Q at 48 kHz.</summary>
        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q)
        {
            _dmr.Process(i, q);
            // P25, NXDN, YSF, M17, dPMR and X2-TDMA: each through DSD-neo's reception of its own protocol
            _p25Levels.Clear(); _nxdn96Levels.Clear(); _ysfLevels.Clear(); _m17Levels.Clear(); _x2Levels.Clear(); _nxdn48Levels.Clear(); _dpmrLevels.Clear();
            _front12k5.Process(i, q); _front6k25.Process(i, q);
            if (_p25Levels.Count > 0) _p25.Process(_p25Levels);
            if (_nxdn96Levels.Count > 0) _nxdn96.Process(_nxdn96Levels);
            if (_ysfLevels.Count > 0) _ysf.Process(_ysfLevels);
            if (_m17Levels.Count > 0) _m17.Process(_m17Levels);
            if (_x2Levels.Count > 0) _x2.Process(_x2Levels);
            if (_nxdn48Levels.Count > 0) _nxdn48.Process(_nxdn48Levels);
            if (_dpmrLevels.Count > 0) _dpmr.Process(_dpmrLevels);
            WatchSyncs("P25", _p25In.Synced, ref _p25Syncs, _p25SyncAt, 2, 2); WatchSyncs("YSF", _ysfIn.Synced, ref _ysfSyncs, _ysfSyncAt, 3, 1);
            _levels6000.Clear(); _demod6000.Process(i, q, _levels6000);
            if (_levels6000.Count > 0) _p25p2.Process(_levels6000);
            _dstar.Process(i, q);
            _levels.Clear(); _gmsk9600.Process(i, q, _levels);
            if (_levels.Count > 0) _edacs.Process(_levels);
            Trunker.Advance(i.Length / (double)SampleRateHz); DmrTrunker.Advance(i.Length / (double)SampleRateHz); NxdnTrunker.Advance(i.Length / (double)SampleRateHz);
            WatchFrames("P25", _p25.Frames, 3); WatchFrames("NXDN", _nxdn96.Frames + _nxdn48.Frames, 3); WatchFrames("YSF", _ysf.Frames, 2); WatchFrames("D-STAR", _dstar.Frames, 3); WatchFrames("M17", _m17.LsfFrames, 1); WatchFrames("dPMR", _dpmr.Frames, 2); WatchFrames("P25 phase 2", _p25p2.Frames, 2); WatchFrames("EDACS", _edacs.Frames, 3); WatchFrames("ProVoice", _edacs.VoiceFrames, 2); WatchFrames("X2-TDMA", _x2.Frames, 2);
        }
    }
}
