using System;
using System.IO;
using System.Text.Json;

namespace SDRCrew.Web.Services.Sdrplay
{
    /// <summary>
    /// The gain of the SDRplay receivers, one setting for the whole program (like <see cref="Soapy.HackrfStages"/>): every tab that can use an
    /// RSP shows the same card, and the server applies these values also while it is running. Whatever gain a tab asks for through the rtl_tcp
    /// protocol is ignored for an RSP: the card is the only control, because the RTL-SDR gain scale means nothing on this hardware.
    /// <list type="bullet">
    /// <item>Automatic: the API's AGC works on the IF gain (set point below) and the server steps the LNA state on overload / high IF reduction.</item>
    /// <item>Manual: the LNA state and the IF gain reduction come from the card.</item>
    /// </list>
    /// </summary>
    public static class SdrplayStages
    {
        private sealed class Data
        {
            public bool Manual { get; set; }
            public int Lna { get; set; } = 4;
            public int Ifgr { get; set; } = 40;
            public int SetPointDbfs { get; set; } = -30;
        }

        public const int MinIfgr = 20, MaxIfgr = 59, MinSetPoint = -60, MaxSetPoint = -20, DefaultSetPoint = -30;

        private static readonly object Gate = new();
        private static readonly string FilePath = Path.Combine(AppPaths.UserDataDir, "sdrplay_stages.json");
        private static Data _d = Load();

        /// <summary>Raised after any change of the card's values, from whichever thread made it.</summary>
        public static event Action? Changed;

        public static bool Manual => _d.Manual;
        public static int Lna => _d.Lna;
        public static int Ifgr => _d.Ifgr;
        public static int SetPointDbfs => _d.SetPointDbfs;

        public static void Set(bool manual, int lna, int ifgr, int setPointDbfs)
        {
            lock (Gate)
            {
                lna = Math.Clamp(lna, 0, 27);
                ifgr = Math.Clamp(ifgr, MinIfgr, MaxIfgr);
                setPointDbfs = Math.Clamp(setPointDbfs, MinSetPoint, MaxSetPoint);
                if (_d.Manual == manual && _d.Lna == lna && _d.Ifgr == ifgr && _d.SetPointDbfs == setPointDbfs) return;
                _d = new Data { Manual = manual, Lna = lna, Ifgr = ifgr, SetPointDbfs = setPointDbfs };
                try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); File.WriteAllText(FilePath, JsonSerializer.Serialize(_d)); } catch { }
            }
            Changed?.Invoke();
        }

        /// <summary>True for the receivers that are an SDRplay RSP: the connected ones and the "not connected" entry of the lists.</summary>
        public static bool IsSdrplayIndex(int deviceIndex) =>
            deviceIndex == 93 || (Soapy.SoapyDevices.IsSoapyIndex(deviceIndex)
                && (Soapy.SoapyDevices.DriverFor(deviceIndex) == "sdrplay" || (Soapy.SoapyDevices.ArgsFor(deviceIndex) is { } a && a.StartsWith("driver=sdrplay"))));

        // ---------------------------------------------------------------- what the receiver is doing now (written by the server, read by the card)

        public sealed record LiveState(bool Running, string Model, int LnaState, int MaxLnaState, int LnaReductionDb, int IfReductionDb, double GainDb, long LastOverloadTick, int Overloads);

        private static volatile LiveState? _live;
        public static LiveState? Live { get => _live; internal set => _live = value; }

        private static Data Load()
        {
            try { if (File.Exists(FilePath) && JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath)) is { } d) return d; }
            catch { /* corrupt file: defaults */ }
            return new Data();
        }
    }
}
