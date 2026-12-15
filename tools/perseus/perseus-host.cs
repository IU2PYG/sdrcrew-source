// perseus-host: serves a receiver that comes with an ExtIO plug-in (the Perseus: ExtIO_Perseus.dll) to SDRCrew with the rtl_tcp protocol.
//
// Why a separate program: ExtIO plug-ins are 32-bit DLLs (they load the vendor's 32-bit USB driver), SDRCrew is 64-bit and a 64-bit process cannot
// load a 32-bit DLL. This program is built for x86 with the C# compiler that is part of Windows itself (.NET Framework 4, nothing to install) and
// is started by SDRCrew's hub exactly like the helper of an RTL-SDR: it prints "READY <port>" once the plug-in has opened the receiver, or
// "ERROR <text>", and ends when it reads "quit" on its standard input. "gui" on the standard input shows the plug-in's own settings window.
//
// It speaks rtl_tcp: the client sets the centre frequency (-> SetHWLO) and the sample rate it wants; the stream of the receiver (whatever rate and
// bit depth the plug-in delivers: 16, 24, 32 bit or float) is moved to the wanted centre if the receiver could not tune exactly there, resampled to the
// wanted rate and sent as 8-bit unsigned IQ with a slow digital gain, like the SoapySDR receivers.
//
// Usage:  perseus-host.exe <path of ExtIO_Perseus.dll> [--test] [--swap-iq]
//   --swap-iq : exchange I and Q (mirrors the spectrum) for a plug-in that delivers them the other way round
//   --test  : no server; says what the plug-in answers and measures the stream for 8 seconds (for whoever has the receiver: send the output).
//
// Written without a Perseus at hand (the plug-in's calls follow the public ExtIO specification): tested with a stand-in plug-in.
// Written in C# 5 on purpose: the compiler in Windows is the old one.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PerseusHost
{
    static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)] public static extern IntPtr LoadLibrary(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] public static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)] public static extern bool SetDllDirectory(string path);
        public delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Auto)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate bool InitHWDel(IntPtr name, IntPtr model, ref int type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate bool OpenHWDel();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void VoidDel();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int StartHWDel(int freq);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetHWLODel(int freq);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetHWLODel();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetHWSRDel();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void ExtCallback(int cnt, int status, float iqOffs, IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void SetCallbackDel(ExtCallback cb);

    /// <summary>The plug-in, called only from the UI thread (the plug-ins create windows and expect one thread).</summary>
    sealed class ExtIo
    {
        public InitHWDel InitHW; public OpenHWDel OpenHW; public VoidDel CloseHW; public StartHWDel StartHW; public VoidDel StopHW;
        public SetHWLODel SetHWLO; public GetHWLODel GetHWLO; public GetHWSRDel GetHWSR; public SetCallbackDel SetCallback; public VoidDel ShowGUI;
        public int HwType;
        public string Name = "", Model = "";

        static T Get<T>(IntPtr m, string name, bool required) where T : class
        {
            IntPtr p = Native.GetProcAddress(m, name);
            if (p == IntPtr.Zero) p = Native.GetProcAddress(m, "_" + name + "@0");
            if (p == IntPtr.Zero)
            {
                if (required) throw new Exception("the plug-in does not export " + name);
                return null;
            }
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        public static ExtIo Load(string path)
        {
            Native.SetDllDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));          // the plug-in's own driver DLLs next to it
            IntPtr m = Native.LoadLibrary(path);
            if (m == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                string why = err == 193 ? "the file is not a " + (IntPtr.Size == 8 ? "64" : "32") + "-bit DLL: pick the 32-bit ExtIO_Perseus.dll (the one SDR# or HDSDR use)"
                    : err == 126 ? "a DLL that the plug-in needs is missing: install the Microtelecom Perseus driver (perseususb.dll)"
                    : "Windows error " + err;
                throw new Exception("cannot load " + path + ": " + why);
            }
            ExtIo e = new ExtIo();
            e.InitHW = Get<InitHWDel>(m, "InitHW", true);
            e.OpenHW = Get<OpenHWDel>(m, "OpenHW", true);
            e.CloseHW = Get<VoidDel>(m, "CloseHW", false);
            e.StartHW = Get<StartHWDel>(m, "StartHW", true);
            e.StopHW = Get<VoidDel>(m, "StopHW", true);
            e.SetHWLO = Get<SetHWLODel>(m, "SetHWLO", true);
            e.GetHWLO = Get<GetHWLODel>(m, "GetHWLO", true);
            e.GetHWSR = Get<GetHWSRDel>(m, "GetHWSR", true);
            e.SetCallback = Get<SetCallbackDel>(m, "SetCallback", true);
            e.ShowGUI = Get<VoidDel>(m, "ShowGUI", false);
            return e;
        }
    }

    sealed class IqResampler
    {
        const int Phases = 512;
        readonly double step; readonly int taps; readonly float[] table;
        float[] work; int workCount; double pos;
        public IqResampler(double inRate, double outRate)
        {
            step = inRate / outRate;
            double wide = Math.Max(1.0, step);
            taps = Math.Min(160, ((int)Math.Ceiling(8 * wide) + 1) & ~1);
            if (taps < 16) taps = 16;
            double fc = 0.46 * Math.Min(1.0, 1.0 / step);
            table = new float[(Phases + 1) * taps];
            for (int p = 0; p <= Phases; p++)
            {
                double frac = p / (double)Phases; double sum = 0; double[] row = new double[taps];
                for (int j = 0; j < taps; j++)
                {
                    double x = (j - taps / 2 + 1) - frac; double arg = 2 * fc * x;
                    double sinc = Math.Abs(arg) < 1e-9 ? 1.0 : Math.Sin(Math.PI * arg) / (Math.PI * arg);
                    double w = x / (taps / 2.0);
                    double win = Math.Abs(w) >= 1 ? 0 : 0.42 + 0.5 * Math.Cos(Math.PI * w) + 0.08 * Math.Cos(2 * Math.PI * w);
                    row[j] = sinc * win; sum += row[j];
                }
                for (int j = 0; j < taps; j++) table[p * taps + j] = (float)(row[j] / sum);
            }
            work = new float[2 * (taps + 4096)]; workCount = taps; pos = taps / 2;
        }
        public int MaxOutput(int n) { return (int)(n / step) + 4; }
        public int Process(float[] input, int count, float[] output)
        {
            int need = 2 * (workCount + count);
            if (work.Length < need) Array.Resize(ref work, Math.Max(need, work.Length * 2));
            Buffer.BlockCopy(input, 0, work, 2 * workCount * sizeof(float), 2 * count * sizeof(float));
            workCount += count;
            int produced = 0; int half = taps / 2 - 1;
            while (true)
            {
                int i0 = (int)Math.Floor(pos); int ph = (int)Math.Round((pos - i0) * Phases);
                if (ph == Phases) { ph = 0; i0++; }
                int first = i0 - half;
                if (first + taps > workCount) break;
                float re = 0, im = 0; int t = ph * taps; int w = 2 * first;
                for (int j = 0; j < taps; j++, w += 2) { float c = table[t + j]; re += c * work[w]; im += c * work[w + 1]; }
                output[2 * produced] = re; output[2 * produced + 1] = im; produced++; pos += step;
            }
            int keep = (int)Math.Floor(pos) - half;
            if (keep > 0) { Buffer.BlockCopy(work, 2 * keep * sizeof(float), work, 0, 2 * (workCount - keep) * sizeof(float)); workCount -= keep; pos -= keep; }
            return produced;
        }
    }

    sealed class HostForm : Form
    {
        public HostForm() { ShowInTaskbar = false; WindowState = FormWindowState.Minimized; FormBorderStyle = FormBorderStyle.None; Opacity = 0; Size = new System.Drawing.Size(1, 1); }
        protected override void SetVisibleCore(bool value) { base.SetVisibleCore(false); }
    }

    static class Program
    {
        static HostForm form; static ExtIo ext; static ExtCallback keepAlive;
        static readonly BlockingCollection<float[]> blocks = new BlockingCollection<float[]>(new ConcurrentQueue<float[]>(), 200);
        static volatile bool test; static volatile bool swapIq; static long testBlocks, testSamples; static double testSumSq; static float testPeak; static readonly object testLock = new object();
        static volatile int deviceRate = 2000000; static volatile bool rateChanged;
        static long wantedCenter = 7000000; static double wantedRate = 1152000; static volatile bool streaming;
        static readonly object cmdLock = new object();
        static StreamWriter log;

        static volatile string stage = "start";
        static readonly string logPath = Path.Combine(Path.GetTempPath(), "perseus-host.log");
        static void Log(string s)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + s;
            Console.Error.WriteLine(line);
            try { lock (cmdLock) { File.AppendAllText(logPath, line + Environment.NewLine); } } catch { }      // the file survives a kill: it says how far the plug-in got
        }
        static void Out(string line) { Console.Out.WriteLine(line); Console.Out.Flush(); }

        static T Ui<T>(Func<T> f)
        {
            if (!form.InvokeRequired) return f();
            return (T)form.Invoke(f);
        }
        static void Ui(Action a) { if (!form.InvokeRequired) a(); else form.Invoke(a); }

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length < 1) { Out("ERROR usage: perseus-host <ExtIO_Perseus.dll> [--test]"); return 2; }
            string dll = args[0]; test = Array.IndexOf(args, "--test") > 0; swapIq = Array.IndexOf(args, "--swap-iq") > 0;
            Application.EnableVisualStyles();
            form = new HostForm(); IntPtr h = form.Handle;
            int code = 0; Exception startError = null;
            Thread worker = new Thread(delegate ()
            {
                try { code = Run(dll); }
                catch (Exception ex) { startError = ex; Out("ERROR " + ex.Message); code = 1; }
                finally { Ui(delegate { Application.ExitThread(); }); }
            });
            worker.IsBackground = true; worker.Start();
            Application.Run();
            return startError != null ? 1 : code;
        }

        static volatile bool initDone;

        // the texts of the visible dialog boxes of this process (a plug-in's message box)
        static string DialogText()
        {
            StringBuilder all = new StringBuilder();
            uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            Native.EnumWindows(delegate (IntPtr h, IntPtr l)
            {
                uint pid; Native.GetWindowThreadProcessId(h, out pid);
                if (pid != me || !Native.IsWindowVisible(h)) return true;
                StringBuilder cls = new StringBuilder(64); Native.GetClassName(h, cls, 64);
                if (cls.ToString() != "#32770") return true;
                Native.EnumChildWindows(h, delegate (IntPtr c, IntPtr l2)
                {
                    StringBuilder cc = new StringBuilder(64); Native.GetClassName(c, cc, 64);
                    StringBuilder t = new StringBuilder(512); Native.GetWindowText(c, t, 512);
                    if (cc.ToString() == "Static" && t.Length > 0) { if (all.Length > 0) all.Append(" / "); all.Append(t.ToString()); }
                    return true;
                }, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
            return all.ToString();
        }

        // every visible window of this process (title and class): a plug-in window that waits for a click, or one that is not a plain dialog
        static string WindowList()
        {
            StringBuilder all = new StringBuilder();
            uint me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            Native.EnumWindows(delegate (IntPtr h, IntPtr l)
            {
                uint pid; Native.GetWindowThreadProcessId(h, out pid);
                if (pid != me || !Native.IsWindowVisible(h)) return true;
                StringBuilder cls = new StringBuilder(64); Native.GetClassName(h, cls, 64);
                StringBuilder t = new StringBuilder(256); Native.GetWindowText(h, t, 256);
                if (all.Length > 0) all.Append("; ");
                all.Append("'" + t + "' [" + cls + "]");
                return true;
            }, IntPtr.Zero);
            return all.ToString();
        }

        static int Run(string dll)
        {
            Log("perseus-host " + (IntPtr.Size == 8 ? "64-bit" : "32-bit") + ", plug-in: " + dll);
            if (!File.Exists(dll)) throw new Exception("the plug-in file does not exist: " + dll);
            ext = ExtIo.Load(dll);
            // the plug-in loads the vendor's driver DLL when it starts; without it, it shows a message box and waits for a click that nobody sees
            if (Native.LoadLibrary("perseususb.dll") == IntPtr.Zero)
                throw new Exception("perseususb.dll not found: install the Microtelecom Perseus driver, or copy perseususb.dll (and the .sbs files) next to " + Path.GetFileName(dll));
            // any other window of the plug-in that waits for a click: say what it says instead of hanging
            Thread watchdog = new Thread(delegate ()
            {
                Thread.Sleep(20000);
                if (initDone) return;
                string text = DialogText(); string wins = WindowList();
                Log("watchdog: stuck in '" + stage + "'; windows: " + wins);
                Out("ERROR the plug-in does not answer (stuck in " + stage + ")" + (text.Length > 0 ? ": it shows a window saying \"" + text + "\"" : wins.Length > 0 ? ": windows open: " + wins : "; no window is open, so it is waiting for the receiver") + " - details in " + logPath);
                Environment.Exit(1);
            });
            watchdog.IsBackground = true; watchdog.Start();
            // the plug-in's own calls, all on the UI thread
            Ui(delegate
            {
                IntPtr name = Marshal.AllocHGlobal(256), model = Marshal.AllocHGlobal(256);
                Marshal.WriteByte(name, 0); Marshal.WriteByte(model, 0);
                int type = 0;
                stage = "InitHW"; Log("calling InitHW");
                bool ok = ext.InitHW(name, model, ref type);
                ext.Name = Marshal.PtrToStringAnsi(name); ext.Model = Marshal.PtrToStringAnsi(model); ext.HwType = type;
                Log("InitHW -> " + ok + ", name '" + ext.Name + "', model '" + ext.Model + "', sample type " + type + " (3 = 16 bit, 4 = 24 bit, 5 = 32 bit, 6 = float)");
                if (!ok) throw new Exception("InitHW says the receiver is not there (is it plugged in, and is the Microtelecom driver installed?)");
                if (type < 3 || type > 6) throw new Exception("the plug-in delivers sample type " + type + ", which this program does not know (3 to 6 are supported)");
                stage = "OpenHW"; Log("calling OpenHW");
                ok = ext.OpenHW();
                Log("OpenHW -> " + ok);
                if (!ok) throw new Exception("OpenHW failed: the receiver could not be opened (another program, SDR# or HDSDR, may be using it)");
                keepAlive = new ExtCallback(OnData);
                stage = "SetCallback";
                ext.SetCallback(keepAlive);
                initDone = true; stage = "ready";
            });
            if (test) return RunTest();
            TcpListener listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(2);
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Out("READY " + port);
            Thread stdin = new Thread(delegate ()
            {
                string line;
                while ((line = Console.In.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line == "quit") break;
                    if (line == "gui") ThreadPool.QueueUserWorkItem(delegate { try { Ui(delegate { if (ext.ShowGUI != null) ext.ShowGUI(); else Log("the plug-in has no settings window"); }); } catch (Exception ex) { Log("ShowGUI: " + ex.Message); } });
                }
                try { listener.Stop(); } catch { }
                try { Ui(delegate { try { ext.StopHW(); } catch { } try { if (ext.CloseHW != null) ext.CloseHW(); } catch { } }); } catch { }
                Environment.Exit(0);
            });
            stdin.IsBackground = true; stdin.Start();
            while (true)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); } catch { break; }
                try { Serve(client); } catch (Exception ex) { Log("client: " + ex.Message); }
                finally { try { client.Close(); } catch { } }
            }
            return 0;
        }

        // ------------------------------------------------------------------ the plug-in's data
        static void OnData(int cnt, int status, float iqOffs, IntPtr data)
        {
            if (status != 0 || cnt <= 0)
            {
                if (status == 100) rateChanged = true;                       // the plug-in changed its sample rate
                return;
            }
            float[] f = new float[2 * cnt];
            switch (ext.HwType)
            {
                case 3: { short[] s = new short[2 * cnt]; Marshal.Copy(data, s, 0, 2 * cnt); for (int i = 0; i < 2 * cnt; i++) f[i] = s[i] / 32768f; break; }
                case 4:
                    {
                        byte[] b = new byte[6 * cnt]; Marshal.Copy(data, b, 0, 6 * cnt);
                        for (int i = 0; i < 2 * cnt; i++) { int v = (b[3 * i] << 8) | (b[3 * i + 1] << 16) | (b[3 * i + 2] << 24); f[i] = (v >> 8) / 8388608f; }
                        break;
                    }
                case 5: { int[] s = new int[2 * cnt]; Marshal.Copy(data, s, 0, 2 * cnt); for (int i = 0; i < 2 * cnt; i++) f[i] = s[i] / 2147483648f; break; }
                default: Marshal.Copy(data, f, 0, 2 * cnt); break;
            }
            if (swapIq) { for (int i = 0; i < cnt; i++) { float tmp = f[2 * i]; f[2 * i] = f[2 * i + 1]; f[2 * i + 1] = tmp; } }
            if (test)
            {
                lock (testLock)
                {
                    testBlocks++; testSamples += cnt;
                    for (int i = 0; i < 2 * cnt; i++) { testSumSq += f[i] * f[i]; float a = Math.Abs(f[i]); if (a > testPeak) testPeak = a; }
                }
                return;
            }
            if (!streaming) return;
            if (!blocks.TryAdd(f)) { float[] dump; blocks.TryTake(out dump); blocks.TryAdd(f); }      // too slow: drop the oldest
        }

        static int RunTest()
        {
            int sr = Ui<int>(delegate { return ext.GetHWSR(); });
            Log("GetHWSR -> " + sr + " samples/s; GetHWLO -> " + Ui<int>(delegate { return ext.GetHWLO(); }) + " Hz");
            foreach (int f in new int[] { 7050000, 14200000, 100000 })
            {
                int rc = Ui<int>(delegate { return ext.SetHWLO(f); });
                Log("SetHWLO(" + f + ") -> " + rc + ", GetHWLO -> " + Ui<int>(delegate { return ext.GetHWLO(); }));
            }
            Ui(delegate { ext.SetHWLO(7050000); });
            int started = Ui<int>(delegate { return ext.StartHW(7050000); });
            Log("StartHW(7050000) -> " + started);
            Thread.Sleep(8000);
            long b, n; double ss; float pk;
            lock (testLock) { b = testBlocks; n = testSamples; ss = testSumSq; pk = testPeak; }
            Ui(delegate { ext.StopHW(); });
            Log("in 8 seconds: " + b + " blocks, " + n + " samples (" + (n / 8.0 / 1e6).ToString("0.000", CultureInfo.InvariantCulture) + " MS/s), rms " + Math.Sqrt(ss / Math.Max(1, 2 * n)).ToString("0.0000", CultureInfo.InvariantCulture) + " of full scale, peak " + pk.ToString("0.0000", CultureInfo.InvariantCulture));
            Log("sample rate now: " + Ui<int>(delegate { return ext.GetHWSR(); }));
            Log(b > 0 ? "TEST OK: the plug-in delivers data" : "TEST FAILED: the plug-in delivered no data");
            Ui(delegate { try { if (ext.CloseHW != null) ext.CloseHW(); } catch { } });
            return b > 0 ? 0 : 3;
        }

        // ------------------------------------------------------------------ one rtl_tcp client
        static void Serve(TcpClient client)
        {
            client.NoDelay = true;
            NetworkStream ns = client.GetStream();
            byte[] header = new byte[12]; header[0] = (byte)'R'; header[1] = (byte)'T'; header[2] = (byte)'L'; header[3] = (byte)'0'; header[7] = 5; header[11] = 29;
            ns.Write(header, 0, 12);
            lock (cmdLock) { wantedRate = 1152000; wantedCenter = 7000000; }
            double lo = 0; string loError = null;
            int started = Ui<int>(delegate { int rc = ext.SetHWLO((int)wantedCenter); return ext.StartHW((int)wantedCenter); });
            Log("client connected; StartHW -> " + started);
            deviceRate = Ui<int>(delegate { return ext.GetHWSR(); });
            while (blocks.Count > 0) { float[] d; blocks.TryTake(out d); }
            streaming = true; rateChanged = false;
            bool alive = true;
            Thread writer = new Thread(delegate () { try { StreamLoop(ns, delegate { return alive; }); } catch (Exception ex) { Log("stream: " + ex.Message); } alive = false; try { client.Close(); } catch { } });
            writer.IsBackground = true; writer.Start();
            byte[] cmd = new byte[5];
            try
            {
                while (alive)
                {
                    int got = 0;
                    while (got < 5) { int n = ns.Read(cmd, got, 5 - got); if (n == 0) throw new EndOfStreamException(); got += n; }
                    uint p = ((uint)cmd[1] << 24) | ((uint)cmd[2] << 16) | ((uint)cmd[3] << 8) | cmd[4];
                    if (cmd[0] == 0x01) { lock (cmdLock) { wantedCenter = p; } Ui(delegate { int rc = ext.SetHWLO((int)p); if (rc != 0) Log("SetHWLO(" + p + ") -> " + rc); }); }
                    else if (cmd[0] == 0x02 && p > 0) { lock (cmdLock) { wantedRate = p; } }
                }
            }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                alive = false; streaming = false;
                writer.Join(2000);
                try { Ui(delegate { ext.StopHW(); }); } catch { }
                Log("client left; StopHW");
            }
        }

        delegate bool Alive();

        static void StreamLoop(NetworkStream ns, Alive alive)
        {
            IqResampler rs = null; double outRate = 0; double inRate = 0; float[] rbuf = new float[0]; byte[] obuf = new byte[0];
            double phase = 0; float scale = 0; long lastLo = long.MinValue; double shift = 0;
            while (alive())
            {
                float[] blk;
                if (!blocks.TryTake(out blk, 200)) continue;
                if (rateChanged) { rateChanged = false; deviceRate = Ui<int>(delegate { return ext.GetHWSR(); }); rs = null; }
                double wanted; long center; lock (cmdLock) { wanted = wantedRate; center = wantedCenter; }
                if (rs == null || outRate != wanted || inRate != deviceRate)
                {
                    outRate = wanted; inRate = deviceRate;
                    rs = Math.Abs(inRate - outRate) > 1 ? new IqResampler(inRate, outRate) : null;
                    rbuf = new float[2 * (rs != null ? rs.MaxOutput(blk.Length / 2 + 1024) : blk.Length / 2 + 1024) + 32];
                }
                // where the receiver is really tuned (it may not reach the exact frequency asked): the difference is made up digitally
                int actual = Ui<int>(delegate { return ext.GetHWLO(); });
                if (actual != lastLo) { lastLo = actual; shift = actual - center; if (Math.Abs(shift) > 1) Log("tuned " + actual + " Hz for " + center + " Hz asked: shifting " + shift.ToString("0", CultureInfo.InvariantCulture) + " Hz in software"); }
                int count = blk.Length / 2;
                if (Math.Abs(shift) > 1)
                {
                    double w = 2 * Math.PI * (swapIq ? -shift : shift) / inRate;      // a mirrored spectrum moves the other way
                    for (int i = 0; i < count; i++)
                    {
                        double cr = Math.Cos(phase), ci = Math.Sin(phase); float re = blk[2 * i], im = blk[2 * i + 1];
                        blk[2 * i] = (float)(re * cr - im * ci); blk[2 * i + 1] = (float)(re * ci + im * cr); phase += w;
                    }
                    phase %= 2 * Math.PI;
                }
                float[] src = blk;
                if (rs != null) { if (rbuf.Length < 2 * rs.MaxOutput(count) + 32) rbuf = new float[2 * rs.MaxOutput(count) + 32]; count = rs.Process(blk, count, rbuf); src = rbuf; }
                if (count == 0) continue;
                if (obuf.Length < 2 * count) obuf = new byte[2 * count];
                Quantize(src, count, obuf, ref scale);
                ns.Write(obuf, 0, 2 * count);
            }
        }

        const float TargetRms = 0.07f;
        static void Quantize(float[] x, int count, byte[] dst, ref float scale)
        {
            double sum = 0;
            for (int i = 0; i < 2 * count; i++) sum += x[i] * x[i];
            float rms = (float)Math.Sqrt(sum / (2 * count)) + 1e-9f;
            float wanted = Math.Min(TargetRms / rms, 4000f);
            if (scale == 0) scale = wanted;
            else if (wanted < scale) scale = Math.Max(wanted, scale * 0.5f);
            else scale += (wanted - scale) * 0.02f;
            float k = 127.5f * scale;
            for (int i = 0; i < 2 * count; i++) { float v = 127.5f + k * x[i]; dst[i] = v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)(v + 0.5f); }
        }
    }
    // Stopwatch lives in System.Diagnostics
}
