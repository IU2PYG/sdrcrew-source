using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The content of a FUNcube-1 frame, following "FUNcube-1 Downlink Data, issue 1.0 Final as flown": a byte with the 2-bit satellite id and the
    /// 6-bit frame type, 440 bits of real-time telemetry (sent in every frame) and 200 bytes of payload whose meaning depends on the type.
    /// In flight the types run 0..23 (the document numbers them 1..24): 0-11 whole orbit data, 12/16/20 high resolution, the rest fitter
    /// messages (slot 9, type 23, carries debug data). Checked against 47 real frames: the sequence number counts up, the battery sits at
    /// 7.8-7.9 V, the panel voltages and the eclipse flag follow each other.
    /// Conversions: the published equations sheet is a draft; those that could be matched to a field with a plausible result are applied
    /// (panel and chassis temperatures, 3.3 V and 5 V buses, RF temperature, PA temperature table, forward/reverse power); the rest are left as raw counts.
    /// </summary>
    public static class FuncubeTelemetry
    {
        public sealed class Realtime
        {
            public int SatId, FrameType;
            public int Photo1mV, Photo2mV, Photo3mV, PhotoCurrentmA, BatteryVoltagemV, SystemCurrentmA, Reboots, EpsErrors;
            public int Boost1, Boost2, Boost3, BatteryTemp, Latch5, Latch33, ResetCause, PowerPoint;
            public int SunXp, SunYp, SunZp, TempXp, TempXm, TempYp, TempYm, Bus33, Bus33Current, Bus5;
            public int Doppler, Rssi, RfTemp, RxCurrent, TxCurrent33, TxCurrent5;
            public int PaReverse, PaForward, PaTemp, PaCurrent;
            public int AntTemp0, AntTemp1; public bool Ant0, Ant1, Ant2, Ant3;
            public int Sequence, DtmfCount, DtmfCommand; public bool DtmfOk;
            public bool ValidAsib, ValidEps, ValidPa, ValidRf, ValidMse, ValidAntB, ValidAntA, Eclipse, Safe, HardwareAbf, SoftwareAbf, DeploymentWait;
        }

        public static string SatName(int id) => id switch { 0 => Loc.T("FUNcube-1 (modello di prova)", "FUNcube-1 (engineering model)"), 1 => "FUNcube-2 (UKube-1)", 2 => "FUNcube-1 (AO-73)", _ => Loc.T("protocollo esteso", "extended protocol") };
        public static string TypeName(int t) => t switch
        {
            >= 0 and <= 11 => Loc.T($"dati d'orbita intera {t + 1}/12", $"whole orbit data {t + 1}/12"),
            12 or 16 or 20 => Loc.T($"alta risoluzione {(t - 12) / 4 + 1}/3", $"high resolution {(t - 12) / 4 + 1}/3"),
            23 => Loc.T("messaggio 9 (dati di debug)", "message 9 (debug data)"),
            >= 13 and <= 22 => Loc.T($"messaggio da stazione {(t < 16 ? t - 12 : t < 20 ? t - 13 : t - 14)}/9", $"ground station message {(t < 16 ? t - 12 : t < 20 ? t - 13 : t - 14)}/9"),
            _ => Loc.T($"tipo {t}", $"type {t}"),
        };

        private sealed class Bits
        {
            private readonly byte[] _b; private int _p;
            public Bits(byte[] b, int bytePos = 0) { _b = b; _p = bytePos * 8; }
            public int Get(int n) { var v = 0; for (var i = 0; i < n; i++, _p++) v = (v << 1) | ((_b[_p >> 3] >> (7 - (_p & 7))) & 1); return v; }
            public bool Bit() => Get(1) != 0;
        }

        public static Realtime? ParseRealtime(byte[] f)
        {
            if (f.Length != 256) return null;
            var b = new Bits(f); var r = new Realtime { SatId = b.Get(2), FrameType = b.Get(6) };
            r.Photo1mV = b.Get(16); r.Photo2mV = b.Get(16); r.Photo3mV = b.Get(16); r.PhotoCurrentmA = b.Get(16); r.BatteryVoltagemV = b.Get(16); r.SystemCurrentmA = b.Get(16);
            r.Reboots = b.Get(16); r.EpsErrors = b.Get(16);
            r.Boost1 = Signed8(b.Get(8)); r.Boost2 = Signed8(b.Get(8)); r.Boost3 = Signed8(b.Get(8)); r.BatteryTemp = Signed8(b.Get(8));
            r.Latch5 = b.Get(8); r.Latch33 = b.Get(8); r.ResetCause = b.Get(8); r.PowerPoint = b.Get(8);
            r.SunXp = b.Get(10); r.SunYp = b.Get(10); r.SunZp = b.Get(10); r.TempXp = b.Get(10); r.TempXm = b.Get(10); r.TempYp = b.Get(10); r.TempYm = b.Get(10);
            r.Bus33 = b.Get(10); r.Bus33Current = b.Get(10); r.Bus5 = b.Get(10);
            r.Doppler = b.Get(8); r.Rssi = b.Get(8); r.RfTemp = b.Get(8); r.RxCurrent = b.Get(8); r.TxCurrent33 = b.Get(8); r.TxCurrent5 = b.Get(8);
            r.PaReverse = b.Get(8); r.PaForward = b.Get(8); r.PaTemp = b.Get(8); r.PaCurrent = b.Get(8);
            r.AntTemp0 = b.Get(8); r.AntTemp1 = b.Get(8); r.Ant0 = b.Bit(); r.Ant1 = b.Bit(); r.Ant2 = b.Bit(); r.Ant3 = b.Bit();
            r.Sequence = b.Get(24); r.DtmfCount = b.Get(6); r.DtmfCommand = b.Get(5); r.DtmfOk = b.Bit();
            r.ValidAsib = b.Bit(); r.ValidEps = b.Bit(); r.ValidPa = b.Bit(); r.ValidRf = b.Bit(); r.ValidMse = b.Bit(); r.ValidAntB = b.Bit(); r.ValidAntA = b.Bit();
            r.Eclipse = b.Bit(); r.Safe = b.Bit(); r.HardwareAbf = b.Bit(); r.SoftwareAbf = b.Bit(); r.DeploymentWait = b.Bit();
            return r;
        }
        private static int Signed8(int v) => v >= 128 ? v - 256 : v;

        // ------------------------------------------------------------------ conversions
        public static double PanelTempXp(int adc) => -0.2073 * adc + 158.239;
        public static double PanelTempXm(int adc) => -0.2083 * adc + 159.227;
        public static double PanelTempYp(int adc) => -0.2076 * adc + 158.656;
        public static double PanelTempYm(int adc) => -0.2087 * adc + 159.045;
        public static double RfTemp(int adc) => -0.857 * adc + 193.672;
        public static double PowerMilliwatt(int raw) => raw == 0 ? 0 : 0.005 * Math.Pow(raw, 2.0629);
        private static readonly (double t, int adc)[] PaTable =
        {
            (87.983, 0), (55.3, 79), (49.6, 91), (45.3, 103), (41.1, 115), (37.6, 125), (35.7, 129), (33.6, 137), (30.6, 145), (27.6, 154), (25.1, 161), (22.6, 169),
            (20, 176), (17.6, 183), (15.1, 189), (12.6, 196), (10, 203), (7.5, 208), (5, 214), (2.4, 220), (0, 224), (-2.9, 230), (-5, 233), (-7.5, 237), (-10, 241),
            (-12.3, 244), (-15, 247), (-20, 252), (-22.846, 255),
        };
        public static double PaTemp(int adc)
        {
            adc = Math.Clamp(adc, 0, 255);
            for (var i = 1; i < PaTable.Length; i++)
                if (adc <= PaTable[i].adc) { var a = PaTable[i - 1]; var c = PaTable[i]; return a.t + (c.t - a.t) * (adc - a.adc) / (double)(c.adc - a.adc); }
            return PaTable[^1].t;
        }
        public static double ChassisBlack(int adc) => -0.024 * adc + 75.244;
        public static double ChassisSilver(int adc) => -0.024 * adc + 74.750;
        public static double PanelBlack(int adc) => -0.024 * adc + 75.039;
        public static double PanelSilver(int adc) => -0.024 * adc + 75.987;

        private static string F(double v, string fmt = "0.0") => v.ToString(fmt, CultureInfo.InvariantCulture);

        /// <summary>The telemetry of one frame as readable lines: real time part, then the payload for fitter messages.</summary>
        public static IReadOnlyList<string> Describe(byte[] frame)
        {
            var r = ParseRealtime(frame); var o = new List<string>();
            if (r == null) return o;
            o.Add($"{SatName(r.SatId)} · {TypeName(r.FrameType)} · " + Loc.T($"sequenza {r.Sequence}", $"sequence {r.Sequence}"));
            o.Add(Loc.T($"Batteria {F(r.BatteryVoltagemV / 1000.0, "0.00")} V ({r.BatteryTemp} °C) · corrente di sistema {r.SystemCurrentmA} mA · corrente pannelli {r.PhotoCurrentmA} mA",
                        $"Battery {F(r.BatteryVoltagemV / 1000.0, "0.00")} V ({r.BatteryTemp} °C) · system current {r.SystemCurrentmA} mA · panel current {r.PhotoCurrentmA} mA"));
            o.Add(Loc.T($"Pannelli {F(r.Photo1mV / 1000.0, "0.00")} / {F(r.Photo2mV / 1000.0, "0.00")} / {F(r.Photo3mV / 1000.0, "0.00")} V · convertitori {r.Boost1}/{r.Boost2}/{r.Boost3} °C · {(r.Eclipse ? "in eclisse" : "al sole")}{(r.Safe ? " · modo sicuro" : "")}",
                        $"Panels {F(r.Photo1mV / 1000.0, "0.00")} / {F(r.Photo2mV / 1000.0, "0.00")} / {F(r.Photo3mV / 1000.0, "0.00")} V · converters {r.Boost1}/{r.Boost2}/{r.Boost3} °C · {(r.Eclipse ? "in eclipse" : "in sunlight")}{(r.Safe ? " · safe mode" : "")}"));
            o.Add(Loc.T("Temperature pannelli", "Panel temperatures") + $" X+ {F(PanelTempXp(r.TempXp))} · X- {F(PanelTempXm(r.TempXm))} · Y+ {F(PanelTempYp(r.TempYp))} · Y- {F(PanelTempYm(r.TempYm))} °C");
            o.Add(Loc.T($"Bus 3,3 V {F(r.Bus33 * 4 / 1000.0, "0.00")} V · bus 5 V {F(r.Bus5 * 6 / 1000.0, "0.00")} V · sensori di sole X+ {r.SunXp} Y+ {r.SunYp} Z+ {r.SunZp}",
                        $"3.3 V bus {F(r.Bus33 * 4 / 1000.0, "0.00")} V · 5 V bus {F(r.Bus5 * 6 / 1000.0, "0.00")} V · sun sensors X+ {r.SunXp} Y+ {r.SunYp} Z+ {r.SunZp}"));
            o.Add(Loc.T($"Radio: temperatura {F(RfTemp(r.RfTemp))} °C · RSSI {r.Rssi} · Doppler {r.Doppler} · PA {F(PaTemp(r.PaTemp))} °C, diretta ≈{F(PowerMilliwatt(r.PaForward), "0")} mW, riflessa ≈{F(PowerMilliwatt(r.PaReverse), "0")} mW",
                        $"Radio: temperature {F(RfTemp(r.RfTemp))} °C · RSSI {r.Rssi} · Doppler {r.Doppler} · PA {F(PaTemp(r.PaTemp))} °C, forward ≈{F(PowerMilliwatt(r.PaForward), "0")} mW, reflected ≈{F(PowerMilliwatt(r.PaReverse), "0")} mW"));
            o.Add(Loc.T($"Antenne aperte {(r.Ant0 ? 1 : 0)}{(r.Ant1 ? 1 : 0)}{(r.Ant2 ? 1 : 0)}{(r.Ant3 ? 1 : 0)} · riavvii {r.Reboots} · ultimo comando DTMF {r.DtmfCommand}{(r.DtmfOk ? " (riuscito)" : "")}",
                        $"Antennas deployed {(r.Ant0 ? 1 : 0)}{(r.Ant1 ? 1 : 0)}{(r.Ant2 ? 1 : 0)}{(r.Ant3 ? 1 : 0)} · reboots {r.Reboots} · last DTMF command {r.DtmfCommand}{(r.DtmfOk ? " (ok)" : "")}"));
            if (r.FrameType is 14 or 15 or 13 or 17 or 18 or 19 or 21 or 22)
            {
                var text = new string(frame.Skip(56).TakeWhile(x => x != 0).Select(x => x >= 32 && x < 127 ? (char)x : '·').ToArray()).Trim();
                if (text.Length > 0 && !text.All(c => c == '.' || c == '·')) o.Add(Loc.T("Messaggio: ", "Message: ") + text);
            }
            return o;
        }

        // ------------------------------------------------------------------ whole orbit and high resolution data
        public sealed record WholeOrbitSample(double BlackChassis, double SilverChassis, double BlackPanel, double SilverPanel,
            double XpTemp, double XmTemp, double YpTemp, double YmTemp, int Photo1mV, int Photo2mV, int Photo3mV, int PhotoCurrentmA, int BatterymV, int SystemmA);
        public sealed record HighResSample(int SunXp, int SunYp, int SunYm, int SunZp, int SunZm, int PhotoCurrentmA, int BatterymV);

        /// <summary>The 104 one-minute samples carried by the 12 whole orbit frames (types 0..11, 200 payload bytes each).</summary>
        public static List<WholeOrbitSample> ParseWholeOrbit(IReadOnlyList<byte[]> framesInOrder)
        {
            var data = framesInOrder.SelectMany(f => f.Skip(56).Take(200)).ToArray(); var o = new List<WholeOrbitSample>();
            for (var s = 0; s < 104 && (s + 1) * 23 <= data.Length; s++)
            {
                var b = new Bits(data, s * 23);
                int c1 = b.Get(12), c2 = b.Get(12), c3 = b.Get(12), c4 = b.Get(12), t1 = b.Get(10), t2 = b.Get(10), t3 = b.Get(10), t4 = b.Get(10);
                int p1 = b.Get(16), p2 = b.Get(16), p3 = b.Get(16), pc = b.Get(16), bv = b.Get(16), sc = b.Get(16);
                o.Add(new WholeOrbitSample(ChassisBlack(c1), ChassisSilver(c2), PanelBlack(c3), PanelSilver(c4), PanelTempXp(t1), PanelTempXm(t2), PanelTempYp(t3), PanelTempYm(t4), p1, p2, p3, pc, bv, sc));
            }
            return o;
        }

        /// <summary>The 60 one-second samples carried by the three high resolution frames (12, 16, 20).</summary>
        public static List<HighResSample> ParseHighRes(IReadOnlyList<byte[]> framesInOrder)
        {
            var data = framesInOrder.SelectMany(f => f.Skip(56).Take(200)).ToArray(); var o = new List<HighResSample>();
            for (var s = 0; s < 60 && (s + 1) * 10 <= data.Length; s++)
            {
                var b = new Bits(data, s * 10);
                o.Add(new HighResSample(b.Get(10), b.Get(10), b.Get(10), b.Get(10), b.Get(10), b.Get(15) * 2, b.Get(15) * 2));   // the last two are sent without their lowest bit
            }
            return o;
        }

        /// <summary>Collects the frames of a sequence and reports each whole orbit / high resolution set once it is complete.</summary>
        public sealed class Collector
        {
            private readonly Dictionary<int, SortedDictionary<int, byte[]>> _wo = new();
            private readonly SortedDictionary<int, (int seq, byte[] f)> _hr = new();
            public Action<string, IReadOnlyList<WholeOrbitSample>>? OnWholeOrbit;
            public Action<string, IReadOnlyList<HighResSample>>? OnHighRes;

            public void Add(byte[] frame)
            {
                var r = ParseRealtime(frame); if (r == null) return;
                if (r.FrameType <= 11)
                {
                    if (!_wo.TryGetValue(r.Sequence, out var set)) { _wo[r.Sequence] = set = new(); if (_wo.Count > 4) _wo.Remove(_wo.Keys.Min()); }
                    set[r.FrameType] = frame;
                    if (set.Count == 12) { _wo.Remove(r.Sequence); OnWholeOrbit?.Invoke($"sequenza {r.Sequence}", ParseWholeOrbit(set.Values.ToList())); }
                }
                else if (r.FrameType is 12 or 16 or 20)
                {
                    _hr[r.FrameType] = (r.Sequence, frame);
                    if (_hr.Count == 3 && _hr.Values.Max(x => x.seq) - _hr.Values.Min(x => x.seq) <= 1)
                    {
                        var list = _hr.Values.Select(x => x.f).ToList(); var seq = _hr.Values.Max(x => x.seq); _hr.Clear();
                        OnHighRes?.Invoke($"sequenza {seq}", ParseHighRes(list));
                    }
                    else if (_hr.Count == 3) _hr.Remove(_hr.OrderBy(x => x.Value.seq).First().Key);
                }
            }
        }
    }
}
