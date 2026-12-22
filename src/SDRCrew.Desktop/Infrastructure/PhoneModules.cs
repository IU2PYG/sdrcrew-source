using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Desktop.Views.Spectrum;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Modes;
using DeviceInfo = SDRCrew.Web.Models.DeviceInfo;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>
    /// What the phone page can do besides the SDR and DMR receivers: the other tabs (DAB, aircraft, ships, APRS, sensors, scanner, pagers,
    /// airband data, sondes) and the decoders of the digital modes. Everything goes through the same view models the PC screen uses.
    /// All methods run on the UI thread.
    /// </summary>
    internal static class PhoneModules
    {
        public static readonly string[] Ids = { "dab", "scanner", "adsb", "ais", "aprs", "rtl433", "pager", "acars", "vdl2", "hfdl", "sonde", "sat", "tetra" };

        private const int MaxRows = 60;

        private sealed class Row
        {
            public string k { get; set; } = "";       // key sent back with an action
            public string t { get; set; } = "";       // title
            public string s { get; set; } = "";       // second line
            public string r { get; set; } = "";       // right-hand text
            public double? lat { get; set; }
            public double? lon { get; set; }
            public bool on { get; set; }              // highlighted (playing, emergency, falling)
            public bool a { get; set; }               // has a "listen" action
            public string? img { get; set; }          // a picture to show under the text (name for the /sstv address)
        }

        private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(x => !string.IsNullOrWhiteSpace(x)));

        private static object? Model(string id, bool create)
            => (Application.Current?.MainWindow as MainWindow)?.TabModel(id == "sat" ? "satellite" : id, create);

        private static (IEnumerable<DeviceInfo>? List, DeviceInfo? Selected, Action<DeviceInfo> Set) Dongles(object? model)
            => model switch
            {
                Views.Spectrum.SpectrumViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Dv.DvViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Dab.DabViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Scanner.ScannerViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Adsb.AdsbViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Ais.AisViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Aprs.AprsViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Pager.PagerViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Acars.AcarsViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Vdl.VdlViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Hfdl.HfdlViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Sonde.SondeViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Satellite.SatelliteViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Tetra.TetraViewModel v => (v.Devices, v.SelectedDevice, d => v.SelectedDevice = d),
                Views.Rtl433.Rtl433ViewModel v => (v.Dongles, v.SelectedDongle, d => v.SelectedDongle = d),
                _ => (null, null, _ => { }),
            };

        /// <summary>The dongles a tab can use and the one it has chosen, for the phone's picker.</summary>
        public static object Devices(object? model)
        {
            var (list, selected, _) = Dongles(model);
            return new { sel = selected?.Index ?? -1, // receiver types that are only listed as "not connected" are noise on a phone
                list = list?.Where(d => !d.Name.Contains(SDRCrew.Web.Loc.T("(non collegato)", "(not connected)"))).Select(d => new { i = d.Index, n = d.Label }).ToArray() };
        }

        /// <summary>The phone chose another dongle for a tab ("sdr", "dv" or a module id). Ignored while that tab is receiving.</summary>
        public static void SelectDevice(string id, int index)
        {
            var model = id switch { "sdr" => RemoteListen.Radio, "dv" => RemoteListen.Dv, _ => Ids.Contains(id) ? Model(id, true) : null };
            var manager = App.Services.GetRequiredService<ModuleManager>();
            var running = id switch { "sdr" => RemoteListen.Radio?.IsRunning == true, "dv" => RemoteListen.Dv?.IsRunning == true, _ => Running(manager, id) };
            var (list, _, set) = Dongles(model);
            var device = list?.FirstOrDefault(d => d.Index == index);
            if (!running && device != null) set(device);
        }

        private static bool Running(ModuleManager m, string id) => id switch
        {
            "dab" => m.Dab.IsRunning,
            "scanner" => (Model(id, false) as Views.Scanner.ScannerViewModel)?.IsRunning == true,
            "adsb" => m.Adsb.IsRunning,
            "ais" => m.Ais.IsRunning,
            "aprs" => m.Aprs.IsRunning,
            "rtl433" => m.Rtl433.IsRunning,
            "pager" => m.Pager.IsRunning,
            "acars" => m.Acars.IsRunning,
            "vdl2" => m.Vdl.IsRunning,
            "hfdl" => m.Hfdl.IsRunning,
            "sonde" => m.Sonde.IsRunning,
            "sat" => m.Satellite.IsArmed || m.Satellite.IsRecording,
            "tetra" => Model(id, false) is Views.Tetra.TetraViewModel { IsRunning: true },
            _ => false,
        };

        public static string RunningMessage()
        {
            var m = App.Services.GetRequiredService<ModuleManager>();
            return JsonSerializer.Serialize(new { run = Ids.ToDictionary(i => i, i => Running(m, i)) });
        }

        public static void Command(string cmd, string id, string? key)
        {
            if (!Ids.Contains(id)) return;
            var model = Model(id, true);
            if (model == null) return;
            var (start, stop) = model switch
            {
                Views.Dab.DabViewModel v => (v.StartCommand, v.StopCommand),
                Views.Scanner.ScannerViewModel v => (v.StartCommand, v.StopCommand),
                Views.Adsb.AdsbViewModel v => (v.StartCommand, v.StopCommand),
                Views.Ais.AisViewModel v => (v.StartCommand, v.StopCommand),
                Views.Aprs.AprsViewModel v => (v.StartCommand, v.StopCommand),
                Views.Rtl433.Rtl433ViewModel v => (v.StartCommand, v.StopCommand),
                Views.Pager.PagerViewModel v => (v.StartCommand, v.StopCommand),
                Views.Acars.AcarsViewModel v => (v.StartCommand, v.StopCommand),
                Views.Vdl.VdlViewModel v => (v.StartCommand, v.StopCommand),
                Views.Hfdl.HfdlViewModel v => (v.StartCommand, v.StopCommand),
                Views.Sonde.SondeViewModel v => (v.StartCommand, v.StopCommand),
                Views.Tetra.TetraViewModel v => (v.StartCommand, v.StopCommand),
                _ => (null, null),
            };
            if (model is Views.Tetra.TetraViewModel tetra && TetraCommand(tetra, cmd, key)) return;
            switch (cmd)
            {
                case "mstart" when model is Views.Satellite.SatelliteViewModel sat: sat.AutoRecord = true; break;
                case "mstop" when model is Views.Satellite.SatelliteViewModel sat: sat.AutoRecord = false; break;
                case "mstart": if (start?.CanExecute(null) == true) start.Execute(null); break;
                case "mstop": if (stop?.CanExecute(null) == true) stop.Execute(null); break;
                case "mpause" when model is Views.Scanner.ScannerViewModel sc:
                    if (sc.PauseCommand.CanExecute(null)) sc.PauseCommand.Execute(null); break;
                case "mresume" when model is Views.Scanner.ScannerViewModel sc:
                    if (sc.ResumeCommand.CanExecute(null)) sc.ResumeCommand.Execute(null); break;
                case "mact" when model is Views.Dab.DabViewModel dab:
                    var station = dab.StationsView.Cast<Views.Dab.StationRow>().FirstOrDefault(x => DabKey(x) == key);
                    if (station != null && dab.ListenCommand.CanExecute(station)) dab.ListenCommand.Execute(station);
                    break;
                case "mact" when model is Views.Scanner.ScannerViewModel scan:
                    var slot = scan.MemoriesView.Cast<Views.Scanner.MemorySlot>().FirstOrDefault(x => x.Number.ToString() == key);
                    if (slot != null && scan.ListenMemoryCommand.CanExecute(slot)) scan.ListenMemoryCommand.Execute(slot);
                    break;
            }
        }

        // TETRA: a typed frequency, a carrier found by the search or a neighbour cell are tuned and listened to the way a double click does on the PC
        private static bool TetraCommand(Views.Tetra.TetraViewModel tetra, string cmd, string? key)
        {
            switch (cmd)
            {
                case "mscan":
                    if (tetra.ScanCommand.CanExecute(null)) tetra.ScanCommand.Execute(null);
                    return true;
                case "mtune" or "mact":
                    if (tetra.IsScanning) return true;
                    if (!double.TryParse((key ?? "").Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mhz)
                        || mhz < 30 || mhz > 1800) return true;
                    tetra.FrequencyHz = (long)Math.Round(mhz * 1e6);
                    if (!tetra.IsRunning && tetra.StartCommand.CanExecute(null)) tetra.StartCommand.Execute(null);
                    return true;
                default:
                    return false;
            }
        }

        private static void TetraRows(Views.Tetra.TetraViewModel v, List<Row> rows)
        {
            static string Mhz(long hz) => (hz / 1e6).ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
            // carriers of the last search, then the neighbour cells, the radios with a position, text messages and addresses
            rows.AddRange(v.Candidates.Select(x => new Row
            { k = Mhz(x.Candidate.FrequencyHz), t = x.FrequencyText, s = x.EncryptionText, r = x.LevelText, a = true }));
            rows.AddRange(v.NeighbourRows.Where(x => x.HasFrequency).Select(x => new Row
            { k = Mhz(x.CarrierHz), t = x.Frequency, s = SDRCrew.Web.Loc.T($"cella vicina {x.CellId} · LA {x.LocationArea}", $"neighbour cell {x.CellId} · LA {x.LocationArea}"), a = true, on = x.Tuned }));
            rows.AddRange(v.MapItems.Take(MaxRows).Select(x => new Row
            { t = x.Title, s = x.Details, lat = x.MapLat, lon = x.MapLon, on = x.Talking }));
            rows.AddRange(v.SdsRows.Take(20).Select(x => new Row { t = x.Text, s = Join(x.From + " → " + x.To, x.MessageType), r = x.Time }));
            rows.AddRange(v.SsiRows.Take(MaxRows).Select(x => new Row { t = Join(x.Ssi, x.Name), s = x.Status, r = x.LastSeen }));
        }

        private static string DabKey(Views.Dab.StationRow r) => r.ChannelLabel + "/" + r.SId;

        public static string Message(string id)
        {
            var manager = App.Services.GetRequiredService<ModuleManager>();
            var model = Model(id, true);
            var rows = new List<Row>();
            var status = "";
            switch (model)
            {
                case Views.Dab.DabViewModel v:
                    status = Join(v.StatusLabel, v.FrequencyLabel);
                    rows.AddRange(v.StationsView.Cast<Views.Dab.StationRow>().Select(x => new Row
                    { k = DabKey(x), t = x.Label, s = Join(x.EnsembleLabel, x.ChannelLabel, x.TypeText, x.WeakText), on = x.IsPlaying, a = x.CanListen }));
                    break;
                case Views.Scanner.ScannerViewModel v:
                    status = Join(v.FrequencyText + " MHz", v.StatusText);
                    rows.AddRange(v.MemoriesView.Cast<Views.Scanner.MemorySlot>().Where(x => x.IsUsed).Select(x => new Row
                    { k = x.Number.ToString(), t = x.Name, s = $"{x.FrequencyMHz:0.0000} MHz · {x.Mode.ToString().ToUpperInvariant()}", r = "M" + x.Number, a = true }));
                    rows.AddRange(v.History.Take(20).Select(x => new Row
                    { t = x.FrequencyText + " MHz", s = Join(x.Name, x.SnrText, x.CtcssText, x.DcsText, x.DurationText), r = x.TimeText }));
                    break;
                case Views.Adsb.AdsbViewModel v:
                    status = v.StatusLabel;
                    rows.AddRange(v.Aircraft.OrderBy(x => x.SeenSeconds).Take(MaxRows).Select(x => new Row
                    {
                        t = x.Title,
                        s = Join(x.Country, x.AltitudeFt is { } a ? a + " ft" : null, x.GroundSpeedKt is { } g ? $"{g:0} kt" : null, x.Squawk),
                        r = x.DistanceNm is { } d ? $"{d * 1.852:0} km" : x.SeenText,
                        lat = x.Lat, lon = x.Lon, on = x.SquawkIsEmergency,
                    }));
                    break;
                case Views.Ais.AisViewModel v:
                    status = v.StatusLabel;
                    rows.AddRange(v.Vessels.OrderByDescending(x => x.LastSeen).Take(MaxRows).Select(x => new Row
                    { t = x.Title, s = Join(x.SubTitle, x.MotionText), r = Join(x.DistanceText, x.LastSeenText), lat = x.MapLat, lon = x.MapLon }));
                    break;
                case Views.Aprs.AprsViewModel v:
                    status = Join(v.StatusLabel, v.FrequencyText);
                    rows.AddRange(v.Stations.OrderByDescending(x => x.LastHeard).Take(MaxRows).Select(x => new Row
                    { t = x.Name, s = Join(x.KindText, x.Details), r = x.LastHeardText, lat = x.Latitude, lon = x.Longitude }));
                    break;
                case Views.Rtl433.Rtl433ViewModel v:
                    status = Join(v.StatusLabel, v.FrequencyText);
                    rows.AddRange(v.DevicesView.Cast<Views.Rtl433.DeviceItem>().Take(MaxRows).Select(x => new Row
                    { t = x.Name, s = x.Meta, r = x.RelativeTime }));
                    break;
                case Views.Pager.PagerViewModel v:
                    status = v.StatusLabel;
                    rows.AddRange(v.MessagesView.Cast<Views.Pager.PagerMessageItem>().Take(MaxRows).Select(x => new Row
                    { t = x.TextOneLine, s = Join(x.Protocol, x.Address, x.FrequencyText), r = x.TimeText }));
                    break;
                case Views.Acars.AcarsViewModel v:
                    status = v.StatusLabel;
                    rows.AddRange(v.MessagesView.Cast<Views.Acars.AcarsMessageItem>().Take(MaxRows).Select(x => new Row
                    { t = Join(x.Aircraft, x.Flight, x.KindText), s = x.TextOneLine, r = x.TimeText }));
                    break;
                case Views.Vdl.VdlViewModel v:
                    status = v.StatusLabel;
                    rows.AddRange(v.MessagesView.Cast<Views.Vdl.VdlMessageItem>().Take(MaxRows).Select(x => new Row
                    { t = Join(x.Aircraft, x.Flight, x.KindText), s = Join(x.From + " → " + x.To, x.TextOneLine), r = x.TimeText }));
                    break;
                case Views.Hfdl.HfdlViewModel v:
                    status = v.StatusLabel;
                    rows.AddRange(v.MessagesView.Cast<Views.Hfdl.HfdlMessageItem>().Take(MaxRows).Select(x => new Row
                    { t = x.SourceText + " → " + x.DestText, s = Join(x.FrequencyText + " kHz", x.SummaryText), r = x.TimeText }));
                    break;
                case Views.Sonde.SondeViewModel v:
                    status = Join(v.StatusLabel, v.FrequencyText);
                    rows.AddRange(v.Sondes.OrderByDescending(x => x.LastHeard).Take(MaxRows).Select(x => new Row
                    { t = x.Id, s = Join(x.Type, x.AltitudeText, x.ClimbText, x.SpeedText), r = x.TimeText, lat = x.MapLat, lon = x.MapLon, on = x.Falling }));
                    break;
                case Views.Tetra.TetraViewModel v:
                    status = v.IsRunning
                        ? Join(v.StatusText, v.HasNetwork ? v.NetworkText : null, v.HasNetwork ? v.EncryptionText : null, v.VoiceStatusText)
                        : v.StatusText;
                    TetraRows(v, rows);
                    break;
                case Views.Satellite.SatelliteViewModel v:
                    status = Join(v.StatusLabel);
                    rows.AddRange(v.Passes.Where(x => x.Pass.EndUtc > DateTime.UtcNow).OrderBy(x => x.Pass.StartUtc).Take(25).Select(x => new Row
                    {
                        t = x.Name, s = Join(x.StartText, x.DurationText, x.ElevationText, x.DirectionText, x.StateText), r = x.CountdownText,
                        on = x.Pass.State is "recording" or "decoding" || (x.Pass.StartUtc <= DateTime.UtcNow && x.Pass.EndUtc > DateTime.UtcNow),
                    }));
                    rows.AddRange(v.Recordings.OrderByDescending(x => x.Recording.TimeUtc).Take(10).Select(x => new Row
                    {
                        t = x.Title, s = x.Subtitle, r = x.Recording.TimeUtc.ToLocalTime().ToString("dd/MM HH:mm"),
                        img = x.Recording.Images.FirstOrDefault(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) is { } f
                            ? "sat/" + Path.GetFileName(x.Recording.Folder.TrimEnd('\\', '/')) + "/" + Path.GetFileName(f) : null,
                    }));
                    break;
            }
            double? mylat = null, mylon = null;
            if (MaidenheadLocator.TryParse(StationLocator.Value, out var la, out var lo)) { mylat = la; mylon = lo; }
            return JsonSerializer.Serialize(new
            {
                mod = new
                {
                    id, running = Running(manager, id), status, rows, lat = mylat, lon = mylon, dev = Devices(model),
                    tet = model is Views.Tetra.TetraViewModel t ? new { freq = t.FrequencyText, scan = $"{t.ScanButtonLabel} ({t.ScanLowText.Replace(".0000", "")}-{t.ScanHighText.Replace(".0000", "")} MHz)", scanning = t.IsScanning } : null,
                }
            });
        }

        // ----- decoders of the digital modes: the same hub the PC's "Decodifica" window uses, listening to the Spectrum receiver -----

        public static void DecodeCommand(string cmd, string? value)
        {
            var radio = RemoteListen.Radio;
            if (radio == null) { (Application.Current?.MainWindow as MainWindow)?.ShowTab("spectrum"); radio = RemoteListen.Radio; }
            if (radio == null) return;
            var hub = DigitalHub.Shared;
            switch (cmd)
            {
                case "decmode":
                    if (value != "off") hub.SetSource(radio);
                    hub.DisplayMode = value switch
                    {
                        "dig" => SdrDisplayMode.Digitale,
                        "text" => SdrDisplayMode.Modi,
                        "sstv" => SdrDisplayMode.Sstv,
                        _ => SdrDisplayMode.Spettro,
                    };
                    break;
                case "decdig":
                    if (Enum.TryParse<DigitalMode>(value, out var mode)) hub.SelectedDigitalMode = mode;
                    break;
                case "dectext":
                    var info = ModeCatalog.All.FirstOrDefault(x => x.Id == value && !x.IsImage);
                    if (info != null) hub.SelectedModeInfo = info;
                    break;
                case "decclear":
                    if (hub.ClearModeTextCommand.CanExecute(null)) hub.ClearModeTextCommand.Execute(null);
                    break;
            }
        }

        /// <summary>The lists to choose from, sent once when the phone opens the decoders page.</summary>
        public static string DecodeLists() => JsonSerializer.Serialize(new
        {
            declists = new
            {
                dig = DigitalHub.DigitalModes.Select(x => x.ToString()),
                text = ModeCatalog.All.Where(x => !x.IsImage).Select(x => new { id = x.Id, g = x.Group, n = x.Name }),
            }
        });

        public static string DecodeMessage()
        {
            var hub = DigitalHub.Shared;
            var mine = hub.Source != null && ReferenceEquals(hub.Source, RemoteListen.Radio);
            var mode = !mine ? "off" : hub.DisplayMode switch
            {
                SdrDisplayMode.Digitale or SdrDisplayMode.Mappa => "dig",
                SdrDisplayMode.Modi => "text",
                SdrDisplayMode.Sstv => "sstv",
                _ => "off",
            };
            static string Tail(string s) => s.Length > 3000 ? s[^3000..] : s;
            return JsonSerializer.Serialize(new
            {
                dec = new
                {
                    mode,
                    dig = hub.SelectedDigitalMode.ToString(),
                    text = hub.SelectedModeInfo.Id,
                    status = mode == "sstv" ? hub.SstvStatusText : mode == "dig" ? hub.DigitalStatusText : hub.ModeInfoText,
                    bands = (mode == "sstv" ? hub.SuggestedSstvFrequencies : hub.SuggestedDigitalFrequencies).Select(x => new { n = x.Band, f = x.Hz }),
                    rows = hub.DigitalDecodes.OrderByDescending(x => x.PeriodStartUtc).Take(MaxRows).Select(x => new
                    { t = x.PeriodStartUtc.ToString("HH:mm:ss"), m = x.Message, snr = x.SnrDb, c = x.Country ?? "", f = x.AudioFreqHz }),
                    out1 = mode == "text" ? Tail(hub.ModeText) : "",
                    out2 = mode == "text" && hub.IsModeDual ? Tail(hub.ModeText2) : "",
                    prog = hub.SstvReceiving ? hub.SstvProgress : -1,
                    img = hub.SstvGallery.Take(12).Select(x => new { n = Path.GetFileName(x.FilePath), l = x.Label }),
                }
            });
        }

        /// <summary>Path of a received SSTV picture by its file name; only pictures that are in the gallery can be fetched.</summary>
        public static string? ImagePath(string name)
        {
            // a satellite picture: "sat/<recording folder>/<file>", only pictures of a listed recording
            if (name.StartsWith("sat/", StringComparison.Ordinal) && name.Split('/') is { Length: 3 } p
                && Model("satellite", false) is Views.Satellite.SatelliteViewModel sv)
                return sv.Recordings.Where(x => Path.GetFileName(x.Recording.Folder.TrimEnd('\\', '/')) == p[1])
                    .SelectMany(x => x.Recording.Images).FirstOrDefault(f => Path.GetFileName(f) == p[2]);
            return ImagePathSstv(name);
        }

        private static string? ImagePathSstv(string name)
            => DigitalHub.Shared.SstvGallery.FirstOrDefault(x => Path.GetFileName(x.FilePath) == name)?.FilePath;
    }
}
