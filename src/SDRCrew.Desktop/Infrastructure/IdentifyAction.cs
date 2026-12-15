using System;
using System.Threading.Tasks;
using System.Windows;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.SigId;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>The "Identifica" button of the receiving tabs: measure the signal on the tuned frequency for about 3 s and open the signal search with the result.</summary>
    public static class IdentifyAction
    {
        private static bool _busy;

        public static async Task RunAsync(SpectrumEngine engine, long tunedHz, bool running, double channelBandwidthHz)
        {
            if (_busy) return;
            _busy = true;
            try
            {
                SignalMeasurement? meas = null;
                if (running)
                {
                    var m = new SignalMeasurer(tunedHz - engine.CenterFrequencyHz);
                    void H(byte[] iq, int n) { lock (m) m.Add(iq, n); }
                    engine.IqBlock += H;
                    try { for (var i = 0; i < 40; i++) { await Task.Delay(100); lock (m) { if (m.SecondsCollected >= 3) break; } } }
                    finally { engine.IqBlock -= H; }
                    lock (m) meas = m.Result();
                }
                (Application.Current.MainWindow as MainWindow)?.ShowSignalId(tunedHz / 1e6, channelBandwidthHz, meas);
            }
            finally { _busy = false; }
        }
    }
}
