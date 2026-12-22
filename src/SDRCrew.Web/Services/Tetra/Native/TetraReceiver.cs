using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>
    /// The whole native receive chain for one TETRA downlink carrier: baseband (72 kHz, from <see cref="TetraFrontEnd"/>, or any rate) -> demodulator -> burst synchronisation ->
    /// channel decoding -> SYNC / SYSINFO / MAC headers. Two demodulators run side by side at the start (normal and mirrored I/Q: some receivers deliver them swapped);
    /// the one that finds valid synchronisation blocks is kept.
    /// </summary>
    public sealed class TetraReceiver
    {
        private sealed class Path
        {
            public readonly TetraDemodulator Demod; public readonly TetraBurstDecoder Bursts = new(); public readonly bool Mirrored;
            public int BschOk; public byte[]? ColourCode; public TetraSyncPdu? Sync; public long SyncSlot; public int SyncTn = 1;
            public Path(double rate, bool mirrored) { Demod = new TetraDemodulator(rate); Mirrored = mirrored; }
        }

        private readonly Path _a, _b; private Path? _chosen; private readonly bool _tryMirrored;
        private readonly TetraMacProcessor _mac = new(); private int _slotKey;
        private readonly List<byte> _bits = new();

        public TetraSyncPdu? Sync => (_chosen ?? Best())?.Sync;
        public TetraSysinfo? Sysinfo { get; private set; }
        public bool Mirrored => _chosen?.Mirrored ?? false;
        public bool Locked => _chosen != null;
        public long SyncBlocks { get; private set; }
        public long AachBlocks { get; private set; }
        public long SignallingBlocks { get; private set; }
        public long FullBursts { get; private set; }
        public long CrcFailedBlocks { get; private set; }
        /// <summary>Full bursts that are not signalling (SCH/F check fails): traffic channels, speech or data, or damaged signalling.</summary>
        public long TrafficBursts { get; private set; }
        /// <summary>Traffic bursts whose speech check bits agree (two 137-bit speech frames each). Encrypted traffic does not pass this check (it looks like noise to it).</summary>
        public long SpeechSlots { get; private set; }

        public event Action<TetraSyncPdu>? SyncReceived;                 // BSCH (every cell sync burst)
        public event Action<TetraSysinfo>? SysinfoReceived;              // SYSINFO broadcast of the cell
        public event Action<TetraCallEvent>? CallEventReceived;                 // D-SETUP, D-CONNECT, D-TX-GRANTED, D-RELEASE (when not encrypted)
        public event Action<TetraSdsData>? SdsReceived;                       // text messages and status messages (SDS), when not encrypted
        public long EncryptedMessages { get; private set; }
        public event Action<TetraNetworkBroadcast>? NetworkBroadcastReceived;   // D-NWRK-BROADCAST: neighbour cells, network time
        public event Action<byte[], byte[]>? SpeechSlotReceived;                // the two speech frames (137 bits each) of a slot whose check bits are correct
        public event Action<TetraMacPdu, TetraBurstKind>? MacPduReceived;   // first PDU of every decoded signalling block

        /// <param name="tryMirrored">Also try swapped I/Q (needed for some file formats; the dongle's own stream is never swapped, so live code turns it off: half the work).</param>
        public TetraReceiver(double basebandRateHz = TetraFrontEnd.OutputRateHz, bool tryMirrored = true)
        {
            _tryMirrored = tryMirrored;
            _a = new Path(basebandRateHz, false); _b = new Path(basebandRateHz, true);
            _a.Bursts.Burst += br => OnBurst(_a, br); _b.Bursts.Burst += br => OnBurst(_b, br);
            _mac.PduSeen += p => MacPduReceived?.Invoke(p, TetraBurstKind.NormalHalf);
            _mac.SduReceived += HandleSdu;
        }

        /// <summary>Feeds bits that were demodulated elsewhere (one byte per bit): the receiver then uses its own copy of the burst logic only.</summary>
        public void ProcessBits(ReadOnlySpan<byte> bits) { _chosen ??= _a; _a.Bursts.Feed(bits); }

        /// <summary>For a short capture with a single synchronisation block (the carrier scan): take the reading that decoded it as good, so that feeding the same
        /// samples again reads the other broadcasts of the cell too.</summary>
        public void LockNow() => _chosen ??= Best();

        private Path? Best() => _a.BschOk >= _b.BschOk ? (_a.BschOk > 0 ? _a : null) : _b;

        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q)
        {
            if (_chosen != null) { Run(_chosen, i, q); return; }
            Run(_a, i, q); if (_tryMirrored) Run(_b, i, q);
            if (!_tryMirrored) { if (_a.BschOk >= 3) _chosen = _a; return; }
            if (_a.BschOk >= 3 && _a.BschOk >= _b.BschOk * 2) _chosen = _a;
            else if (_b.BschOk >= 3 && _b.BschOk >= _a.BschOk * 2) _chosen = _b;
        }

        private void Run(Path p, ReadOnlySpan<float> i, ReadOnlySpan<float> q)
        {
            _bits.Clear();
            if (p.Mirrored) p.Demod.Process(q, i, _bits); else p.Demod.Process(i, q, _bits);
            if (_bits.Count > 0) p.Bursts.Feed(_bits.ToArray());
        }

        private void OnBurst(Path p, TetraBurst br)
        {
            var report = _chosen == p;
            if (br.Kind == TetraBurstKind.Sync)
            {
                var pdu = TetraChannelCoding.BschDecode(br.Block1, out _);
                if (pdu == null) { if (report) CrcFailedBlocks++; }
                else
                {
                    p.BschOk++; var sp = TetraSyncPdu.Parse(pdu); p.Sync = sp; p.SyncSlot = br.SlotNumber; p.SyncTn = sp.TimeSlot;
                    p.ColourCode = TetraChannelCoding.ExtendedColourCode(sp.Mcc, sp.Mnc, sp.ColourCode);
                    if (report) { SyncBlocks++; SyncReceived?.Invoke(sp); }
                }
            }
            if (!report || p.ColourCode == null) return;
            var e = p.ColourCode;
            _slotKey = (int)(((br.SlotNumber - p.SyncSlot + p.SyncTn - 1) % 4 + 4) % 4);
            TetraChannelCoding.AachDecode(br.Aach, e, out var dist); if (dist <= 3) AachBlocks++;
            if (br.Kind == TetraBurstKind.NormalFull)
            {
                FullBursts++;
                var f = TetraChannelCoding.SchFDecode(Concat(br.Block1, br.Block2), e, out _);
                if (f != null) { Signalling(f); return; }
                TrafficBursts++;
                var (fa, fb, ok, _) = TetraSpeechChannel.Decode(Concat(br.Block1, br.Block2), e);
                if (ok) { SpeechSlots++; SpeechSlotReceived?.Invoke(fa, fb); }
                return;
            }
            if (br.Kind == TetraBurstKind.NormalHalf) Half(br.Block1, e);
            Half(br.Block2, e);
        }

        private void Half(byte[] block, byte[] e)
        {
            var m = TetraChannelCoding.SchHdDecode(block, e, out _);
            if (m == null) { CrcFailedBlocks++; return; }
            Signalling(m);
        }

        private void Signalling(byte[] mac)
        {
            SignallingBlocks++;
            var si = TetraSysinfo.Parse(mac);
            if (si != null) { Sysinfo = si; SysinfoReceived?.Invoke(si); return; }
            _mac.Process(mac, _slotKey);
        }

        private void HandleSdu(byte[] sdu, TetraMacPdu head)
        {
            if (head.Encrypted) { EncryptedMessages++; return; }            // encrypted contents are never interpreted
            if (TetraMle.Layer3(sdu) is not { } l3) return;
            if (l3.discriminator == 5)                                      // MLE: D-NWRK-BROADCAST (neighbour cells, network time)
            {
                if (TetraMle.ParseNetworkBroadcast(sdu, Sysinfo) is { } nb) NetworkBroadcastReceived?.Invoke(nb);
            }
            else if (l3.discriminator == 2)                                 // CMCE: short data service
            {
                if (TetraSds.ParseCmce(l3.rest, head.Ssi, head.Encrypted) is { } sds) SdsReceived?.Invoke(sds);
                else if (TetraCmce.Parse(l3.rest, head.Ssi, head.Encrypted) is { } ce) CallEventReceived?.Invoke(ce);
            }
        }

        private static byte[] Concat(byte[] a, byte[] b) { var r = new byte[a.Length + b.Length]; a.CopyTo(r, 0); b.CopyTo(r, a.Length); return r; }
    }
}
