namespace SDRCrew.Web.Services.Dab
{
    // DLS/MOT text character sets, ETSI TS 101 756 clause 5.2. Ported from dab-cmdline's
    // charsets.cpp (table courtesy of Przemyslaw Wegrzyn) - the EBU Latin repertoire has several
    // code points with no direct Unicode equivalent, so it needs an explicit 256-entry table
    // rather than a simple offset/algorithmic mapping.
    public static class DabCharset
    {
        public const int EbuLatin = 0x00;
        public const int IsoLatin = 0x04;
        public const int UnicodeUcs2 = 0x06;
        public const int UnicodeUtf8 = 0x0F;

        private static readonly string[] EbuLatinTable =
        {
            "\0", "Ę", "Į", "Ų", "Ă", "Ė", "Ď", "Ș", "Ț", "Ċ", "\n", "", "Ġ", "Ĺ", "Ż", "Ń",
            "ą", "ę", "į", "ų", "ă", "ė", "ď", "ș", "ț", "ċ", "Ň", "Ě", "ġ", "ĺ", "ż", "",
            " ", "!", "\"", "#", "ł", "%", "&", "'", "(", ")", "*", "+", ",", "-", ".", "/",
            "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", ":", ";", "<", "=", ">", "?",
            "@", "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M", "N", "O",
            "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z", "[", "Ů", "]", "Ł", "_",
            "Ą", "a", "b", "c", "d", "e", "f", "g", "h", "i", "j", "k", "l", "m", "n", "o",
            "p", "q", "r", "s", "t", "u", "v", "w", "x", "y", "z", "«", "ů", "»", "Ľ", "Ħ",
            "á", "à", "é", "è", "í", "ì", "ó", "ò", "ú", "ù", "Ñ", "Ç", "Ş", "ß", "¡", "Ÿ",
            "â", "ä", "ê", "ë", "î", "ï", "ô", "ö", "û", "ü", "ñ", "ç", "ş", "ğ", "ı", "ÿ",
            "Ķ", "Ņ", "©", "Ģ", "Ğ", "ě", "ň", "ő", "Ő", "€", "£", "$", "Ā", "Ē", "Ī", "Ū",
            "ķ", "ņ", "Ļ", "ģ", "ļ", "İ", "ń", "ű", "Ű", "¿", "ľ", "°", "ā", "ē", "ī", "ū",
            "Á", "À", "É", "È", "Í", "Ì", "Ó", "Ò", "Ú", "Ù", "Ř", "Č", "Š", "Ž", "Ð", "Ŀ",
            "Â", "Ä", "Ê", "Ë", "Î", "Ï", "Ô", "Ö", "Û", "Ü", "ř", "č", "š", "ž", "đ", "ŀ",
            "Ã", "Å", "Æ", "Œ", "ŷ", "Ý", "Õ", "Ø", "Þ", "Ŋ", "Ŕ", "Ć", "Ś", "Ź", "Ť", "ð",
            "ã", "å", "æ", "œ", "ŵ", "ý", "õ", "ø", "þ", "ŋ", "ŕ", "ć", "ś", "ź", "ť", "ħ",
        };

        public static string ToStringUsingCharset(byte[] buffer, int offset, int length, int charset)
        {
            switch (charset)
            {
                case UnicodeUcs2:
                    // Not the reference's own behaviour (it throws "not implemented") - UCS-2 is
                    // trivial to decode correctly in .NET, so this is a deliberate small
                    // improvement over dab-cmdline rather than a straight port.
                    return System.Text.Encoding.BigEndianUnicode.GetString(buffer, offset, length - (length % 2));

                case EbuLatin:
                    var sb = new System.Text.StringBuilder(length);
                    for (var i = 0; i < length; i++) sb.Append(EbuLatinTable[buffer[offset + i]]);
                    return sb.ToString();

                case UnicodeUtf8:
                    return System.Text.Encoding.UTF8.GetString(buffer, offset, length);

                case IsoLatin:
                default:
                    // Reference does a raw byte->char copy here too (not a real ISO-8859-1
                    // conversion) - matched for fidelity since real broadcasts overwhelmingly use
                    // EbuLatin or Utf8 for this field.
                    var chars = new char[length];
                    for (var i = 0; i < length; i++) chars[i] = (char)buffer[offset + i];
                    return new string(chars);
            }
        }
    }
}
