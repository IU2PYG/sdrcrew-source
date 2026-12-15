using System;
using System.Diagnostics.Tracing;

namespace SDRCrew.Desktop.Infrastructure
{
    // Diagnostics only (SDRCREW_RTL_DIAG=1): reports every garbage collection whose stop-the-world pause was long,
    // because a GC pause of a few ms is enough to make the RTL-SDR drop samples and to stall the DAB decoder.
    public sealed class GcMonitor : EventListener
    {
        private DateTime _suspendAt;
        private int _gen;
        private string _reason = "";

        public static GcMonitor? StartIfEnabled() =>
            Environment.GetEnvironmentVariable("SDRCREW_RTL_DIAG") == "1" ? new GcMonitor() : null;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1); // GC keyword
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            switch (e.EventName)
            {
                case "GCSuspendEEBegin_V1":
                    _suspendAt = e.TimeStamp;
                    break;
                case "GCStart_V2":
                    _gen = e.Payload != null && e.PayloadNames != null ? Convert.ToInt32(e.Payload[e.PayloadNames.IndexOf("Depth")]) : -1;
                    _reason = e.Payload != null && e.PayloadNames != null ? Convert.ToString(e.Payload[e.PayloadNames.IndexOf("Reason")]) ?? "" : "";
                    break;
                case "GCRestartEEEnd_V1":
                    var pause = (e.TimeStamp - _suspendAt).TotalMilliseconds;
                    if (pause > 10)
                        Console.WriteLine($"[GC] gen{_gen} reason {_reason}: stop-the-world pause {pause:F0} ms at {DateTime.Now:HH:mm:ss.fff}");
                    break;
            }
        }
    }
}
