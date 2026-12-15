using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Services.Acars;

namespace SDRCrew.Desktop.Views.Acars
{
    /// <summary>What an ACARS message means, in plain words: the kind of message from its label, the parts of its text that
    /// follow a known layout (ground station identification, positions), and the codes worth looking up.</summary>
    public sealed class AcarsExplanation
    {
        public string Kind { get; init; } = "";
        /// <summary>Housekeeping traffic (link tests, squitters, pings) rather than a message about a flight.</summary>
        public bool IsService { get; init; }
        public IReadOnlyList<string> Lines { get; init; } = Array.Empty<string>();
        /// <summary>Four-letter codes in the text that may be airports (to be looked up).</summary>
        public IReadOnlyList<string> AirportCandidates { get; init; } = Array.Empty<string>();
    }

    public static class AcarsExplainer
    {
        private static string L(string it, string en) => SDRCrew.Web.Loc.T(it, en);

        private static readonly Regex Squitter = new(@"^(\d{2})([A-Z])([A-Z])([A-Z]{3})([A-Z]{4})(\d)([A-Z]+)$", RegexOptions.Compiled);
        private static readonly Regex Icao = new(@"(?<![A-Z0-9])([A-Z]{4})(?![A-Z0-9])", RegexOptions.Compiled);

        public static AcarsExplanation Explain(AcarsMessage m)
        {
            var lines = new List<string>();
            var label = m.Label;
            string kind;
            var service = false;

            switch (label)
            {
                case "_d":
                    kind = L("Ping del collegamento", "Link ping"); service = true;
                    lines.Add(L("Messaggio vuoto che serve solo a tenere attivo il collegamento tra l'aereo e la stazione a terra.", "An empty message that only keeps the link between the aircraft and the ground station alive."));
                    break;
                case "SQ":
                    kind = L("Segnale della stazione a terra", "Ground station beacon"); service = true;
                    lines.Add(L("Segnale che le stazioni a terra trasmettono a intervalli regolari per farsi riconoscere dagli aerei.", "A signal ground stations send at regular intervals so aircraft can recognise them."));
                    var sq = Squitter.Match(m.Text);
                    if (sq.Success)
                        lines.Add(L($"Stazione: {sq.Groups[4].Value} (aeroporto {sq.Groups[5].Value}) · rete {sq.Groups[7].Value}", $"Station: {sq.Groups[4].Value} (airport {sq.Groups[5].Value}) · network {sq.Groups[7].Value}"));
                    break;
                case "SA":
                    kind = L("Avviso sui mezzi di comunicazione", "Media advisory"); service = true;
                    lines.Add(L("L'aereo comunica quali collegamenti (VHF, satellite, HF) sta usando o ha disponibili.", "The aircraft reports which links (VHF, satellite, HF) it is using or has available."));
                    break;
                case "H1":
                    kind = L("Dati dai sistemi di bordo", "Data from the aircraft's systems");
                    lines.Add(L("Messaggio da o verso i sistemi di bordo (computer di volo, avionica): rapporti di posizione, piani di volo, dati di prestazione.", "A message to or from the aircraft's own systems (flight computer, avionics): position reports, flight plans, performance data."));
                    break;
                case "H2":
                    kind = L("Rapporto meteo", "Weather report");
                    lines.Add(L("Osservazione meteorologica trasmessa dall'aereo.", "A meteorological observation sent by the aircraft."));
                    break;
                case "H3":
                    kind = L("Rapporto di formazione di ghiaccio", "Icing report");
                    lines.Add(L("Segnalazione di ghiaccio incontrato in volo.", "A report of icing met in flight."));
                    break;
                case "5Z":
                    kind = L("Messaggio libero della compagnia", "Airline free message");
                    lines.Add(L("Messaggio a formato libero tra l'equipaggio e la compagnia: ogni compagnia lo usa a modo suo (gate, passeggeri, carburante, manutenzione).", "Free-form message between the crew and the airline: each airline uses it its own way (gate, passengers, fuel, maintenance)."));
                    break;
                case "1L":
                    kind = L("Rapporto di volo della compagnia", "Airline flight report");
                    lines.Add(L("Messaggio definito dalla compagnia, in genere un rapporto di posizione o di operazioni di volo.", "An airline-defined message, usually a position or flight operations report."));
                    break;
                default:
                    if (label.StartsWith("Q"))
                    {
                        kind = L("Controllo del collegamento", "Link control"); service = true;
                        lines.Add(label == "Q0" ? L("Prova del collegamento radio tra l'aereo e la stazione a terra.", "A test of the radio link between the aircraft and the ground station.")
                                                : L("Messaggio di controllo del collegamento tra aereo e stazione a terra.", "A control message for the link between aircraft and ground station."));
                    }
                    else if (label.Length == 2 && (char.IsDigit(label[0]) || label[0] is >= 'A' and <= 'Z'))
                    {
                        kind = L("Messaggio della compagnia", "Airline message");
                        lines.Add(L($"Etichetta {label}: messaggio il cui formato è definito dalla compagnia o dal costruttore dell'aereo; il significato esatto dipende da chi lo manda.", $"Label {label}: a message whose layout is defined by the airline or the aircraft maker; its exact meaning depends on who sends it."));
                    }
                    else
                    {
                        kind = L("Altro", "Other");
                    }
                    break;
            }

            lines.Add(m.IsDownlink
                ? L("Direzione: dall'aereo verso terra.", "Direction: from the aircraft to the ground.")
                : L("Direzione: da terra verso l'aereo.", "Direction: from the ground to the aircraft."));
            if (m.FlightId != null && m.FlightId.Length >= 3)
                lines.Add(L($"Volo {m.FlightId} (le prime due lettere sono il codice della compagnia).", $"Flight {m.FlightId} (the first two letters are the airline code)."));

            // positions written as N44512E012301 = N 44°51.2', E 012°30.1'
            if (AirPositions.TryFromText(m.Text, out var lat, out var lon))
                lines.Add(L($"Posizione nel testo: {lat.ToString("0.000", CultureInfo.InvariantCulture)}°, {lon.ToString("0.000", CultureInfo.InvariantCulture)}°", $"Position in the text: {lat.ToString("0.000", CultureInfo.InvariantCulture)}°, {lon.ToString("0.000", CultureInfo.InvariantCulture)}°"));

            var airports = service ? new List<string>() : Icao.Matches(m.Text).Select(x => x.Groups[1].Value).Distinct().Take(6).ToList();
            return new AcarsExplanation { Kind = kind, IsService = service, Lines = lines, AirportCandidates = airports };
        }
    }
}
