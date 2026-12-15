using SDRCrew.Web.Services.Satellite;

// OrbcommBench file.f32|file.cu8 [fs=1228800]   Real ORBCOMM recordings (float32 I/Q or cu8) -> OrbcommNative
var path = args[0]; var fs = args.Length > 1 ? double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 1228800;
float[] iq;
if (path.EndsWith(".cu8")) { var raw = File.ReadAllBytes(path); iq = new float[raw.Length]; for (var i = 0; i < raw.Length; i++) iq[i] = (raw[i] - 127.5f) / 127.5f; }
else { var b = File.ReadAllBytes(path); iq = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, iq, 0, iq.Length * 4); }
Console.WriteLine("canali: " + string.Join(", ", OrbcommNative.FindChannels(iq, fs).Select(f => (f / 1000).ToString("0.0") + " kHz")));
var r = OrbcommNative.DecodeIq(iq, fs);
Console.WriteLine($"canale {r.ChannelHz / 1000:0.0} kHz: {r.Packets.Count} pacchetti con checksum valido");
foreach (var l in r.Lines) Console.WriteLine("  " + l);
