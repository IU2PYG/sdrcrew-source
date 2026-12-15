using SDRCrew.Web.Services.Modes;
using Xunit;

namespace SDRCrew.Web.Tests;

// The sequential tone systems and the FSK utility decoders that replaced multimon-ng: signals built from the published tone tables and framings.
public class ToneFskTests
{
    private const int Fs = 8000;

    private static short[] Tones(double[] hz, double ms, double gapMs = 0, double amp = 8000)
    {
        var l = new List<short>(); double ph = 0;
        foreach (var f in hz)
        {
            var n = (int)(ms * Fs / 1000);
            for (var i = 0; i < n; i++) { ph += 2 * Math.PI * f / Fs; l.Add((short)(amp * Math.Sin(ph))); }
            for (var i = 0; i < (int)(gapMs * Fs / 1000); i++) l.Add(0);
        }
        for (var i = 0; i < Fs; i++) l.Add(0);                                      // silence closes the call
        return l.ToArray();
    }

    private static string Run(IStreamDecoder d, short[] pcm)
    {
        var sb = new System.Text.StringBuilder(); d.Text += s => sb.Append(s);
        for (var i = 0; i < pcm.Length; i += 400) d.Feed(pcm.AsSpan(i, Math.Min(400, pcm.Length - i)));
        return sb.ToString();
    }

    public static IEnumerable<object[]> Systems() => new[]
    {
        new object[] { "zvei1" }, new object[] { "zvei2" }, new object[] { "zvei3" }, new object[] { "dzvei" },
        new object[] { "pzvei" }, new object[] { "ccir" }, new object[] { "eea" }, new object[] { "eia" },
    };

    [Theory] [MemberData(nameof(Systems))]
    public void SequentialTone_FiveDigits(string id)
    {
        var sys = FiveToneSystem.All.First(s => s.Id == id);
        var digits = "13579";
        var pcm = Tones(digits.Select(c => sys.Hz[sys.Labels.IndexOf(c)]).ToArray(), sys.WidthMs, 2);
        var text = Run(new FiveToneDecoder(sys), pcm);
        Assert.Contains(digits, text);
    }

    [Fact] public void SequentialTone_RepeatTone_StandsForTheSameDigit()
    {
        var sys = FiveToneSystem.Zvei1; var seq = "1223E";                                // 1 2 2 3 then the repeat symbol after 3: 1 2 2 3 3
        var pcm = Tones(seq.Select(c => sys.Hz[sys.Labels.IndexOf(c)]).ToArray(), 70, 2);
        Assert.Contains("12233", Run(new FiveToneDecoder(sys), pcm));
    }

    // ---- AFSK modulator ----
    private static short[] Afsk(IEnumerable<int> bits, double baud, double markHz, double spaceHz, double lead = 0.1, double amp = 8000)
    {
        var l = new List<short>(); double ph = 0, t = 0; var spb = Fs / baud;
        for (var i = 0; i < (int)(lead * Fs); i++) l.Add(0);
        foreach (var b in bits)
        {
            var f = b == 1 ? markHz : spaceHz; var n = (int)Math.Round(t + spb) - (int)Math.Round(t); t += spb;
            for (var i = 0; i < n; i++) { ph += 2 * Math.PI * f / Fs; l.Add((short)(amp * Math.Sin(ph))); }
        }
        for (var i = 0; i < Fs / 2; i++) l.Add(0);
        return l.ToArray();
    }

    private static IEnumerable<int> BytesLsbFirst(IEnumerable<byte> bytes) { foreach (var b in bytes) for (var i = 0; i < 8; i++) yield return (b >> i) & 1; }
    private static IEnumerable<int> Uart(IEnumerable<byte> bytes) { foreach (var b in bytes) { yield return 0; for (var i = 0; i < 8; i++) yield return (b >> i) & 1; yield return 1; } }

