namespace SDRCrew.Web.Services.Aac
{
    internal static class AacConst
    {
        public const int MAX_ELEMENTS = 16, BYTE_MASK = 0xFF, WINDOW_LEN_LONG = 1024, WINDOW_LEN_SHORT = 128, WINDOW_SMALL_LEN_LONG = 960, WINDOW_SMALL_LEN_SHORT = 120;
        public const int ELEMENT_SCE = 0, ELEMENT_CPE = 1, ELEMENT_CCE = 2, ELEMENT_LFE = 3, ELEMENT_DSE = 4, ELEMENT_PCE = 5, ELEMENT_FIL = 6, ELEMENT_END = 7;
        public const int MAX_WINDOW_COUNT = 8, MAX_WINDOW_GROUP_COUNT = 8;
        public const float SQRT2 = 1.414213562f;
    }
}
