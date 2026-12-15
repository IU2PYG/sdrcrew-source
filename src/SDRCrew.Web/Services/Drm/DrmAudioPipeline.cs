using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Aac;
using SDRCrew.Web.Services.Aac.Usac;
using SDRCrew.Web.Services.Codec;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>
    /// From the MSC logical frames of <see cref="DrmReceiver"/> to listenable audio: xHE-AAC super frames -> access units -> <see cref="UsacDecoder"/> -> 48 kHz stereo 16-bit PCM,
    /// plus the text message and the service label. Audio codings this class cannot decode (classic DRM AAC) are reported through <see cref="UnsupportedCoding"/>.
    /// </summary>
    public sealed record DrmServiceEntry(int ShortId, string Label, string Codec, string Language);

    internal sealed class DrmAudioPipeline
    {
        private const int OutRate = 48000;
        private readonly DrmReceiver _rx; private DrmSdcInfo? _sdc;
        private DrmXheaacSuperframe _sfp = new(); private UsacDecoder? _usac; private PcmResampler? _res, _resR; private string _configKey = "";
        private readonly DrmTextMessage _text = new();
        public event Action<byte[], int>? AudioReady;                       // 16-bit stereo little-endian PCM, sample rate
        public event Action<string>? TextChanged;
        public event Action<int>? UnsupportedCoding;                        // audio coding id of the SDC (0 = AAC) that this pipeline cannot decode
        /// <summary>Label of the service being played (empty until the SDC has one).</summary>
        public string ServiceLabel => _sdc != null && ActiveService is { } a && _sdc.Labels.TryGetValue(a.ShortId, out var l) ? l : "";

        /// <summary>Short id of the audio service to play, -1 = the first one the multiplex lists. Changing it restarts the audio decoder and the text message.</summary>
        public int SelectedService
        {
            get => _selected;
            set { if (_selected == value) return; _selected = value; ResetAudio(); _text.Clear(); }
        }
        private int _selected = -1;
        /// <summary>Follow an active announcement carried by another service of the same multiplex (spec 6.4.3.7); announcements on other frequencies or systems are only listed.</summary>
        public bool AnnouncementSwitching { get; set; } = true;
        private int _playingId = -1;
        internal void SetSdcForTest(DrmSdcInfo s) => _sdc = s;

        /// <summary>The audio service played now: the selected one if the multiplex carries it, otherwise the first.</summary>
        public DrmAudioInfo? ActiveService => Pick(_sdc);
        private DrmAudioInfo? Pick(DrmSdcInfo? sdc)
        {
            if (sdc == null || sdc.Audio.Count == 0) return null;
            DrmAudioInfo? a;
            var normal = _selected >= 0 && sdc.Audio.TryGetValue(_selected, out a) ? a : sdc.Audio.Values.OrderBy(x => x.ShortId).First();
            if (AnnouncementSwitching)
                foreach (var an in sdc.Announcements)                           // an announcement carried by another service of this multiplex, active now, for the service we listen to
                    if (an.Switching != 0 && !an.Elsewhere && (an.ShortIdMask >> normal.ShortId & 1) != 0 && sdc.Audio.TryGetValue(an.Ref, out var ann)) return ann;
            return normal;
        }

        /// <summary>The audio services of the multiplex: short id, label, coding, language.</summary>
        public IReadOnlyList<DrmServiceEntry> Services
        {
            get
            {
                var s = _sdc; if (s == null) return Array.Empty<DrmServiceEntry>();
                return s.Audio.Values.OrderBy(a => a.ShortId).Select(a =>
                {
                    s.Labels.TryGetValue(a.ShortId, out var label); s.LanguageCountry.TryGetValue(a.ShortId, out var lc);
                    var lang = lc == null ? "" : lc.Split('/')[0].Trim().ToLowerInvariant();
                    return new DrmServiceEntry(a.ShortId, string.IsNullOrWhiteSpace(label) ? Loc.T("Servizio ", "Service ") + (a.ShortId + 1) : label, a.CodingName + (a.Sbr ? "+SBR" : ""), Languages.TryGetValue(lang, out var n) ? Loc.T(n.it, n.en) : lang);
                }).ToList();
            }
        }


        private static readonly System.Collections.Generic.Dictionary<string, (string it, string en)> Languages = new()
        {
            ["eng"] = ("inglese", "English"), ["deu"] = ("tedesco", "German"), ["ger"] = ("tedesco", "German"), ["fra"] = ("francese", "French"), ["fre"] = ("francese", "French"), ["spa"] = ("spagnolo", "Spanish"),
            ["ita"] = ("italiano", "Italian"), ["por"] = ("portoghese", "Portuguese"), ["rus"] = ("russo", "Russian"), ["ara"] = ("arabo", "Arabic"), ["zho"] = ("cinese", "Chinese"), ["chi"] = ("cinese", "Chinese"),
            ["hin"] = ("hindi", "Hindi"), ["jpn"] = ("giapponese", "Japanese"), ["kor"] = ("coreano", "Korean"), ["tur"] = ("turco", "Turkish"), ["pol"] = ("polacco", "Polish"), ["nld"] = ("olandese", "Dutch"),
            ["dut"] = ("olandese", "Dutch"), ["ukr"] = ("ucraino", "Ukrainian"), ["fas"] = ("persiano", "Persian"), ["per"] = ("persiano", "Persian"), ["swa"] = ("swahili", "Swahili"), ["hau"] = ("hausa", "Hausa"),
        };

        /// <summary>What the SDC says about the service besides its name: language, country, the transmitter's clock and the data applications, ready to show.</summary>
        public string ServiceDetails
        {
            get
            {
                var s = _sdc; if (s == null) return ""; var parts = new System.Collections.Generic.List<string>();
                if (s.LanguageCountry.Count > 0)
                {
                    var lc = s.LanguageCountry.Values.First().Split('/'); var lang = lc[0].Trim().ToLowerInvariant(); var name = Languages.TryGetValue(lang, out var n) ? Loc.T(n.it, n.en) : lang;
                    parts.Add(Loc.T("Lingua: ", "Language: ") + name + (lc.Length > 1 && lc[1].Trim().Length > 0 ? " · " + Loc.T("Paese: ", "Country: ") + lc[1].Trim().ToUpperInvariant() : ""));
                }
                if (s.UtcTime is { } t) parts.Add(Loc.T("Ora del trasmettitore (UTC): ", "Transmitter time (UTC): ") + t.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
                if (s.AltFreqs.Count > 0) parts.Add(Loc.T("Frequenze alternative (kHz): ", "Alternative frequencies (kHz): ") + string.Join(", ", s.AltFreqs.OrderBy(a => a.Khz).Select(a => a.Khz + (a.Restricted || a.Regional ? "*" : ""))) + (s.AltFreqs.Any(a => a.Restricted || a.Regional) ? Loc.T("  (* solo alcuni servizi o zone/orari)", "  (* only some services, areas or times)") : ""));
                if (s.Schedules.Count > 0) parts.Add(Loc.T("Orari delle frequenze: ", "Frequency schedules: ") + string.Join("; ", s.Schedules));
                if (s.Regions.Count > 0) parts.Add(Loc.T("Zone: ", "Regions: ") + string.Join("; ", s.Regions));
                foreach (var o in s.OtherServices)
                    parts.Add((o.ForAnnouncement ? Loc.T("Annuncio ", "Announcement ") + o.Ref : Loc.T("Servizio ", "Service ") + o.Ref) + " → " + o.System + (o.OtherId >= 0 ? " " + o.OtherId.ToString("X") : "") + (o.SameService ? Loc.T(" (stesso programma)", " (same programme)") : Loc.T(" (programma alternativo)", " (alternative programme)")) + (o.Frequencies.Length > 0 ? ": " + o.Frequencies : "") + (o.Region != 0 || o.Schedule != 0 ? $" [zona {o.Region}, orario {o.Schedule}]" : ""));
                foreach (var k in s.ServiceLinks) parts.Add(Loc.T("Collegamento servizi ", "Service link ") + $"LSN {k.Lsn:X3} ({(k.Hard ? Loc.T("stesso contenuto", "same content") : Loc.T("contenuto affine", "related content"))}, {(k.Active ? Loc.T("attivo", "active") : Loc.T("non attivo", "inactive"))}): {k.Kind} {k.Ids}");
                foreach (var a in s.Announcements) parts.Add(Loc.T("Annunci: ", "Announcements: ") + a);
                if (s.Labels.Count > 1) parts.Add(Loc.T("Servizi: ", "Services: ") + string.Join(", ", s.Labels.Values));
                if (s.DataApps.Count > 0) parts.Add(Loc.T("Dati: ", "Data: ") + s.DataApps.Count + (s.DataApps.Any(d => d.packet) ? Loc.T(" applicazioni a pacchetti", " packet applications") : Loc.T(" applicazioni", " applications")) + (ImagesReceived > 0 ? Loc.T(" · immagini ricevute: ", " · pictures received: ") + ImagesReceived : ""));
                return string.Join(Environment.NewLine, parts);
            }
        }
        public string Text => _text.Current;
        public string CodecName { get; private set; } = "";
        public int AudioUnits { get; private set; }
        public int DecodeErrors => _usac?.Errors ?? 0;
        private bool _reportedUnsupported;

        public DrmAudioPipeline(DrmReceiver rx)
        {
            _rx = rx; _text.MessageChanged += t => TextChanged?.Invoke(t);
            rx.SdcDecoded += s => { _sdc = s; };
            rx.MscFrameDecoded += OnFrame;
        }

        private DrmAacDecoder? _aac; private string _aacKey = ""; private PcmResampler? _aacL, _aacR; public int AacCrcErrors => _aac?.CrcErrors ?? 0;

        private void DecodeAac(DrmAudioInfo a, DrmSdcInfo sdc, byte[] data)
        {
            var n = DrmAacSuperframe.FramesPerSuperframe(a.SampleRateHz);
            if (n == 0) { if (!_reportedUnsupported) { _reportedUnsupported = true; UnsupportedCoding?.Invoke(0); } return; }
            var key = $"{a.SampleRateHz}/{a.Mode}/{a.Sbr}";
            if (_aac == null || key != _aacKey)
            {
                try { _aac = new DrmAacDecoder(a.SampleRateHz, a.Mode == 2, a.Sbr, a.Mode == 1); } catch (Exception) { if (!_reportedUnsupported) { _reportedUnsupported = true; UnsupportedCoding?.Invoke(0); } return; }
                _aacKey = key; _aacL = _aac.OutputRate == OutRate ? null : new PcmResampler(_aac.OutputRate, OutRate); _aacR = _aac.OutputChannels == 2 && _aac.OutputRate != OutRate ? new PcmResampler(_aac.OutputRate, OutRate) : null;
            }
            var lenA = a.StreamId < sdc.Streams.Count ? sdc.Streams[a.StreamId].lenA : 0;
            if (a.TextFlag) { var tb = DrmAacSuperframe.TextBytes(data, true); if (tb.Length == 4) _text.Feed(tb); }
            var frames = DrmAacSuperframe.Split(data, n, a.TextFlag, lenA); if (frames == null) return;
            foreach (var fr in frames)
            {
                var pcm = _aac.DecodeFrame(fr.Data, fr.Crc, out _); AudioUnits++;
                float[] l, r;
                if (_aac.OutputChannels == 2)
                {
                    var half = pcm.Length / 2; l = new float[half]; r = new float[half]; for (var i = 0; i < half; i++) { l[i] = pcm[2 * i]; r[i] = pcm[2 * i + 1]; }
                }
                else { l = pcm; r = pcm; }
                if (_aacL != null) { l = _aacL.Process(l); r = _aac.OutputChannels == 2 ? _aacR!.Process(r) : l; }
                var bytes = new byte[l.Length * 4];
                for (var i = 0; i < l.Length; i++)
                {
                    var vl = (short)Math.Clamp((int)Math.Round(l[i]), short.MinValue, short.MaxValue); var vr = (short)Math.Clamp((int)Math.Round(r[Math.Min(i, r.Length - 1)]), short.MinValue, short.MaxValue);
                    bytes[4 * i] = (byte)(vl & 0xFF); bytes[4 * i + 1] = (byte)(vl >> 8 & 0xFF); bytes[4 * i + 2] = (byte)(vr & 0xFF); bytes[4 * i + 3] = (byte)(vr >> 8 & 0xFF);
                }
                AudioReady?.Invoke(bytes, OutRate);
            }
        }

        public void Reset() { _packets.Clear(); _mot.Clear(); Journaline = new DrmJournalineService(); Epg = new DrmEpgService(); ResetAudio(); }

        private void ResetAudio() { _aac = null; _aacKey = ""; _sfp = new DrmXheaacSuperframe(); _usac = null; _res = null; _configKey = ""; _reportedUnsupported = false; }

        // ---- data applications: packet mode -> MSC data groups -> MOT objects (slideshow images)
        private readonly Dictionary<int, DrmPacketReceiver> _packets = new(); private readonly Dictionary<(int stream, int id), DrmMotAssembler> _mot = new();
        /// <summary>A MOT object (a slideshow picture) has been received completely.</summary>
        public event Action<DrmMotObject>? ObjectReceived;
        /// <summary>The Journaline text service (objects arrive while the receiver runs; empty if the broadcast has none).</summary>
        public DrmJournalineService Journaline { get; private set; } = new();
        public DrmEpgService Epg { get; private set; } = new();
        public DrmMotObject? LastImage { get; private set; }
        public int ImagesReceived { get; private set; }
        public int DataPacketsGood => _packets.Values.Sum(p => p.GoodPackets);
        public int DataPacketsBad => _packets.Values.Sum(p => p.BadPackets);

        private void DecodeData(DrmSdcInfo sdc, DrmMscFrame f)
        {
            var done = new HashSet<int>();
            foreach (var app in sdc.DataApps)
            {
                if (!app.packet || app.packetLen < 1 || app.stream >= f.Streams.Length || !done.Add(app.stream)) continue;
                var stream = app.stream;
                if (!_packets.TryGetValue(stream, out var pk))
                {
                    _packets[stream] = pk = new DrmPacketReceiver();
                    pk.DataUnit += (id, unit) =>
                    {
                        if (_sdc != null && _sdc.DataApps.Any(a => a.stream == stream && a.packetId == id && a.IsJournaline)) { Journaline.Feed(unit); return; }
                        if (!_mot.TryGetValue((stream, id), out var m))
                        {
                            _mot[(stream, id)] = m = new DrmMotAssembler();
                            var epg = _sdc != null && _sdc.DataApps.Any(a => a.stream == stream && a.packetId == id && a.IsEpg);
                            m.ObjectReceived += o => { if (epg) { Epg.Feed(o); return; } if (!o.IsImage) return; LastImage = o; ImagesReceived++; ObjectReceived?.Invoke(o); };
                        }
                        m.Feed(unit);
                    };
                }
                pk.Feed(f.Streams[stream], app.packetLen);
            }
        }

        private void OnFrame(DrmMscFrame f)
        {
            var sdc = _sdc; if (sdc == null || f.Streams.Length == 0) return;
            if (sdc.DataApps.Count > 0) { try { DecodeData(sdc, f); } catch (Exception) { } }
            var a = Pick(sdc); if (a == null) return;
            if (a.ShortId != _playingId) { if (_playingId >= 0) { ResetAudio(); _text.Clear(); } _playingId = a.ShortId; }
            var data = a.StreamId < f.Streams.Length ? f.Streams[a.StreamId] : f.Streams[0];
            CodecName = a.CodingName + (a.Sbr ? "+SBR" : "");
            if (a.Coding == 0) { DecodeAac(a, sdc, data); return; }
            if (a.Coding != 3)
            {
                if (!_reportedUnsupported) { _reportedUnsupported = true; UnsupportedCoding?.Invoke(a.Coding); }
                return;
            }
            var key = BitConverter.ToString(a.Config) + "/" + a.SampleRateHz + "/" + a.Mode;
            if (key != _configKey || _usac == null)
            {
                var cfg = DrmXheaacConfig.Parse(a.Config, a.Mode == 2); if (cfg == null) return;
                if (a.Mode == 2 && cfg.StereoConfigIndex != 1) { if (!_reportedUnsupported) { _reportedUnsupported = true; UnsupportedCoding?.Invoke(100 + a.Coding); } return; }       // stereo xHE-AAC: not implemented yet
                try { _usac = new UsacDecoder(cfg, a.SampleRateHz); } catch (NotSupportedException) { if (!_reportedUnsupported) { _reportedUnsupported = true; UnsupportedCoding?.Invoke(100 + a.Coding); } return; }
                _res = a.SampleRateHz == OutRate ? null : new PcmResampler(a.SampleRateHz, OutRate); _resR = a.SampleRateHz == OutRate || _usac.Channels < 2 ? null : new PcmResampler(a.SampleRateHz, OutRate); _sfp = new DrmXheaacSuperframe(); _configKey = key;
            }
            var list = _sfp.Parse(data, a.TextFlag);
            if (a.TextFlag && _sfp.LastText.Length == 4) _text.Feed(_sfp.LastText);
            if (list == null) { _sfp.Reset(); return; }
            foreach (var au in list)
            {
                var pcm = _usac!.DecodeAccessUnit(au); AudioUnits++;
                float[] l, r;
                if (_usac.Channels == 2)
                {
                    var half = pcm.Length / 2; l = new float[half]; r = new float[half]; for (var i = 0; i < half; i++) { l[i] = pcm[2 * i]; r[i] = pcm[2 * i + 1]; }
                    if (_res != null) { l = _res.Process(l); r = _resR!.Process(r); }
                }
                else { l = _res != null ? _res.Process(pcm) : pcm; r = l; }
                var bytes = new byte[l.Length * 4];
                for (var i = 0; i < l.Length; i++)
                {
                    var vl = (short)Math.Clamp((int)Math.Round(l[i]), short.MinValue, short.MaxValue); var vr = (short)Math.Clamp((int)Math.Round(r[Math.Min(i, r.Length - 1)]), short.MinValue, short.MaxValue);
                    bytes[4 * i] = (byte)(vl & 0xFF); bytes[4 * i + 1] = (byte)(vl >> 8 & 0xFF); bytes[4 * i + 2] = (byte)(vr & 0xFF); bytes[4 * i + 3] = (byte)(vr >> 8 & 0xFF);
                }
                AudioReady?.Invoke(bytes, OutRate);
            }
        }
    }
}
