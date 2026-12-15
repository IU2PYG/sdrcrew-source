using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop
{
    // Desktop shell: starts the SDRCrew services (engines, RTL hub) in-process and shows one native WPF
    // window with a view per module.
    public partial class App : Application
    {
        public static IServiceProvider Services { get; private set; } = null!;

        private IHost? _host;
        private SDRCrew.Desktop.Infrastructure.GcMonitor? _gcMonitor;
        private Mutex? _singleInstance;

        /// <summary>Completes when the splash screen has gone (already complete when there is none).</summary>
        public static Task SplashDone { get; private set; } = Task.CompletedTask;

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // Must run before anything touches %AppData%\SDRCrew (the new folder gets created lazily
            // by the first settings-store access below) - see AppDataMigration for why.
            Infrastructure.AppDataMigration.RunIfNeeded();
            // Keeps what the modules report in memory, for the "Segnala un problema" button.
            AppLog.Install();
            // Must run before any window/view is constructed - see LanguageSettings for why a later
            // change only takes effect on the next restart.
            Infrastructure.LanguageSettings.ApplyAtStartup();
            Infrastructure.ThemeSettings.ApplyAtStartup();
            Infrastructure.PanelState.Install();
            // The RTL-SDR streams over USB with almost no on-chip buffering: a blocking GC pause of a few ms makes
            // the dongle drop samples, which DAB's frame-synchronous decoding cannot tolerate.
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
            _gcMonitor = SDRCrew.Desktop.Infrastructure.GcMonitor.StartIfEnabled();
            Infrastructure.ChildProcessJob.Install();
            // Each dongle is owned by a small helper process (this same exe, --rtl-hub): see RtlHubHost.
            RtlTcpHub.HelperProcessFactory = index =>
            {
                var psi = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, $"--rtl-hub {index}");
                // the "time machine" (Sources tab): the helper keeps the last minutes of the stream on disk
                var tm = SDRCrew.Web.Services.Sources.ExtraSources.Load().TimeMachineMinutes;
                if (tm > 0) psi.Environment["SDRCREW_TIMEMACHINE_MIN"] = tm.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return psi;
            };

            // Two instances would fight over the one dongle (and the SBS/HTTP ports).
            // (dev aid: SDRCREW_MULTI=1 lets a test build run next to the user's own copy, for screenshots without a dongle)
            var isFirst = true;
            if (Environment.GetEnvironmentVariable("SDRCREW_MULTI") != "1") _singleInstance = new Mutex(true, "SDRCrew.Desktop.SingleInstance", out isFirst);
            if (!isFirst)
            {
                AppMessageBox.Show(Res.Strings.MainWindow_AlreadyRunningMessage, "SDRCrew", MessageBoxButton.OK, MessageBoxImage.Information);
                _singleInstance.Dispose();
                _singleInstance = null;
                Shutdown();
                return;
            }

            // each tab's dongle and ppm follow the dongle that is plugged in (before any tab reads its settings)
            SDRCrew.Web.Services.DonglePpmSync.RunAtStartup();
            // SDRplay: when a receiver starts, check its settings against the frequency and ask about the aerial port (see SdrplayAdvisor)
            Views.Sdrplay.SdrplayAdviceWindow.Install();

            Views.Splash.SplashWindow? splash = null;
            try
            {
                // The picker (first run only - see LanguageSettings.HasChosen()) is itself a Window,
                // and WPF auto-assigns the first Window it sees as Application.MainWindow unless told
                // otherwise. With the default ShutdownMode (OnMainWindowClose), the app would exit the
                // instant the picker closes, before MainWindow ever opens. OnExplicitShutdown for this
                // stretch sidesteps that; restored below once the real MainWindow is the one shown.
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                if (!Infrastructure.LanguageSettings.HasChosen())
                {
                    new Views.Settings.LanguagePickerWindow().ShowDialog();
                    Infrastructure.LanguageSettings.ApplyAtStartup(); // picks up whatever was just chosen
                }

                // The splash screen: up while the rest starts (the host and the main window take a moment), at least a few seconds.
                splash = new Views.Splash.SplashWindow();
                splash.Show();
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);   // let it paint before the heavy part blocks the UI thread

                // Plain generic host: it only owns the dependency-injection container (no web server any more).
                _host = Host.CreateDefaultBuilder()
                    .UseContentRoot(AppContext.BaseDirectory)
                    .ConfigureServices(SDRCrew.Web.Startup.ConfigureServices)
                    .Build();
                await _host.StartAsync();
                Services = _host.Services;
                Infrastructure.AdsbDemo.StartIfRequested(Services.GetRequiredService<ModuleManager>());
                Infrastructure.DvDemo.StartIfRequested(Services.GetRequiredService<ModuleManager>());

                var mainWindow = new MainWindow();
                MainWindow = mainWindow;
                ShutdownMode = ShutdownMode.OnMainWindowClose;
                SplashDone = splash.CloseWhenReadyAsync();   // set before Show, so the first questions asked by the main window wait for it
                mainWindow.Show();
            }
            catch (Exception ex)
            {
                splash?.Close();
                AppMessageBox.Show(Res.Strings.MainWindow_StartupErrorMessage + "\n\n" + ex.Message, "SDRCrew", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // Off the UI thread: waiting on the host's async shutdown from here can deadlock.
            try { Infrastructure.AudioRecorder.StopAll(); } catch { }
            try { Services?.GetService<ModuleManager>()?.StopAll(); } catch { }
            var host = _host;
            _host = null;
            try { Task.Run(() => host?.StopAsync(TimeSpan.FromSeconds(3))).Wait(TimeSpan.FromSeconds(5)); }
            catch { /* shutting down anyway */ }
            try { Task.Run(() => RtlTcpHub.Instance.ShutdownAll()).Wait(TimeSpan.FromSeconds(5)); } // closes the dongle cleanly
            catch { }
            try { _singleInstance?.ReleaseMutex(); } catch { }
            _singleInstance?.Dispose();
            base.OnExit(e);
        }
    }
}
