using System.Linq;
using System.Reflection;
using SDRCrew.Web;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>Who made SDRCrew and which version is running; shown by the splash screen and the Credits tab.</summary>
    public static class AppInfo
    {
        public sealed record Person(string Callsign, string Name);

        /// <summary>"2.10.2" (empty when unknown, e.g. unusual dev builds).</summary>
        public static string Version { get; } =
            Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false)
                .OfType<AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "";

        public static string AuthorCallsign => "IU2PYG";
        public static string AuthorName => "Juri";
        public static readonly Person[] AlphaTesters = { new("IU4QPG", "Gian Luca"), new("IZ4AFJ", "Paolo") };

        public static string AuthorLabel => Loc.T("Autore", "Author");
        public static string AlphaTesterLabel => Loc.T("Alfa tester", "Alpha tester");

        public static string Thanks => Loc.T(
            "E un grosso ringraziamento a tutti quelli che, invece di disinstallare il programma quando qualcosa non andava, hanno preferito segnalarmelo. ;)",
            "And a big thank you to everyone who, instead of uninstalling the program when something went wrong, chose to report it to me. ;)");
    }
}
