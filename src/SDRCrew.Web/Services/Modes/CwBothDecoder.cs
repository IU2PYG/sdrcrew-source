using System;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>A decoder with a second text stream, shown next to the first one (used to compare two decoders on the same audio).</summary>
    public interface IDualTextDecoder
    {
        event Action<string>? SecondText;
    }

    /// <summary>
    /// Runs the classic Morse decoder and the neural one on the same audio: <see cref="IStreamDecoder.Text"/> carries the classic
    /// text, <see cref="IDualTextDecoder.SecondText"/> the neural one, so they can be read side by side.
    /// </summary>
    public sealed class CwBothDecoder : IStreamDecoder, IDualTextDecoder
    {
        private readonly CwDecoder _classic = new();
        private readonly CwNeuralDecoder _neural = new();
        private string _infoClassic = "", _infoNeural = "";

        public event Action<string>? Text;
        public event Action<string>? SecondText;
        public event Action<string>? Info;

        public CwBothDecoder()
        {
            _classic.Text += t => Text?.Invoke(t);
            _neural.Text += t => SecondText?.Invoke(t);
            _classic.Info += i => { _infoClassic = i; PublishInfo(); };
            _neural.Info += i => { _infoNeural = i; PublishInfo(); };
        }

        private void PublishInfo() => Info?.Invoke(Loc.T("Classico: ", "Classic: ") + _infoClassic + "   ·   " + Loc.T("Neurale: ", "Neural: ") + _infoNeural);

        public void Feed(ReadOnlySpan<short> pcm8k)
        {
            _classic.Feed(pcm8k);
            _neural.Feed(pcm8k);
        }

        public void Dispose() { _classic.Dispose(); _neural.Dispose(); }
    }
}
