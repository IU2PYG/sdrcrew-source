using System;

namespace SDRCrew.Desktop.Infrastructure
{
    // Single place to update the "Info" tab's contact/donation links - edit these constants only,
    // GuidaView/InfoView just bind to them. Placeholder values until Juri supplies the real ones.
    //
    // Both a string and a Uri form are exposed for each link: Hyperlink.NavigateUri is Uri-typed, and
    // an {x:Static} binding hands WPF the raw CLR value with no string->Uri TypeConverter pass (that
    // conversion only happens for a literal XAML attribute string, not a MarkupExtension's return
    // value) - assigning a string there throws at parse time. The string constants stay for the
    // link text (Run.Text) and mailto: concatenation.
    public static class ContactInfo
    {
        public const string Email = "IU2PYG@outlook.com";
        public const string EmailMailto = "mailto:" + Email;
        public const string WebsiteUrl = "https://www.sdrcrew.com";
        public const string QrzUrl = "https://www.qrz.com/db/IU2PYG";
        public const string BloggerUrl = "https://iu2pyg.blogspot.com/";
        public const string KofiUrl = "https://ko-fi.com/iu2pyg";
        public const string PaypalUrl = "https://paypal.me/IU2PYG";
        public const string FacebookUrl = "https://www.facebook.com/SDRCrew";
        public const string YoutubeUrl = "https://www.youtube.com/channel/UCSAHgglGB3cc0H3-CYPdwkQ";
        public const string BuyMeACoffeeUrl = "https://buymeacoffee.com/iu2pyg";

        // Public copy of the source of each release (GPLv3); refreshed by tools/publish-source.ps1 from release.ps1.
        public const string SourceUrl = "https://github.com/IU2PYG/sdrcrew-source";
        public static readonly Uri SourceUri = new(SourceUrl);

        public static readonly Uri EmailMailtoUri = new(EmailMailto);
        public static readonly Uri QrzUri = new(QrzUrl);
        public static readonly Uri BloggerUri = new(BloggerUrl);
        public static readonly Uri KofiUri = new(KofiUrl);
        public static readonly Uri PaypalUri = new(PaypalUrl);
        public static readonly Uri YoutubeUri = new(YoutubeUrl);
        public static readonly Uri BuyMeACoffeeUri = new(BuyMeACoffeeUrl);
    }
}
