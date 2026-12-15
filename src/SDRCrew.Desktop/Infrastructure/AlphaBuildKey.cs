namespace SDRCrew.Desktop.Infrastructure
{
    // Empty in the normal builds. tools/release.ps1 fills it in while it builds an ALPHA installer (the tester key, obfuscated by TesterKeyCodec) and puts it back
    // to empty afterwards, so alpha testers get automatic updates without typing a key. Never commit a filled-in value.
    internal static class AlphaBuildKey
    {
        public const string Encoded = "";
    }
}
