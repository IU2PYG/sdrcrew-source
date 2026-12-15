using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;

namespace SDRCrew.Desktop.Infrastructure
{
    // What the Hi-Fi tab shows for one source. Meta* are the three fields of the display's bottom row.
    public sealed record NowPlayingInfo(
        string Title,
        string Ticker,
        string Meta1,
        string Meta2,
        string Meta3,
        string? Badge,
        int? SignalBars,        // 0..5, null = this source has no real link-quality metric
        bool Locked,
        ImageSource? Art);

    // A module that can be "listened to" (DAB station, radio, digital voice). The Hi-Fi tab mirrors whichever
    // active source was started most recently.
    public interface INowPlayingSource
    {
        bool IsPlaying { get; }
        DateTime PlayingSince { get; }
        PcmAudioPlayer? Player { get; }
        bool Muted { get; set; }
        // Squelch state for sources that have one enabled (true = signal above the threshold); null = no squelch, always open.
        bool? SquelchGate { get; }
        NowPlayingInfo Describe();
        void StopPlayback();
    }

    public static class NowPlaying
    {
        private static readonly List<INowPlayingSource> Sources = new();

        public static void Register(INowPlayingSource source)
        {
            lock (Sources) { if (!Sources.Contains(source)) Sources.Add(source); }
        }

        public static INowPlayingSource? Current
        {
            get
            {
                lock (Sources)
                    return Sources.Where(s => s.IsPlaying && s.Player != null).OrderByDescending(s => s.PlayingSince).FirstOrDefault();
            }
        }
    }
}
