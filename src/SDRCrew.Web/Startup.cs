using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Web
{
    // Registers the in-process services the desktop application shares (engines and their coordinator). The browser UI
    // and its HTTP/SSE endpoints that used to live here were removed: nothing but SDRCrew.Desktop talks to them now.
    public static class Startup
    {
        public static void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<EventBroadcaster>();
            services.AddSingleton<DeviceEnumerator>();
            services.AddSingleton<DmrUserDirectory>();
            services.AddSingleton<FusionRepeaterDirectory>();
            services.AddSingleton<ShortwaveScheduleTable>();
            services.AddSingleton<ModuleManager>();
        }
    }
}
