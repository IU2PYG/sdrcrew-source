using System;
using System.Collections.Generic;

namespace SDRCrew.Desktop.Infrastructure
{
    // Version 3.4 moved the AUDIO card right under the receiver card (SORGENTE) in these tabs. PanelState saves the open/closed state of a panel keyed by the position
    // of the panel among the tab's panels, so a profile saved with the old order would give the audio card the state of the card that used to sit there (and the other way round).
    // The panels between the receiver card and the old place of the audio card (count in the table) shift down by one, the audio card takes the first of them.
    public static class PanelLayoutMigration
    {
        public const string AudioOrderMarker = "@audio-card-under-receiver";

        // view type, number of cards between the receiver card and the old place of the audio card
        private static readonly (string View, int Between)[] AudioMoved =
        {
            ("SDRCrew.Desktop.Views.Radio.RadioView", 1), ("SDRCrew.Desktop.Views.Spectrum.SpectrumView", 1), ("SDRCrew.Desktop.Views.Dv.DvView", 2),
            ("SDRCrew.Desktop.Views.Scanner.ScannerView", 2), ("SDRCrew.Desktop.Views.Shortwave.ShortwaveView", 1), ("SDRCrew.Desktop.Views.Tetra.TetraView", 1),
        };

        public const string PassbandCardsMarker = "@passband-cards-first";

        // 3.4.6 put new cards at the top of the right column: PASSBAND in SDR Panadapter, PASSBAND + FAVOURITES in Shortwave. Every panel after them moved down.
        private static readonly (string View, int Added)[] CardsAddedOnTop =
        {
            ("SDRCrew.Desktop.Views.Spectrum.SpectrumView", 1), ("SDRCrew.Desktop.Views.Shortwave.ShortwaveView", 2),
        };

        /// <summary>The saved states with the positions of those tabs shifted past the new cards, which start open.</summary>
        public static Dictionary<string, bool> RemapPassbandCards(Dictionary<string, bool> old)
        {
            var result = new Dictionary<string, bool>();
            foreach (var kv in old)
            {
                var key = kv.Key; var hash = key.LastIndexOf('#');
                if (hash > 0 && int.TryParse(key.AsSpan(hash + 1), out var idx))
                {
                    var view = key.Substring(0, hash);
                    foreach (var (v, added) in CardsAddedOnTop)
                        if (v == view) { key = view + "#" + (idx + added); break; }
                }
                result[key] = kv.Value;
            }
            foreach (var (v, added) in CardsAddedOnTop)
                for (var i = 0; i < added; i++) result[v + "#" + i] = true;
            return result;
        }

        /// <summary>The saved states with the panel positions of the old tab layouts converted to the new ones.</summary>
        public static Dictionary<string, bool> RemapAudioCardOrder(Dictionary<string, bool> old)
        {
            var result = new Dictionary<string, bool>();
            foreach (var kv in old)
            {
                var key = kv.Key; var hash = key.LastIndexOf('#');
                if (hash > 0 && int.TryParse(key.AsSpan(hash + 1), out var idx))
                {
                    var view = key.Substring(0, hash);
                    foreach (var (v, between) in AudioMoved)
                    {
                        if (v != view) continue;
                        // old order: 0 receiver, 1..between the cards in the middle, between+1 audio; new order: 0 receiver, 1 audio, 2..between+1 the cards in the middle
                        if (idx >= 1 && idx <= between) idx++; else if (idx == between + 1) idx = 1;
                        key = view + "#" + idx; break;
                    }
                }
                result[key] = kv.Value;
            }
            return result;
        }
    }
}
