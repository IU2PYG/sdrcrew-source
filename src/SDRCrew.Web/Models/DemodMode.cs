namespace SDRCrew.Web.Models
{
    // What rtl_fm actually offers (verified against the bundled PothosSDR build's --help):
    // fm/nbfm, wbfm, am, usb, lsb - no CW, no synchronous AM. Cw is implemented as USB with a
    // fixed pitch-offset tuning trick (see AudioEngine); AmSync has no real implementation and
    // is only listed so the UI can show/disable the button from the reference screenshot.
    //
    // Nfm/Wfm are explicit, user-selected modes (not auto-picked from the tuned frequency like
    // an earlier version did) - narrowband (2m/70cm ham, PMR, airband-adjacent) vs wideband
    // (87.5-108MHz broadcast, 75kHz deviation, RDS-capable).
    public enum DemodMode
    {
        Cw,
        Lsb,
        Usb,
        Am,
        Nfm,
        Wfm,
        AmSync,
        Fsk,   // like CW (narrow filter beaten to an audio tone) with a wide shift of the passband, for RTTY / FSK
    }
}
