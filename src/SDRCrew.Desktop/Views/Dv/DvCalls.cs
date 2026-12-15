using System;
using System.Globalization;
using System.Text.RegularExpressions;
using SDRCrew.Desktop.Infrastructure;

namespace SDRCrew.Desktop.Views.Dv
{
    // One DMR call (a transmission) as shown in the "Trasmissioni" table. Fields are filled when the call starts
    // (repeater, slot, colour code, talkgroup, operator) and Duration keeps growing while the call is live.
    public class DvCallRow : ObservableObject
    {
        private static readonly CultureInfo It = CultureInfo.GetCultureInfo("it-IT");

        private string _callsign = "", _name = "", _city = "";
        private DateTime _lastActivity;
        private bool _live = true;

        public DateTime Start { get; init; }
        public string RepeaterId { get; init; } = "";
        public string RepeaterCallsign { get; init; } = "";
        public string Slot { get; init; } = "";
        public string ColorCode { get; init; } = "";
        public string TgId { get; init; } = "";
        public string TgName { get; init; } = "";
        public uint OperatorId { get; init; }

        public string Callsign { get => _callsign; set => Set(ref _callsign, value); }
        public string Name { get => _name; set => Set(ref _name, value); }
        public string City { get => _city; set => Set(ref _city, value); }

        public string OperatorIdText => OperatorId.ToString(CultureInfo.InvariantCulture);
        public string StartText => Start.ToString("HH:mm:ss", It);

        public DateTime LastActivity => _lastActivity;
        public bool Live => _live;

        // Shown as "—" until a call has been observed for a second or more (a single decoded line carries no end time).
        public string DurationText
        {
            get
            {
                var secs = (int)Math.Round((_lastActivity - Start).TotalSeconds);
                var text = secs < 1 ? "—" : secs < 60 ? $"{secs} s" : $"{secs / 60}:{secs % 60:00}";
                return _live ? "● " + text : text;
            }
        }

        public DvCallRow(DateTime start) { Start = start; _lastActivity = start; }

        public void Touch(DateTime at)
        {
            if (at <= _lastActivity) return;
            _lastActivity = at;
            OnPropertyChanged(nameof(DurationText));
        }

        public void Close()
        {
            if (!_live) return;
            _live = false;
            OnPropertyChanged(nameof(Live));
            OnPropertyChanged(nameof(DurationText));
        }
    }

    // What dsd-neo writes for a DMR call: "DMR TGT: 00022232; SRC: 02229545; CC: 15; Group;  Slot 2" (already followed
    // by "(callsign, city · TG ...)" once the engine has enriched it - those parts are ignored here and re-resolved).
    public static class DvCallParser
    {
        private static readonly Regex Src = new(@"SRC:\s*(\d{1,9})", RegexOptions.Compiled);
        private static readonly Regex Tgt = new(@"TGT:\s*(\d{1,9})", RegexOptions.Compiled);
        private static readonly Regex Cc = new(@"\bCC:\s*(\d{1,2})", RegexOptions.Compiled);
        private static readonly Regex Slot = new(@"\bSlot\s*(\d)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public record ParsedCall(uint SourceId, uint TargetId, string Slot, string ColorCode);

        // False for everything that is not a call from a real radio: the start-up banner, the "IP ID" data-network
        // lines, idle "TGT: 0; SRC: 0" frames.
        public static bool TryParse(string text, out ParsedCall call)
        {
            call = null!;
            if (!text.StartsWith("DMR", StringComparison.Ordinal)) return false;
            if (!(Src.Match(text) is { Success: true } s) || !uint.TryParse(s.Groups[1].Value, out var src) || src == 0) return false;
            uint.TryParse(Tgt.Match(text) is { Success: true } t ? t.Groups[1].Value : "0", out var tgt);
            var cc = Cc.Match(text) is { Success: true } c ? int.Parse(c.Groups[1].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) : "";
            var slot = Slot.Match(text) is { Success: true } sl ? sl.Groups[1].Value : "";
            call = new ParsedCall(src, tgt, slot, cc);
            return true;
        }
    }
}
