using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Neural noise suppression for voice (RNNoise by Xiph.Org / Jean-Marc Valin, BSD licence), used through rnnoise.dll.
    /// RNNoise works on 48 kHz audio in 480-sample frames; the narrow demodulators run at 8 kHz, so the audio goes up by 6,
    /// is cleaned and comes down by 6 again. Delay: one frame (10 ms) plus the two resampling filters, about 14 ms.
    /// </summary>
    public sealed unsafe class NeuralDenoiser : IDisposable
    {
        private const int Frame = 480, Factor = 6, Taps = 48;   // FIR taps at 48 kHz: 8 per polyphase branch
        private static readonly double[] Lp = DesignLowPass();

        private delegate IntPtr CreateFn(IntPtr model);
        private delegate void DestroyFn(IntPtr st);
        private delegate float ProcessFn(IntPtr st, float* output, float* input);
        private static IntPtr _lib;
        private static CreateFn? _create; private static DestroyFn? _destroy; private static ProcessFn? _process;
        private static bool _tried;

        public static string Folder => Path.Combine(AppContext.BaseDirectory, "rnnoise");

        /// <summary>True when rnnoise.dll is present and loads.</summary>
        public static bool IsAvailable
        {
            get
            {
                if (_tried) return _process != null;
                _tried = true;
                try
                {
                    var dll = Path.Combine(Folder, "rnnoise.dll");
                    if (!File.Exists(dll)) return false;
                    _lib = NativeLibrary.Load(dll);
                    _create = Marshal.GetDelegateForFunctionPointer<CreateFn>(NativeLibrary.GetExport(_lib, "rnnoise_create"));
                    _destroy = Marshal.GetDelegateForFunctionPointer<DestroyFn>(NativeLibrary.GetExport(_lib, "rnnoise_destroy"));
                    _process = Marshal.GetDelegateForFunctionPointer<ProcessFn>(NativeLibrary.GetExport(_lib, "rnnoise_process_frame"));
                }
                catch { _create = null; _destroy = null; _process = null; }
                return _process != null;
            }
        }

        private IntPtr _st;
        private readonly float[] _in = new float[Frame], _out = new float[Frame];
        private int _inCount;
        private readonly double[] _up = new double[Taps];      // recent 8 kHz samples for the interpolator
        private int _upPos;
        private readonly double[] _down = new double[Taps];    // recent 48 kHz samples for the decimator
        private int _downPos, _downPhase;
        private readonly float[] _queue = new float[Frame / Factor * 4];
        private int _qHead, _qCount;

        public NeuralDenoiser()
        {
            if (!IsAvailable) throw new InvalidOperationException("rnnoise.dll not available");
            _st = _create!(IntPtr.Zero);
            if (_st == IntPtr.Zero) throw new InvalidOperationException("rnnoise_create failed");
        }

        /// <summary>One 8 kHz sample in (-1..1), one cleaned sample out (silence while the first frame fills).</summary>
        public double Process(double x)
        {
            // interpolate: 6 outputs per input, polyphase FIR (zero-stuffed input, gain = Factor)
            _up[_upPos] = x; _upPos = (_upPos + 1) % Taps;
            for (var p = 0; p < Factor; p++)
            {
                var acc = 0.0;
                for (int k = p, j = 0; k < Taps; k += Factor, j++)
                    acc += Lp[k] * _up[(_upPos - 1 - j + Taps * 2) % Taps];
                _in[_inCount++] = (float)(acc * Factor * 32767.0);
            }
            if (_inCount == Frame)
            {
                fixed (float* o = _out) fixed (float* i = _in) _process!(_st, o, i);
                _inCount = 0;
                // decimate: low-pass then keep every 6th sample
                for (var n = 0; n < Frame; n++)
                {
                    _down[_downPos] = _out[n] / 32767.0; _downPos = (_downPos + 1) % Taps;
                    if (++_downPhase < Factor) continue;
                    _downPhase = 0;
                    var acc = 0.0;
                    for (var k = 0; k < Taps; k++) acc += Lp[k] * _down[(_downPos - 1 - k + Taps * 2) % Taps];
                    if (_qCount < _queue.Length) { _queue[(_qHead + _qCount) % _queue.Length] = (float)acc; _qCount++; }
                }
            }
            if (_qCount == 0) return 0;
            var y = _queue[_qHead]; _qHead = (_qHead + 1) % _queue.Length; _qCount--;
            return y;
        }

        public void Reset()
        {
            Array.Clear(_up); Array.Clear(_down); _inCount = 0; _qHead = _qCount = 0; _downPhase = 0;
            if (_st != IntPtr.Zero) { _destroy!(_st); _st = _create!(IntPtr.Zero); }
        }

        public void Dispose()
        {
            if (_st != IntPtr.Zero) { _destroy!(_st); _st = IntPtr.Zero; }
        }

        // windowed-sinc low-pass at 3.6 kHz of the 48 kHz rate (a little under the 4 kHz Nyquist of the 8 kHz audio), unity gain at DC
        private static double[] DesignLowPass()
        {
            var h = new double[Taps]; var sum = 0.0; var fc = 3_600.0 / 48_000.0; var m = (Taps - 1) / 2.0;
            for (var n = 0; n < Taps; n++)
            {
                var t = n - m;
                var s = Math.Abs(t) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * t) / (Math.PI * t);
                var w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * n / (Taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * n / (Taps - 1));
                h[n] = s * w; sum += h[n];
            }
            for (var n = 0; n < Taps; n++) h[n] /= sum;
            return h;
        }
    }
}