    [Fact] public void EasSame_Header_ThreeTimes_ShownOnce_AndEnd()
    {
        const string header = "ZCZC-WXR-RWT-012057-012081-012101+0030-2780415-WTSP/TV-";
        var bits = new List<int>();
        for (var rep = 0; rep < 3; rep++)
        {
            bits.AddRange(BytesLsbFirst(Enumerable.Repeat((byte)0xAB, 16)));
            bits.AddRange(BytesLsbFirst(System.Text.Encoding.ASCII.GetBytes(header)));
            for (var i = 0; i < 520; i++) bits.Add(1);                              // about a second of pause
        }
        for (var rep = 0; rep < 3; rep++) { bits.AddRange(BytesLsbFirst(Enumerable.Repeat((byte)0xAB, 16))); bits.AddRange(BytesLsbFirst(System.Text.Encoding.ASCII.GetBytes("NNNN"))); for (var i = 0; i < 520; i++) bits.Add(1); }
        var text = Run(new EasSameDecoder(), Afsk(bits, 520.83, 2083.3, 1562.5));
        Assert.Contains("EAS: " + header, text);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(text, "ZCZC-WXR").Count);
        Assert.Contains("EAS: NNNN", text);
    }

    [Theory] [InlineData(1200.0, 2200.0)] [InlineData(1300.0, 2100.0)]
    public void Clip_Mdmf_NumberAndName_BothToneSets(double mark, double space)
    {
        // multiple data message: date/time 11051527, number 0123456789, name "JOHN SMITH"
        var data = new List<byte> { 0x01, 8 }; data.AddRange(System.Text.Encoding.ASCII.GetBytes("11051527"));
        data.Add(0x02); data.Add(10); data.AddRange(System.Text.Encoding.ASCII.GetBytes("0123456789"));
        data.Add(0x07); data.Add(10); data.AddRange(System.Text.Encoding.ASCII.GetBytes("JOHN SMITH"));
        var msg = new List<byte> { 0x80, (byte)data.Count }; msg.AddRange(data);
        msg.Add((byte)(256 - msg.Sum(b => b) % 256));
        var bytes = new List<byte>(); for (var i = 0; i < 30; i++) bytes.Add(0x55); for (var i = 0; i < 20; i++) bytes.Add(0xFF); bytes.AddRange(msg);
        var text = Run(new ClipDecoder(), Afsk(Uart(bytes), 1200, mark, space));
        Assert.Contains("05/11 15:27", text); Assert.Contains("0123456789", text); Assert.Contains("JOHN SMITH", text);
    }

    [Fact] public void Clip_Sdmf_DateAndNumber()
    {
        var data = System.Text.Encoding.ASCII.GetBytes("110515270123456789");
        var msg = new List<byte> { 0x04, (byte)data.Length }; msg.AddRange(data); msg.Add((byte)(256 - msg.Sum(b => b) % 256));
        var bytes = new List<byte>(); for (var i = 0; i < 30; i++) bytes.Add(0x55); for (var i = 0; i < 20; i++) bytes.Add(0xFF); bytes.AddRange(msg);
        var text = Run(new ClipDecoder(), Afsk(Uart(bytes), 1200, 1200, 2200));
        Assert.Contains("0123456789", text); Assert.Contains("05/11 15:27", text);
    }

    [Fact] public void Clip_WrongChecksum_NothingShown()
    {
        var data = System.Text.Encoding.ASCII.GetBytes("110515270123456789");
        var msg = new List<byte> { 0x04, (byte)data.Length }; msg.AddRange(data); msg.Add((byte)(256 - msg.Sum(b => b) % 256 + 1));
        var bytes = new List<byte>(); for (var i = 0; i < 30; i++) bytes.Add(0x55); for (var i = 0; i < 20; i++) bytes.Add(0xFF); bytes.AddRange(msg);
        Assert.DoesNotContain("0123456789", Run(new ClipDecoder(), Afsk(Uart(bytes), 1200, 1200, 2200)));
    }

    [Fact] public void Ufsk1200_RawBytesAsText()
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes("Hello UFSK world\r\n").Concat(new byte[] { 0x01 }).ToArray();
        var text = Run(new Ufsk1200Decoder(), Afsk(Uart(Enumerable.Repeat((byte)0xFF, 4).Concat(bytes)), 1200, 1200, 2200));
        Assert.Contains("Hello UFSK world", text); Assert.Contains("[0x01]", text);
    }

    [Fact] public void Fms_Telegram_Fields()
    {
        // service 1 (Polizei), state 3, place 0x12, vehicle 1234, status 3, stage 1, direction 1, short info 2
        var info = new List<int>();
        void Nib(int v) { for (var i = 0; i < 4; i++) info.Add((v >> i) & 1); }
        Nib(1); Nib(3); Nib(2); Nib(1); Nib(1); Nib(2); Nib(3); Nib(4); Nib(3); info.Add(1); info.Add(1); info.Add(0); info.Add(1);
        var crc = FmsDecoder.Crc7(info); var bits = new List<int>();
        for (var i = 0; i < 12; i++) bits.Add(1);
        for (var i = 7; i >= 0; i--) bits.Add((0x1A >> i) & 1);
        bits.AddRange(info); for (var i = 6; i >= 0; i--) bits.Add((crc >> i) & 1); bits.Add(1);
        var all = new List<int>(); for (var i = 0; i < 20; i++) all.Add(i & 1); all.AddRange(bits); for (var i = 0; i < 20; i++) all.Add(1);
        var text = Run(new FmsDecoder(), Afsk(all, 1200, 1200, 1800));              // 1 = 1200 Hz, 0 = 1800 Hz
        Assert.Contains("Polizei", text); Assert.Contains("1234", text); Assert.Contains("(CRC ok)", text); Assert.Contains("FZG", text);
    }
}
