using System;

namespace SDRCrew.Web.Services.Satellite.Iss
{
    /// <summary>How a piece of information of the ISS tab was obtained; every value shows it, so nothing static can pass for live data.</summary>
    public enum IssStatus { Live, Updated, Cached, Unavailable, Unverified }

    /// <summary>A value with where it comes from, when it was obtained and how far it can be trusted.</summary>
    public sealed record IssData<T>(T? Value, string Source, DateTime? AtUtc, string Reliability, IssStatus Status)
    {
        public bool HasValue => Value != null && Status != IssStatus.Unavailable;
        public static IssData<T> None(string source, string reason) => new(default, source, null, reason, IssStatus.Unavailable);
        public static IssData<T> Unchecked(string source, string reason) => new(default, source, null, reason, IssStatus.Unverified);

        public string StatusText => Status switch
        {
            IssStatus.Live => Loc.T("In tempo reale", "Live"),
            IssStatus.Updated => Loc.T("Aggiornato", "Updated"),
            IssStatus.Cached => Loc.T("Ultimo aggiornamento (copia salvata)", "Last update (saved copy)"),
            IssStatus.Unverified => Loc.T("Non verificato", "Unverified"),
            _ => Loc.T("Dato non disponibile", "Data not available"),
        };
    }
}
