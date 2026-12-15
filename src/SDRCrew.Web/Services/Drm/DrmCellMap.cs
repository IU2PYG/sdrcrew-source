using System;
using System.Numerics;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>Robustness modes A-D of DRM (ETSI ES 201 980, 8.2).</summary>
    public enum DrmMode { A = 0, B = 1, C = 2, D = 3 }

    /// <summary>
    /// The grid of one DRM super-frame: for every OFDM symbol and carrier what the cell is (MSC, SDC, FAC, pilot of which kind, DC) and the value of the pilots.
    /// Port of CCellMappingTable::MakeTable of Dream (Volker Fischer, TU Darmstadt, GPL-2.0-or-later) with the tables of <see cref="DrmTables"/> (ES 201 980, 8.4 and 8.5).
    /// The sample rate is the one of the complex input: the carrier spacing is rate / fftSize, carrier k sits in FFT bin k (DC = bin 0).
    /// </summary>
    internal sealed class DrmCellMap
    {
        // flags, one bit each (a cell can be a pilot and a boosted one at the same time)
        public const int DC = 1, Msc = 2, Sdc = 4, Fac = 8, TimePilot = 16, FreqPilot = 32, ScatPilot = 64, Boosted = 128;
        public static bool IsData(int c) => (c & (Msc | Sdc | Fac)) != 0;
        public static bool IsPilot(int c) => (c & (TimePilot | FreqPilot | ScatPilot)) != 0;

        public const int FramesPerSuperframe = 3, NumFacCells = 65;
        public const double PowData = 1.0, PowPilot = 2.0, PowBoosted = 4.0;

        public DrmMode Mode; public int Occupancy;       // 0..5: spectrum occupancy 4.5, 5, 9, 10, 18, 20 kHz
        public int SampleRate, FftSize, GuardSize, SymbolBlock, SymbolsPerFrame, SymbolsPerSuperframe, NumCarriers, Kmin, Kmax;
        public int ScatTimeInt, ScatFreqInt, NumMscCellsPerFrame, MscDummyCells, NumSdcCellsPerSuperframe, MaxMscCellsPerSymbol;
        public int[][] Map = Array.Empty<int[]>();          // [symbol][carrier - Kmin]
        public Complex[][] Pilots = Array.Empty<Complex[]>();
        public int[] MscPerSym = Array.Empty<int>(), FacPerSym = Array.Empty<int>(), SdcPerSym = Array.Empty<int>();
        public double AvPowerPerSymbol, AvScatPilotPower;

        private static (int num, int den) TgTu(DrmMode m) => m switch { DrmMode.A => (1, 9), DrmMode.B => (1, 4), DrmMode.C => (4, 11), _ => (11, 14) };
        private static int FftBase(DrmMode m) => m switch { DrmMode.A => 1152, DrmMode.B => 1024, DrmMode.C => 704, _ => 448 };
        private static int SymPerFrame(DrmMode m) => m switch { DrmMode.A => 15, DrmMode.B => 15, DrmMode.C => 20, _ => 24 };

        private static int Mod(int x, int y) => x < 0 ? x % y + y : x % y;
        private static Complex Polar(double r, int phase1024) => new(r * Math.Cos(2 * Math.PI * phase1024 / 1024), r * Math.Sin(2 * Math.PI * phase1024 / 1024));

        public DrmCellMap(DrmMode mode, int occupancy, int sampleRate = 24000) { Mode = mode; Occupancy = occupancy; SampleRate = sampleRate; Build(); }

        private void Build()
        {
            var m = (int)Mode; var so = Occupancy;
            Kmin = DrmTables.TableCarrierKmin[so][m]; Kmax = DrmTables.TableCarrierKmax[so][m];
            FftSize = FftBase(Mode) * SampleRate / 48000; var (te, td) = TgTu(Mode);
            SymbolsPerFrame = SymPerFrame(Mode); SymbolsPerSuperframe = SymbolsPerFrame * FramesPerSuperframe;
            int[][] fac, timePil, freqPil, scatGain; int[] scatConst; int[][] w, z; int q;
            switch (Mode)
            {
                case DrmMode.A: fac = DrmTables.TableFACRobModA; timePil = DrmTables.TableTimePilRobModA; freqPil = DrmTables.TableFreqPilRobModA; ScatTimeInt = 5; ScatFreqInt = 4; scatConst = DrmTables.TableScatPilConstRobModA; w = DrmTables.ScatPilWRobModA; z = DrmTables.ScatPilZRobModA; q = DrmTables.ScatPilQRobModA; scatGain = DrmTables.ScatPilGainRobModA; break;
                case DrmMode.B: fac = DrmTables.TableFACRobModB; timePil = DrmTables.TableTimePilRobModB; freqPil = DrmTables.TableFreqPilRobModB; ScatTimeInt = 3; ScatFreqInt = 2; scatConst = DrmTables.TableScatPilConstRobModB; w = DrmTables.ScatPilWRobModB; z = DrmTables.ScatPilZRobModB; q = DrmTables.ScatPilQRobModB; scatGain = DrmTables.ScatPilGainRobModB; break;
                case DrmMode.C: fac = DrmTables.TableFACRobModC; timePil = DrmTables.TableTimePilRobModC; freqPil = DrmTables.TableFreqPilRobModC; ScatTimeInt = 2; ScatFreqInt = 2; scatConst = DrmTables.TableScatPilConstRobModC; w = DrmTables.ScatPilWRobModC; z = DrmTables.ScatPilZRobModC; q = DrmTables.ScatPilQRobModC; scatGain = DrmTables.ScatPilGainRobModC; break;
                default: fac = DrmTables.TableFACRobModD; timePil = DrmTables.TableTimePilRobModD; freqPil = DrmTables.TableFreqPilRobModD; ScatTimeInt = 3; ScatFreqInt = 1; scatConst = DrmTables.TableScatPilConstRobModD; w = DrmTables.ScatPilWRobModD; z = DrmTables.ScatPilZRobModD; q = DrmTables.ScatPilQRobModD; scatGain = DrmTables.ScatPilGainRobModD; break;
            }
            var gain = scatGain[so]; var colWz = w[0].Length;
            NumCarriers = Kmax - Kmin + 1; GuardSize = FftSize * te / td; SymbolBlock = FftSize + GuardSize;
            Map = new int[SymbolsPerSuperframe][]; Pilots = new Complex[SymbolsPerSuperframe][];
            for (var i = 0; i < SymbolsPerSuperframe; i++) { Map[i] = new int[NumCarriers]; Pilots[i] = new Complex[NumCarriers]; }
            MscPerSym = new int[SymbolsPerSuperframe]; FacPerSym = new int[SymbolsPerSuperframe]; SdcPerSym = new int[SymbolsPerSuperframe];
            int freqCounter = 0, timeCounter = 0, facCounter = 0, numTimePilots = timePil.Length;
            for (var sym = 0; sym < SymbolsPerSuperframe; sym++)
            {
                var frameSym = sym % SymbolsPerFrame;
                if (frameSym == 0) facCounter = 0;
                var scatCounter = (int)((double)(Kmin - (int)(ScatFreqInt / 2.0 + .5) - ScatFreqInt * Mod(frameSym, ScatTimeInt)) / (ScatFreqInt * ScatTimeInt));
                for (var car = Kmin; car <= Kmax; car++)
                {
                    var ci = car - Kmin;
                    Map[sym][ci] = Msc;
                    if (Mode is DrmMode.A or DrmMode.B) { if (sym == 0 || sym == 1) Map[sym][ci] = Sdc; }
                    else if (sym == 0 || sym == 1 || sym == 2) Map[sym][ci] = Sdc;
                    if (facCounter < NumFacCells && fac[facCounter][0] * NumCarriers + fac[facCounter][1] == frameSym * NumCarriers + car) { facCounter++; Map[sym][ci] = Fac; }

                    // scattered (gain reference) pilots
                    if (car == (int)(ScatFreqInt / 2.0 + .5) + ScatFreqInt * Mod(frameSym, ScatTimeInt) + ScatFreqInt * ScatTimeInt * scatCounter)
                    {
                        scatCounter++; Map[sym][ci] = ScatPilot;
                        var inn = Mod(frameSym, scatConst[1]); var im = (int)((double)frameSym / scatConst[1]);
                        var ip = (int)((double)(car - scatConst[2] - inn * scatConst[0]) / (scatConst[0] * scatConst[1]));
                        var phase = Mod(4 * z[inn][im] + ip * w[inn][im] + ip * ip * (1 + frameSym) * q, 1024);
                        var boosted = false; for (var i = 0; i < gain.Length; i++) if (gain[i] == car) boosted = true;
                        if (boosted) { Pilots[sym][ci] = Polar(Math.Sqrt(PowBoosted), phase); Map[sym][ci] |= Boosted; }
                        else Pilots[sym][ci] = Polar(Math.Sqrt(PowPilot), phase);
                    }

                    // time reference pilots at the start of each frame
                    if (frameSym == 0 && timePil[timeCounter][0] == car)
                    {
                        if ((Map[sym][ci] & ScatPilot) != 0) Map[sym][ci] |= TimePilot; else Map[sym][ci] = TimePilot;
                        Pilots[sym][ci] = Polar(Math.Sqrt(PowPilot), timePil[timeCounter][1]);
                        timeCounter = timeCounter == numTimePilots - 1 ? 0 : timeCounter + 1;
                    }

                    // frequency reference pilots in every symbol
                    if (freqPil[freqCounter][0] == car)
                    {
                        if ((Map[sym][ci] & (TimePilot | ScatPilot)) != 0) Map[sym][ci] |= FreqPilot; else Map[sym][ci] = FreqPilot;
                        var special = Mode == DrmMode.D && freqCounter != freqPil.Length - 1 && frameSym % 2 == 1;
                        Pilots[sym][ci] = Polar(Math.Sqrt(PowPilot), special ? Mod(freqPil[freqCounter][1] + 512, 1024) : freqPil[freqCounter][1]);
                        freqCounter = freqCounter == freqPil.Length - 1 ? 0 : freqCounter + 1;
                    }

                    if (car == 0) Map[sym][ci] = DC;
                    if (Mode == DrmMode.A && (car == -1 || car == 1)) Map[sym][ci] = DC;
                }
            }

            // count the cells
            int mscCounter = 0, scatCount = 0; var avPow = 0.0; var avScat = 0.0; NumSdcCellsPerSuperframe = 0; MaxMscCellsPerSymbol = 0;
            for (var sym = 0; sym < SymbolsPerSuperframe; sym++)
            {
                for (var c = 0; c < NumCarriers; c++)
                {
                    var f = Map[sym][c];
                    if ((f & Msc) != 0) { MscPerSym[sym]++; mscCounter++; }
                    if ((f & Fac) != 0) FacPerSym[sym]++;
                    if ((f & Sdc) != 0) { SdcPerSym[sym]++; NumSdcCellsPerSuperframe++; }
                    if ((f & DC) == 0)
                    {
                        if (IsData(f)) avPow += PowData;
                        else if ((f & Boosted) != 0) { avPow += PowBoosted; if ((f & ScatPilot) != 0) { avScat += PowBoosted; scatCount++; } }
                        else { avPow += PowPilot; if ((f & ScatPilot) != 0) { avScat += PowPilot; scatCount++; } }
                    }
                }
                MaxMscCellsPerSymbol = Math.Max(MaxMscCellsPerSymbol, MscPerSym[sym]);
            }
            NumMscCellsPerFrame = mscCounter / FramesPerSuperframe;
            MscDummyCells = mscCounter - NumMscCellsPerFrame * FramesPerSuperframe;
            MscPerSym[SymbolsPerSuperframe - 1] -= MscDummyCells;
            AvPowerPerSymbol = avPow / SymbolsPerSuperframe; AvScatPilotPower = avScat / scatCount;
        }
    }
}
