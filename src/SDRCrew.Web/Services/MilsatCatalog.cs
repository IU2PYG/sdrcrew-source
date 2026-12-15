using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SDRCrew.Web.Services
{
    public sealed record MilsatChannel(double FreqMHz, string Group, int WidthKHz, int Channel, string NoteIt, string NoteEn)
    {
        public long FrequencyHz => (long)Math.Round(FreqMHz * 1e6);
        public string Note => Loc.T(NoteIt, string.IsNullOrEmpty(NoteEn) ? NoteIt : NoteEn);
    }

    public sealed record MilsatGroup(string Id, string NameIt, string NameEn)
    {
        public string Name => Loc.T(NameIt, NameEn);
        public override string ToString() => Name;
    }

    /// <summary>
    /// UHF military satellite (FLTSATCOM / UFO / Gapfiller / LEASAT) downlinks, 243-270 MHz. Listening only: only downlink frequencies are kept.
    /// The channel plan follows MIL-STD-188-181 as logged by hobby monitors (RadioReference); "reported" ones come from Italian listeners.
    /// Many channels are encrypted or idle and which transponder is active changes over time.
    /// </summary>
    public static partial class MilsatCatalog
    {
        public static readonly MilsatGroup[] Groups =
        {
            new("reported", "Segnalate dagli ascoltatori", "Reported by listeners"),
            new("fleet", "Fleet Broadcast (25 kHz)", "Fleet Broadcast (25 kHz)"),
            new("navy", "Navy (25 kHz)", "Navy (25 kHz)"),
            new("dod", "DoD (25 kHz)", "DoD (25 kHz)"),
            new("gap25", "Gapfiller (25 kHz)", "Gapfiller (25 kHz)"),
            new("ufo5", "UFO Gapfiller (5 kHz)", "UFO Gapfiller (5 kHz)"),
            new("afsat", "AFSAT / LEASAT (5 kHz)", "AFSAT / LEASAT (5 kHz)"),
            new("tp", "Transponder larghi / non identificati", "Wide / unidentified transponders"),
        };

        public static MilsatGroup? Group(string id) => Groups.FirstOrDefault(g => g.Id == id);

        // Listeners' reports: an Italian monitoring page (IZ0KBA, 2020-2022) and the I6IBE page (2015); 256.850 is a FLTSAT-8 channel
        // that RadioReference logs as "bootleggers". Pirates often sit a few kHz off the official channel.
        public static readonly MilsatChannel[] Reported =
        {
            new(261.200, "reported", 25, 0, "QSO in italiano (segnalata)", "Italian QSOs (reported)"),
            new(255.350, "reported", 25, 18, "QSO in italiano (segnalata)", "Italian QSOs (reported)"),
            new(255.550, "reported", 25, 20, "Portoghese/brasiliani; FLTSAT-8 Atlantico, centro del gruppo di transponder", "Portuguese/Brazilian; FLTSAT-8 Atlantic, centre of the transponder group"),
            new(256.850, "reported", 25, 21, "FLTSAT-8 Atlantico: chiacchiere e abusivi", "FLTSAT-8 Atlantic: chatter and bootleggers"),
            new(252.150, "reported", 25, 12, "SSTV segnalata", "SSTV reported"),
            new(256.950, "reported", 25, 22, "Russo (segnalata)", "Russian (reported)"),
            new(245.800, "reported", 25, 0, "Segnalata, senza dettagli", "Reported, no details"),
            new(265.450, "reported", 25, 31, "Segnalata, senza dettagli", "Reported, no details"),
            new(257.600, "reported", 25, 0, "Segnalata, senza dettagli", "Reported, no details"),
            new(253.750, "reported", 25, 15, "Segnalata, senza dettagli", "Reported, no details"),
            new(253.900, "reported", 25, 0, "Segnalata, senza dettagli", "Reported, no details"),
        };

        private static IReadOnlyList<MilsatChannel>? _plan;
        public static IReadOnlyList<MilsatChannel> Plan => _plan ??= PlanRows.Select(ParseRow).ToList();

        public static IReadOnlyList<MilsatChannel> All => Reported.Concat(Plan).ToList();

        public static IEnumerable<MilsatChannel> InGroup(string id) => id == "reported" ? Reported : Plan.Where(c => c.Group == id);

        private static MilsatChannel ParseRow(string row)
        {
            var p = row.Split('|');
            var f = double.Parse(p[0], CultureInfo.InvariantCulture);
            var note = p.Length > 4 ? p[4] : "";
            return new MilsatChannel(f, p[1], int.Parse(p[2], CultureInfo.InvariantCulture), int.Parse(p[3], CultureInfo.InvariantCulture),
                p[1] == "tp" ? $"Transponder da {p[2]} kHz non identificato" : note, p[1] == "tp" ? $"Unidentified {p[2]} kHz transponder" : note);
        }

        /// <summary>The known channel closest to <paramref name="hz"/> within <paramref name="toleranceHz"/>, or null.</summary>
        public static MilsatChannel? Nearest(long hz, long toleranceHz = 7500) =>
            All.OrderBy(c => Math.Abs(c.FrequencyHz - hz)).Where(c => Math.Abs(c.FrequencyHz - hz) <= toleranceHz).FirstOrDefault();
    }

    /// <summary>A note the user wrote about a frequency (who is on it, in which language, what traffic).</summary>
    public class MilsatNote
    {
        public long FrequencyHz { get; set; }
        public string Text { get; set; } = "";
    }

    public class MilsatFavorite
    {
        public long FrequencyHz { get; set; }
        public string Label { get; set; } = "";
    }
}
