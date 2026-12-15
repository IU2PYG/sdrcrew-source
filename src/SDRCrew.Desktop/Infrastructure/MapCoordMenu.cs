using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace SDRCrew.Desktop.Infrastructure
{
    // Right-click menu shared by the maps: copy the coordinates of the object under the cursor (or of the clicked point when
    // there is no object) as "lat, lon", or open them in Google Maps / Google Earth in the default browser. Only a normal web link is opened:
    // no Google tile or API is used by the program.
    public static class MapCoordMenu
    {
        public static string Format(double lat, double lon) =>
            lat.ToString("0.000000", CultureInfo.InvariantCulture) + ", " + lon.ToString("0.000000", CultureInfo.InvariantCulture);

        public static string GoogleMapsUrl(double lat, double lon) =>
            "https://www.google.com/maps?q=" + lat.ToString("0.000000", CultureInfo.InvariantCulture) + "," + lon.ToString("0.000000", CultureInfo.InvariantCulture);

        // Google Earth (web): searching for the coordinates centres the view on the point and drops a pin there.
        public static string GoogleEarthUrl(double lat, double lon) =>
            "https://earth.google.com/web/search/" + lat.ToString("0.000000", CultureInfo.InvariantCulture) + "," + lon.ToString("0.000000", CultureInfo.InvariantCulture);

        // KML file with one named placemark: opens in Google Earth Pro (if installed) or can be imported in Google Earth on the web.
        public static string KmlFor(double lat, double lon, string? label)
        {
            var name = System.Security.SecurityElement.Escape(string.IsNullOrWhiteSpace(label) ? Format(lat, lon) : label);
            var coord = lon.ToString("0.000000", CultureInfo.InvariantCulture) + "," + lat.ToString("0.000000", CultureInfo.InvariantCulture);
            return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + Environment.NewLine + "<kml xmlns=\"http://www.opengis.net/kml/2.2\"><Placemark><name>" + name + "</name><description>" + Format(lat, lon) +
                   "</description><Point><coordinates>" + coord + ",0</coordinates></Point></Placemark></kml>" + Environment.NewLine;
        }

        private static void OpenKml(double lat, double lon, string? label)
        {
            try
            {
                var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SDRCrew-pins"); System.IO.Directory.CreateDirectory(dir);
                var safe = string.Concat((string.IsNullOrWhiteSpace(label) ? "pin" : label).Split(System.IO.Path.GetInvalidFileNameChars())).Trim();
                if (safe.Length == 0) safe = "pin";
                var path = System.IO.Path.Combine(dir, safe + ".kml");
                System.IO.File.WriteAllText(path, KmlFor(lat, lon, label), new System.Text.UTF8Encoding(false));
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch { /* no program for .kml, or the folder is not writable: nothing to do */ }
        }

        private static void OpenInBrowser(string url)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { /* no browser: nothing to do */ }
        }

        public static void Show(FrameworkElement owner, double lat, double lon, string? label)
        {
            var coords = Format(lat, lon);
            var menu = new ContextMenu { PlacementTarget = owner };
            menu.Items.Add(new MenuItem { Header = (string.IsNullOrWhiteSpace(label) ? "" : label + "  ") + coords, IsEnabled = false });
            var copy = new MenuItem { Header = SDRCrew.Web.Loc.T("Copia le coordinate", "Copy the coordinates") };
            copy.Click += (_, __) => { try { Clipboard.SetText(coords); } catch { /* clipboard busy: nothing to do */ } };
            var open = new MenuItem { Header = SDRCrew.Web.Loc.T("Apri in Google Maps (browser)", "Open in Google Maps (browser)") };
            open.Click += (_, __) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(GoogleMapsUrl(lat, lon)) { UseShellExecute = true }); }
                catch { /* no browser: nothing to do */ }
            };
            var earth = new MenuItem { Header = SDRCrew.Web.Loc.T("Apri in Google Earth (browser)", "Open in Google Earth (browser)") };
            earth.Click += (_, __) => OpenInBrowser(GoogleEarthUrl(lat, lon));
            var kml = new MenuItem { Header = SDRCrew.Web.Loc.T("Pin per Google Earth (file KML)", "Pin for Google Earth (KML file)") };
            kml.Click += (_, __) => OpenKml(lat, lon, label);
            menu.Items.Add(copy);
            menu.Items.Add(open);
            menu.Items.Add(earth);
            menu.Items.Add(kml);
            menu.IsOpen = true;
        }
    }
}
