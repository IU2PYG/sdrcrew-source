using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    public enum DmrBurstKind { VoiceSync, DataSync }

    /// <summary>One synchronised burst found in the symbol stream.</summary>
    public sealed record DmrBurst(long SymbolIndex, string Sync, DmrBurstKind Kind, int ColourCode, int DataType, string DataTypeName, bool PayloadOk)
    {
        /// <summary>Time slot (1 or 2) of a base-station burst, from the TC bit of the CACH before it; 0 when there is no CACH (direct mode) or it could not be read.</summary>
        public int Slot { get; init; }
    }

    /// <summary>Link control of a voice call: sent in the voice LC header (start) and in the terminator with LC (end). ETSI TS 102 361-1 clause 7.1.</summary>
    public sealed record DmrLinkControl(string Sync, int ColourCode, bool Terminator, int Flco, int Fid, int ServiceOptions, int Target, int Source, bool GroupCall, bool Emergency, bool Encrypted)
    {
        public int Slot { get; init; }
        /// <summary>True when it came from the embedded signalling of a voice superframe (late entry), not from a header or terminator.</summary>
        public bool Embedded { get; init; }
    }

    /// <summary>One voice burst of a superframe (A..F = index 0..5): three vocoder frames of 72 bits each, plus the EMB field of the bursts B..F. The vocoder frames are not decoded here.</summary>
    public sealed record DmrVoiceBurst(long SymbolIndex, int Index, string Sync, byte[][] VocoderBits, int ColourCode, bool? Privacy, int Lcss) { public int Slot { get; init; } }

    /// <summary>Control signalling block (CSBK): 96 bits = last block, protect flag, opcode (6), feature set (8), 8 bytes of content, CRC-CCITT.</summary>
    public sealed record DmrDataBlock(int Slot, int DataType, byte[] Bits);

    public sealed record DmrCsbk(string Sync, int ColourCode, int Opcode, int Fid, bool LastBlock, byte[] Content, bool CrcOk, string Name, int? Target, int? Source)
    {
        public int Slot { get; init; }
    }

    /// <summary>
    /// DMR receive chain, ported from DSD-neo (GPL-3.0-or-later, Copyright (C) arancormonk and contributors; derived from DSD, Copyright (C) 2010 DSD Author, ISC): baseband I/Q of one channel
    /// (48 kHz) -> FM discriminator -> symbols (see DsdNeoSymbolSampler) -> synchronisation patterns -> burst loops of base and mobile station, colour-code gate. Patterns
    /// (ETSI TS 102 361-1 table 9.2) -> slot type (Golay 20,8) -> BPTC (196,96) -> link control (Reed-Solomon 12,9) and CSBK (CRC-CCITT).
    /// </summary>
    public sealed class DmrReceiver
    {
        private static readonly (string name, string hex, bool data)[] Patterns =
        {
            ("BS voice", "755FD7DF75F7", false), ("BS data", "DFF57D75DF5D", true), ("MS voice", "7F7D5DD57DFD", false), ("MS data", "D5D7F77FD757", true),
            ("direct TS1 voice", "5D577F7757FF", false), ("direct TS1 data", "F7FDD5DDFD55", true), ("direct TS2 voice", "7DFFD5F55D5F", false), ("direct TS2 data", "D7557F5FF7F5", true),
        };
        private static readonly int[][] PatternDibits = Array.ConvertAll(Patterns, p => ToDibits(p.hex));
        private static readonly string[] DataTypes = { "PI header", "Voice LC header", "Terminator with LC", "CSBK", "MBC header", "MBC continuation", "Data header", "Rate 1/2 data", "Rate 3/4 data", "Idle", "Rate 1 data" };

        private readonly DsdNeoSymbolSampler _sampler = new();
        private readonly DsdNeoFrontEnd _front;                // DSD-neo's radio path: channel filter, discriminator, carrier offset removal

        // reception state (DSD-neo: getFrameSync hunt, dmrBSBootstrap / dmrBS, dmrMSBootstrap / dmrMS, dmr_data_sync)
        private enum Mode { Hunt, DataTail, BsBootTail, BsLoop, MsBootTail, MsSkip, MsLoop }
        private Mode _mode;
        private readonly byte[] _b = new byte[144];          // the burst being read: CACH 12, payload 54, sync 24, payload 54
        private int _n;
        private long _burstStart;                            // symbol index of _b[0]
        private uint _signs; private int _own, _hunted;
        private readonly Superframes[] _sf = { new(), new(), new() };
        private sealed class Superframes { public readonly byte[][] Fields = new byte[4][]; public int Cc = -1; public string Sync = ""; }
        private int _slot;                                   // of the burst being read: 1 or 2, 0 for mobile/direct
        private readonly int[] _vc = new int[3]; private int _prevTc; private int _tcAgree, _tcDisagree, _skipCount;
        private bool _tactOk, _embOk; private readonly int[] _embMiss = new int[3];
        private int _msSkip, _msVc, _msSyncsAfterA; private Mode _msNext;
        private byte[]? _redundancy;
        private bool _anchorNext;                            // place the grid on the next mobile-station sync the hunt finds

        // colour-code confidence (DSD-neo dmr_confidence.c): voice is let through only after the same colour code has been read twice
        private bool _locked; private int _lockCc = 16, _candidateCc = 16, _candidateCount;
        private readonly bool[] _syncSeen = new bool[3], _voiceOpen = new bool[3]; private readonly int[] _voiceCount = new int[3];

        public event Action<DmrBurst>? BurstReceived;
        public event Action<DmrLinkControl>? LinkControlReceived;
        public event Action<DmrVoiceBurst>? VoiceBurstReceived;
        public event Action<DmrCsbk>? CsbkReceived;
        /// <summary>Data header and data blocks (data types 6, 7, 8 and 10) with their 196 coded bits, for <see cref="DmrDataAssembler"/>.</summary>
        public event Action<DmrDataBlock>? DataBlockReceived;
        /// <summary>The 9 bytes of a link control that carries the talker's name or position (FLCO 4 to 8).</summary>
        public event Action<int, byte[]>? TalkerInfoReceived;

        public long Symbols => _sampler.Symbols;
        public long VoiceBursts { get; private set; }
        public long DataBursts { get; private set; }
        public long PayloadsOk { get; private set; }
        public int? ColourCode { get; private set; }

        public DmrReceiver(double sampleRateHz = 48000) { _front = new DsdNeoFrontEnd(sampleRateHz, DsdNeoFrontEnd.Cutoff12k5, Feed); }

        private static int[] ToDibits(string hex) { var d = new List<int>(); foreach (var ch in hex) { var v = Convert.ToInt32(ch.ToString(), 16); d.Add(v >> 2); d.Add(v & 3); } return d.ToArray(); }

        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q) => _front.Process(i, q);

        private void Feed(float disc)
        {
            _sampler.Push(disc);
            while (_sampler.Ready) Symbol(_sampler.Next(_mode != Mode.Hunt));
        }

        private void Symbol(float symbol)
        {
            switch (_mode)
            {
                case Mode.Hunt: Hunt(symbol); break;
                case Mode.MsSkip: if (--_msSkip == 0) { _mode = _msNext; _n = 0; _burstStart = _sampler.Symbols; if (_mode == Mode.Hunt) StartHunt(); } break;
                default:
                    if (_n == 0) _burstStart = _sampler.Symbols - 1;
                    _b[_n++] = _sampler.Dibit(symbol);
                    if (_mode == Mode.BsLoop) BsLoop();
                    else if (_n == 144)
                    {
                        if (_mode == Mode.DataTail) { DataBurst(); AfterData(); }
                        else if (_mode == Mode.BsBootTail) BsBoot();
                        else if (_mode == Mode.MsBootTail) MsBoot();
                        else MsLoop();
                    }
                    break;
            }
        }

        // after a data burst the next burst's CACH and first half are read past before the hunt goes on; a mobile station also leaves the other slot's time and places the grid on its next sync
        private void AfterData()
        {
            if (_sync.StartsWith("BS")) Skip(66, Mode.Hunt);
            else { _anchorNext = true; Skip(144 + 66, Mode.Hunt); }
        }

        private void StartHunt() { _mode = Mode.Hunt; _n = 0; _own = 0; _signs = 0; }

        private static readonly uint[] PatternSigns = Array.ConvertAll(PatternDibits, p => { uint m = 0; foreach (var d in p) m = (m << 1) | (d == 1 ? 1u : 0u); return m; });
        private static readonly int[] VoiceDibits = PatternDibits[0], DataDibits = PatternDibits[1];

        private void Hunt(float symbol)
        {
            _signs = ((_signs << 1) | (symbol > 0 ? 1u : 0u)) & 0xFFFFFF;
            if (++_own < 24 || _sampler.Symbols < 90)
            {
                NoCarrierCheck(); return;
            }
            var p = Array.IndexOf(PatternSigns, _signs); var split = 0f;
            if (p < 0)
            {
                // not in DSD-neo's hunt: a signal off frequency has every level shifted, so the same exact match is also tried about the middle of the last 24 symbols
                float lo = float.MaxValue, hi = float.MinValue;
                for (var k = 0; k < 24; k++) { var v = _sampler.Back(k); lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
                split = (lo + hi) / 2; uint m = 0;
                for (var k = 23; k >= 0; k--) m = (m << 1) | (_sampler.Back(k) > split ? 1u : 0u);
                p = Array.IndexOf(PatternSigns, m);
            }
            if (p < 0) { NoCarrierCheck(); return; }
            _hunted = 0;
            var (name, _, isData) = Patterns[p];
            _sampler.Matched = true;
            _sampler.WarmStart(24, split);
            if (_anchorNext && name.StartsWith("MS")) _sampler.Anchor(PatternDibits[p]);
            _anchorNext = false;
            // the 66 symbols before the sync word, sliced again on the levels it gave
            for (var k = 0; k < 90; k++) _b[k] = _sampler.Dibit(_sampler.Back(89 - k));
            _n = 90; _burstStart = _sampler.Symbols - 90;
            _sync = name;
            if (isData) { _slot = name.StartsWith("BS") ? CachSlot() : 0; _mode = Mode.DataTail; }
            else if (name.StartsWith("BS"))
            {
                _slot = CachSlot();
                if (_slot == 0) { ConfidenceReset(); StartHunt(); return; }
                NoteVoiceSync(_slot);
                _mode = Mode.BsBootTail;
            }
            else { _slot = 0; _mode = Mode.MsBootTail; }
        }

        private string _sync = "";

        private void NoCarrierCheck()
        {
            if (++_hunted < 10200) return;
            _hunted = 0; _sampler.Matched = false; _anchorNext = false; ConfidenceReset();
        }

        // ---- confidence -----------------------------------------------------------------------------------------------

        private void ConfidenceReset()
        {
            _locked = false; _lockCc = 16; _candidateCc = 16; _candidateCount = 0;
            Array.Clear(_syncSeen); Array.Clear(_voiceOpen); Array.Clear(_voiceCount);
        }
        private void ConfidenceResetSlot(int s) { _syncSeen[s] = false; _voiceOpen[s] = false; _voiceCount[s] = 0; }
        private void NoteVoiceSync(int s) { _syncSeen[s] = true; if (!_voiceOpen[s]) _voiceCount[s] = 0; }

        /// <summary>1 = the colour code is the carrier's, 0 = not known yet, -1 = not the carrier's.</summary>
        private int ObserveColourCode(int cc)
        {
            if (cc < 0 || cc > 15) return -1;
            if (_locked)
            {
                if (_lockCc == cc) { _candidateCc = 16; _candidateCount = 0; return 1; }
                if (_candidateCc != cc) { _candidateCc = cc; _candidateCount = 1; } else _candidateCount++;
                if (_candidateCount < 4) return -1;
                _lockCc = cc; _candidateCc = 16; _candidateCount = 0;
                Array.Clear(_syncSeen); Array.Clear(_voiceOpen); Array.Clear(_voiceCount);
                return 1;
            }
            if (_candidateCc != cc) { _candidateCc = cc; _candidateCount = 1; } else _candidateCount++;
            if (_candidateCount < 2) return 0;
            _locked = true; _lockCc = cc; return 1;
        }

        private int NoteVoiceBurst(int s, int cc)
        {
            if (!_syncSeen[s] && !_voiceOpen[s]) return 0;
            var was = _locked;
            var r = ObserveColourCode(cc);
            if (r != 1) return r;
            if (!was && _syncSeen[s]) _voiceCount[s] = 2; else _voiceCount[s]++;
            if (_voiceCount[s] >= 2) { _voiceOpen[s] = true; return 1; }
            return 0;
        }

        // ---- base station ---------------------------------------------------------------------------------------------

        private void BsBoot()
        {
            var s = _slot;
            _sf[s].Sync = _sync; _sf[s].Cc = -1; Array.Clear(_sf[s].Fields);
            VoiceBursts++; BurstReceived?.Invoke(new DmrBurst(_burstStart + 66, _sync, DmrBurstKind.VoiceSync, -1, -1, "voice", true) { Slot = s });
            if (_voiceOpen[s]) EmitVoiceBurst(0, s);
            _vc[1] = 7; _vc[2] = 7; _vc[s] = 2; _prevTc = s; _tcAgree = 0; _tcDisagree = 0; _skipCount = 0;
            _embMiss[1] = 0; _embMiss[2] = 0; _tactOk = false; _embOk = false; _redundancy = null;
            _mode = Mode.BsLoop; _n = 0;
        }

        private void EndBsLoop()
        {
            if (!_tactOk || !_embOk) ConfidenceReset();
            StartHunt();
        }

        private void BsLoop()
        {
            if (_n == 12)
            {
                var tc = CachSlot();
                _tactOk = tc != 0;
                if (!_tactOk) { EndBsLoop(); return; }
                _slot = NextSlot(tc); _prevTc = _slot;
                return;
            }
            if (_n == 48)
            {
                // the same symbols twice running: a carrier that is not sending DMR voice
                var r = new byte[] { _b[13], _b[15], _b[19], _b[25], _b[28], _b[39], _b[44], _b[45] };
                if (_redundancy != null && r.AsSpan().SequenceEqual(_redundancy)) { EndBsLoop(); return; }
                _redundancy = r;
                return;
            }
            if (_n == 90)
            {
                var sign = SyncOf();
                if (sign == 1) _sampler.Anchor(VoiceDibits); else if (sign == 2) _sampler.Anchor(DataDibits);
                return;
            }
            if (_n < 144) return;

            var s = _slot; var sync = SyncOf();
            var name = sync == 1 ? "BS voice" : sync == 2 ? "BS data" : _sf[s].Sync;
            if (sync == 1)
            {
                _vc[s] = 1; _embMiss[s] = 0; NoteVoiceSync(s);
                _sf[s].Sync = name; _sf[s].Cc = -1; Array.Clear(_sf[s].Fields);
                VoiceBursts++; BurstReceived?.Invoke(new DmrBurst(_burstStart + 66, name, DmrBurstKind.VoiceSync, -1, -1, "voice", true) { Slot = s });
            }
            _n = 0;
            if (sync == 2) { _sync = name; DataBurst(); _vc[s] = 7; _skipCount++; PostSkip(); return; }
            if (_vc[s] > 6) { if (++_vc[s] > 13) EndBsLoop(); else PostSkip(); return; }

            if (sync != 1) CollectEmbedded(_vc[s] - 1, s);
            // EMB of bursts B to F
            var emb = sync == 1 ? -1 : DecodeEmb();
            _embOk = emb >= 0;
            if (!_embOk)
            {
                if (sync == 1) _embMiss[s] = 0;
                else if (++_embMiss[s] >= 2) { EndBsLoop(); return; }
            }
            var open = _voiceOpen[s];
            if (_embOk)
            {
                if (NoteVoiceBurst(s, emb >> 3) < 0)
                {
                    _embOk = false;
                    if (++_embMiss[s] >= 2 || !open) { ConfidenceResetSlot(s); EndBsLoop(); return; }
                }
                else _embMiss[s] = 0;
                open = _voiceOpen[s];
            }
            if (!open)
            {
                if (!_embOk && sync != 1) { ConfidenceResetSlot(s); EndBsLoop(); return; }
                _vc[s]++; _tactOk = false; _embOk = false;
                if (_vc[s] > 14) EndBsLoop(); else PostSkip();
                return;
            }
            _skipCount = 0;
            EmitVoiceBurst(_vc[s] - 1, s);
            _vc[s]++;
            var over = _vc[s] > 14;
            _tactOk = false; _embOk = false;
            if (over) EndBsLoop(); else PostSkip();
        }

        private void PostSkip()
        {
            _n = 0;
            if (_skipCount > 3) { _tactOk = true; _embOk = true; EndBsLoop(); }
        }

        /// <summary>The sync field read by sign alone: 1 = BS voice, 2 = BS data, 0 = neither.</summary>
        private int SyncOf()
        {
            uint m = 0; for (var k = 66; k < 90; k++) m = (m << 1) | ((_b[k] | 1) == 1 ? 1u : 0u);
            return m == PatternSigns[0] ? 1 : m == PatternSigns[1] ? 2 : 0;
        }

        // the bursts of a base station alternate slots; the TC bit is weakly protected, so alternation decides until two in a row say otherwise
        private int NextSlot(int tc)
        {
            var expected = 3 - _prevTc;
            if (tc == expected) { _tcDisagree = 0; if (_tcAgree < 2) _tcAgree++; return expected; }
            if (_tcAgree >= 2 || ++_tcDisagree < 2) return expected;
            _tcDisagree = 0; return tc;
        }

        // ---- mobile station and direct mode ---------------------------------------------------------------------------

        private void MsBoot()
        {
            _sf[0].Sync = _sync; _sf[0].Cc = -1; Array.Clear(_sf[0].Fields);
            VoiceBursts++; BurstReceived?.Invoke(new DmrBurst(_burstStart + 66, _sync, DmrBurstKind.VoiceSync, -1, -1, "voice", true));
            var open = _voiceOpen[0];
            NoteVoiceSync(0); _embMiss[0] = 0;
            if (open) EmitVoiceBurst(0, 0);
            _msVc = 2; _msSyncsAfterA = 0; _slot = 0;
            Skip(144, Mode.MsLoop);
        }

        private void Skip(int symbols, Mode next) { _mode = Mode.MsSkip; _msSkip = symbols; _msNext = next; }

        private void MsLoop()
        {
            _n = 0;
            var voice = true; for (var k = 66; k < 90 && voice; k++) voice = (_b[k] | 1) == (PatternDibits[2][k - 66] | 1);
            _msSyncsAfterA = voice ? _msSyncsAfterA + 1 : 0;
            if (_msSyncsAfterA >= 2) { EndMsLoop(); return; }
            CollectEmbedded(_msVc - 1, 0);
            var emb = DecodeEmb();
            var r = emb < 0 ? -1 : NoteVoiceBurst(0, emb >> 3);
            if (r >= 0) _embMiss[0] = 0; else _embMiss[0]++;
            if (_voiceOpen[0] && _embMiss[0] < 2) EmitVoiceBurst(_msVc - 1, 0);
            else if (r < 0) { ConfidenceResetSlot(0); EndMsLoop(); return; }
            if (++_msVc > 6) { EndMsLoop(); return; }
            Skip(144, Mode.MsLoop);
        }

        private void EndMsLoop() { _anchorNext = true; Skip(144 + 66, Mode.Hunt); }

        // ---- content --------------------------------------------------------------------------------------------------

        private byte[] Bits(int from, int count)
        {
            var r = new byte[count * 2];
            for (var i = 0; i < count; i++) { var d = _b[from + i]; r[2 * i] = (byte)(d >> 1); r[2 * i + 1] = (byte)(d & 1); }
            return r;
        }

        /// <summary>EMB (two halves of the sync field): colour code, privacy, LCSS; -1 when it does not decode.</summary>
        private int DecodeEmb() => DmrFec.QrDecode(Bits(66, 4).Concat(Bits(86, 4)).ToArray());

        private void DataBurst()
        {
            const int k = 66;
            var name = _sync; var slot = _slot; var abs = _burstStart + k;
            DataBursts++;
            var st = new byte[20]; Array.Copy(Bits(k - 5, 5), 0, st, 0, 10); Array.Copy(Bits(k + 24, 5), 0, st, 10, 10);
            var info = DmrFec.GolayDecode(st, out _);
            if (info < 0) { BurstReceived?.Invoke(new DmrBurst(abs, name, DmrBurstKind.DataSync, -1, -1, "?", false) { Slot = slot }); return; }
            int cc = info >> 4, dt = info & 15; ColourCode = cc; ObserveColourCode(cc);
            var typeName = dt < DataTypes.Length ? DataTypes[dt] : "type " + dt;
            var payload = new byte[196]; Array.Copy(Bits(k - 54, 49), 0, payload, 0, 98); Array.Copy(Bits(k + 29, 49), 0, payload, 98, 98);
            if (dt is 6 or 7 or 8 or 10) DataBlockReceived?.Invoke(new DmrDataBlock(slot, dt, payload));
            if (dt is 8 or 10) { BurstReceived?.Invoke(new DmrBurst(abs, name, DmrBurstKind.DataSync, cc, dt, typeName, true) { Slot = slot }); return; }   // these two are not protected by the product code
            var b96 = DmrFec.BptcDecode(payload);
            if (b96 == null) { BurstReceived?.Invoke(new DmrBurst(abs, name, DmrBurstKind.DataSync, cc, dt, typeName, false) { Slot = slot }); return; }
            var bytes = DmrFec.ToBytes(b96);
            var ok = false;
            if (dt is 1 or 2)
            {
                var mask = dt == 1 ? (byte)0x96 : (byte)0x99;
                ok = DmrFec.Rs129Check(bytes, mask);
                if (ok)
                {
                    var flco = bytes[0] & 0x3F;
                    if (IsTalkerInfo(flco, bytes[1])) TalkerInfoReceived?.Invoke(slot, bytes[..9]);
                    else LinkControlReceived?.Invoke(new DmrLinkControl(name, cc, dt == 2, flco, bytes[1], bytes[2], (bytes[3] << 16) | (bytes[4] << 8) | bytes[5], (bytes[6] << 16) | (bytes[7] << 8) | bytes[8],
                        flco == 0, (bytes[2] & 0x80) != 0, (bytes[2] & 0x40) != 0) { Slot = slot });
                }
            }
            else if (dt == 3)
            {
                var crcOk = DmrCsbkCrc.Check(bytes);
                ok = crcOk;
                var opcode = bytes[0] & 0x3F; var fid = bytes[1];
                var (nm, tgt, src) = DescribeCsbk(opcode, fid, bytes);
                CsbkReceived?.Invoke(new DmrCsbk(name, cc, opcode, fid, (bytes[0] & 0x80) != 0, bytes[2..10], crcOk, nm, tgt, src) { Slot = slot });
            }
            else ok = true;         // other data types: the product code is correct (their content is not interpreted yet)
            if (ok) PayloadsOk++;
            BurstReceived?.Invoke(new DmrBurst(abs, name, DmrBurstKind.DataSync, cc, dt, typeName, ok) { Slot = slot });
        }

        // the standard (and Hytera) link controls that are not about who calls whom: talker alias and GPS; their bytes are not identities
        private static bool IsTalkerInfo(int flco, int fid) => fid is 0 or 0x68 && flco is >= 4 and <= 8;

        /// <summary>Time slot (1 or 2) of a base-station burst from its CACH (the first 12 symbols): TC bit of the TACT field; 0 when it cannot be read.</summary>
        private int CachSlot()
        {
            var (tact, _) = DmrFec.CachDeinterleave(Bits(0, 12));
            var info = DmrFec.TactDecode(tact);
            return info < 0 ? 0 : ((info >> 2) & 1) + 1;
        }

        /// <summary>Embedded signalling of bursts B to E: kept from every one, whether or not its voice is let through; the link control is complete with the fourth.</summary>
        private void CollectEmbedded(int index, int slot)
        {
            if (index is < 1 or > 4) return;
            var sf = _sf[slot]; sf.Fields[index - 1] = Bits(70, 16);
            var q = DecodeEmb(); if (q >= 0) sf.Cc = q >> 3;
            if (index == 4 && sf.Fields.All(x => x != null))
            {
                var all = new byte[128]; for (var j = 0; j < 4; j++) Array.Copy(sf.Fields[j], 0, all, 32 * j, 32);
                var lc = DmrFec.EmbeddedLcDecode(all);
                if (lc != null)
                {
                    var by = DmrFec.ToBytes(lc); var flco = by[0] & 0x3F;
                    if (IsTalkerInfo(flco, by[1])) TalkerInfoReceived?.Invoke(slot, by[..9]);
                    else LinkControlReceived?.Invoke(new DmrLinkControl(sf.Sync, sf.Cc, false, flco, by[1], by[2], (by[3] << 16) | (by[4] << 8) | by[5], (by[6] << 16) | (by[7] << 8) | by[8], flco == 0, (by[2] & 0x80) != 0, (by[2] & 0x40) != 0) { Embedded = true, Slot = slot });
                }
            }
        }

        private void EmitVoiceBurst(int index, int slot)
        {
            if (index < 0 || index > 5) index = ((index % 6) + 6) % 6;
            var sf = _sf[slot];
            var a = Bits(12, 54); var b = Bits(90, 54);
            var f = new byte[3][]; f[0] = a[..72]; f[1] = a[72..].Concat(b[..36]).ToArray(); f[2] = b[36..];
            bool? pi = null; var lcss = -1;
            if (index > 0)
            {
                var q = DecodeEmb();
                if (q >= 0) { sf.Cc = q >> 3; pi = ((q >> 2) & 1) != 0; lcss = q & 3; ColourCode = sf.Cc; }
            }
            VoiceBurstReceived?.Invoke(new DmrVoiceBurst(_burstStart + 66, index, sf.Sync, f, index == 0 ? -1 : sf.Cc, pi, lcss) { Slot = slot });
        }

        // Tier II opcodes of ETSI TS 102 361-2 annex B.2; other opcodes (Tier III trunking, manufacturer extensions) are named by number
        private static (string name, int? target, int? source) DescribeCsbk(int opcode, int fid, byte[] b)
        {
            int Addr(int at) => (b[at] << 16) | (b[at + 1] << 8) | b[at + 2];
            if (fid == 0)
                switch (opcode)
                {
                    case 4: return ("Unit to unit voice service request", Addr(4), Addr(7));
                    case 5: return ("Unit to unit voice service answer response", Addr(4), Addr(7));
                    case 7: return ("Channel timing", null, null);
                    case 38: return ("Negative acknowledgement response", Addr(4), Addr(7));
                    case 56: return ("BS outbound activation", Addr(4), Addr(7));
                    case 61: return ("Preamble", Addr(4), Addr(7));
                }
            return ($"CSBK opcode 0x{opcode:X2} (feature set 0x{fid:X2})", null, null);
        }
    }

    /// <summary>CRC-CCITT of the CSBK (ETSI TS 102 361-1 clause B.3.8): x^16 + x^12 + x^5 + 1, initial remainder 0, result inverted, then masked with the data-type mask 0xA5A5 (table B.21).</summary>
    public static class DmrCsbkCrc
    {
        public static ushort Compute(ReadOnlySpan<byte> data)
        {
            var crc = 0;
            foreach (var by in data) { crc ^= by << 8; for (var k = 0; k < 8; k++) crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x1021) & 0xFFFF : (crc << 1) & 0xFFFF; }
            return (ushort)(~crc & 0xFFFF);
        }

        public static bool Check(byte[] b12) => Compute(b12.AsSpan(0, 10)) == ((b12[10] << 8 | b12[11]) ^ 0xA5A5);
    }
}
