using System;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Opt-in diagnostics for every receiver (alpha testers): when the Desktop app turns <see cref="Collect"/> on, the receiver servers
    /// keep a short I/Q snippet of the stream handed to the modules (the SDRplay server also one straight from the hardware), write a
    /// level summary to the app log, and tell the Desktop app when a stream starts or a snippet is ready, so it can upload them
    /// together with the log. Nothing here sends anything.
    /// </summary>
    public static class HubDiag
    {
        /// <summary>Set by the Desktop app only after the user agreed.</summary>
        public static volatile bool Collect;
        /// <summary>Seconds after the start of a stream when the module-side snippet is taken (a test shortens it).</summary>
        public static double SnippetDelaySeconds = 12;
        /// <summary>Raised on a worker thread when a receiver stream has started (argument: receiver label).</summary>
        public static event Action<string>? StreamStarted;
        /// <summary>Raised when a snippet is complete: kind "iq-raw" (SDRplay only, int16 I,Q at the hardware rate) or "iq-out" (uint8 I,Q at the module rate); header text says rates.</summary>
        public static event Action<string, string, byte[]>? SnippetReady;

        internal static void RaiseStarted(string label) { try { StreamStarted?.Invoke(label); } catch { } }
        internal static void RaiseSnippet(string kind, string header, byte[] data) { try { SnippetReady?.Invoke(kind, header, data); } catch { } }
    }
}
