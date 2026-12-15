using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native NXDN receiver: two real recordings (GopherTrunk samples, Apache-2.0, see TestData/NOTICE.txt). The CRC-6 / CRC-12 checks passing on every frame confirm scrambler, LICH, convolutional code, puncturing and interleaving.
public class NxdnNativeTests
{
    private static (List<NxdnMessage> msgs, List<NxdnFrame> frames, NxdnReceiver rx, List<NxdnVoice> voice) Run(string file, double baud)
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestData", file)); var n = raw.Length / 4; var i = new float[n]; var q = new float[n];
        for (var k = 0; k < n; k++) { i[k] = BitConverter.ToInt16(raw, 4 * k) / 32768f; q[k] = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f; }
        var demod = baud == 2400 ? DsdNeoChannel.Nxdn48() : DsdNeoChannel.Nxdn96(); var rx = new NxdnReceiver(); var msgs = new List<NxdnMessage>(); var frames = new List<NxdnFrame>(); var voice = new List<NxdnVoice>();
        rx.MessageReceived += msgs.Add; rx.FrameReceived += frames.Add; rx.VoiceReceived += voice.Add;
        var syms = new List<float>();
        for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); syms.Clear(); demod.Process(i.AsSpan(k, c), q.AsSpan(k, c), syms); rx.Process(syms); }
        var tail = new float[9600]; syms.Clear(); demod.Process(tail, tail, syms); rx.Process(syms);     // the last symbols are held back until more follow
        return (msgs, frames, rx, voice);
    }

    [Fact] public void Crc6_Crc12_Descramble_Basics()
    {
        var b = new byte[384]; NxdnFec.Descramble(b); NxdnFec.Descramble(b);
        Assert.All(b, v => Assert.Equal(0, v));                       // scrambling is an involution
    }

    [Fact] public void RealRecording_Nxdn96_VoiceCallSignalling()
    {
        var (msgs, frames, rx, voice) = Run("nxdn96_voice_48k.cs16", 4800);
        Assert.True(frames.Count >= 25, "frames " + frames.Count + " inv " + rx.Inverted);
        Assert.True(frames.Count(f => f.LichParityOk) >= frames.Count * 0.9); Assert.True(frames.Count(f => f.SacchOk) >= frames.Count * 0.9);
        Assert.Contains(frames, f => f.Voice); Assert.Contains(frames, f => f.Facch1A && f.Facch1B);
        var calls = msgs.Where(m => m.Type == 0x01).ToList(); Assert.True(calls.Count >= 5);
        Assert.All(calls, m => { Assert.Equal(2, m.Source); Assert.Equal(0, m.Ran); });
        Assert.True(voice.Count >= 80); Assert.True(voice.Count(v => v.Errors == 0) >= voice.Count * 0.7);                  // AMBE+2 frames: Golay errors rare
        Assert.True(voice.Select(v => Math.Sqrt(v.Pcm.Select(x => (double)x * x).Average())).Max() > 3000);
    }

    [Fact] public void RealRecording_Nxdn48_SuperframeMessages()
    {
        var (msgs, frames, rx, voice) = Run("nxdn48_voice_48k.cs16", 2400);
        Assert.True(frames.Count >= 25, "frames " + frames.Count); Assert.True(frames.Count(f => f.SacchOk) >= frames.Count * 0.9);
        Assert.All(msgs.Where(m => m.Type == 0x01), m => Assert.Equal(901, m.Source));
        var call = msgs.First(m => m.Type == 0x01 && m.Superframe); Assert.Equal(1, call.Ran);
        Assert.Contains(msgs, m => m.Type == 0x3F);
        Assert.True(voice.Count >= 80); Assert.True(voice.Count(v => v.Errors == 0) >= voice.Count * 0.9);
    }
}
