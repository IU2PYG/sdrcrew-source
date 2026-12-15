using System;
using Velopack;

namespace SDRCrew.Desktop
{
    // Own entry point (instead of the one WPF generates from App.xaml) so the same exe can also run as the small
    // headless helper that owns a dongle: "SDRCrew.exe --rtl-hub <index>" - see RtlHubHost for why.
    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            // Required by Velopack (see UpdateService) as the very first line of Main, before anything else runs:
            // the installer briefly relaunches the app with hidden arguments after install/update/uninstall so it can
            // run first-run/cleanup hooks, and this both recognises that case (then exits) and is a silent no-op on
            // every ordinary launch - including the --rtl-hub helper below, which VelopackApp.Build() ignores.
            VelopackApp.Build().Run();

            var i = Array.IndexOf(args, "--rtl-hub");
            if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var deviceIndex))
                return SDRCrew.Web.Services.RtlHubHost.Run(deviceIndex);

            // WPF software rendering by default: on the development machine (HP ZBook 17 G5, Intel UHD 630 + Quadro P2000)
            // hardware-rendered WPF windows stay blank white - any WPF window, whichever GPU or driver - while the visual
            // tree is fine. SDRCREW_HARDWARE=1 restores the normal hardware pipeline.
            // (the user can choose the hardware pipeline in the settings; holding Shift at start-up forces the safe software mode)
            if (Environment.GetEnvironmentVariable("SDRCREW_HARDWARE") != "1" && !SDRCrew.Desktop.Infrastructure.RenderModeSettings.UseHardwareNow())
                System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            // fewer long blocking collections: the audio and the decoders must not stall for a garbage collection
            try { System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency; } catch { /* keeps the default */ }

            var app = new App();
            app.InitializeComponent();
            return app.Run();
        }
    }
}
