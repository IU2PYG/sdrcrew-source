using System;
using System.Collections.Generic;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// AX.25 over FSK/GFSK/GMSK at any baud rate from receiver audio (FM discriminator output): Gardner symbol clock, then HDLC with CRC-16 behind the G3RUH
    /// descrambler + NRZI and, in parallel, behind NRZI alone. Unlike <see cref="G3ruhDemodulator"/> the clock is recovered by a loop, so it also follows
    /// transmitters whose baud rate is a little off (Aalto-1, TigriSat, UbakuSat, Quetzal-1 in the test set).
    /// </summary>
    public sealed class FskPacketReceiver
    {
        private readonly FskSymbolClock _clock;
        private readonly BpskPacketReceiver.Hdlc _plain = new(false), _scr = new(true);
        public Action<byte[], bool>? OnFrame;
        public int Frames;
        public FskPacketReceiver(double sampleRate, double baud, double cutoffRatio = 0.75, double kp = 0.02, double ki = 0.0002)
        {
            _clock = new FskSymbolClock(sampleRate, baud, cutoffRatio) { Kp = kp, Ki = ki };
            _plain.OnFrame = f => { Frames++; OnFrame?.Invoke(f, false); };
            _scr.OnFrame = f => { Frames++; OnFrame?.Invoke(f, true); };
            _clock.OnSymbol = s => { var b = s > 0; _plain.PushRaw(b); _scr.PushRaw(b); };
        }
        public void Process(ReadOnlySpan<float> audio) => _clock.Push(audio);
    }
}
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Several <see cref="FskPacketReceiver"/> with different filter widths and loop gains side by side, results merged: on a weak or band-limited signal
    /// (Aalto-1, TigriSat) whether a frame passes its CRC depends on small differences in the clock, so a handful of variants recovers frames that one misses.
    /// The same frame found by several variants is reported once.
    /// </summary>
    public sealed class FskPacketEnsemble
    {
        private readonly List<FskPacketReceiver> _rx = new();
        private readonly Dictionary<string, long> _seen = new();
        private readonly double _rate; private long _samples;
        public Action<byte[], bool>? OnFrame;
        public int Frames;
        public FskPacketEnsemble(double sampleRate, double baud)
        {
            _rate = sampleRate;
            foreach (var cut in new[] { 0.5, 0.6, 0.75, 0.9, 1.1 })
                foreach (var (kp, ki) in new[] { (0.02, 0.0002), (0.01, 0.0001), (0.05, 0.001) })
                {
                    var r = new FskPacketReceiver(sampleRate, baud, cut, kp, ki);
                    r.OnFrame = Merge; _rx.Add(r);
                }
        }
        private void Merge(byte[] f, bool scrambled)
        {
            var key = Convert.ToHexString(f);
            if (_seen.TryGetValue(key, out var t) && _samples - t < 3 * _rate) return;
            _seen[key] = _samples; Frames++; OnFrame?.Invoke(f, scrambled);
        }
        public void Process(ReadOnlySpan<float> audio)
        {
            const int chunk = 2048;
            for (var i = 0; i < audio.Length; i += chunk)
            {
                var part = audio.Slice(i, Math.Min(chunk, audio.Length - i)); _samples += part.Length;
                foreach (var r in _rx) r.Process(part);
            }
        }
    }
}
