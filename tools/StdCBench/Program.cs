using SDRCrew.Web.Services.Satellite;
if (args[0].EndsWith(".cu8")) { var fr = InmarsatC.DecodeCu8(args[0], 48000, args[1], Console.WriteLine); Console.WriteLine(fr.Report); foreach (var m in fr.Messages) Console.WriteLine(m.Text); return; }

// StdCBench file.wav   Inmarsat-C TDM recording (stereo 16-bit I/Q at 48 kHz): demodulates BPSK 1200, finds the frames, decodes packets
var b = File.ReadAllBytes(args[0]); var pos = 12; int rate = 48000; int dataStart = 0, dataLen = 0;
while (pos + 8 <= b.Length)
{
    var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
    if (id == "fmt ") rate = BitConverter.ToInt32(b, pos + 12);
    if (id == "data") { dataStart = pos + 8; dataLen = Math.Min(len, b.Length - dataStart); break; }
    pos += 8 + len + (len & 1);
}
var n = dataLen / 4; var i = new float[n]; var q = new float[n];
for (var k = 0; k < n; k++) { i[k] = BitConverter.ToInt16(b, dataStart + 4 * k) / 32768f; q[k] = BitConverter.ToInt16(b, dataStart + 4 * k + 2) / 32768f; }
// remove the DC offset of the sound card
var mi = i.Average(); var mq = q.Average(); for (var k = 0; k < n; k++) { i[k] -= mi; q[k] -= mq; }
Console.WriteLine($"{rate} Hz, {n / (double)rate:0.0} s");
var fc = BpskIq.FindCarrier(i, q, rate, n / 8, Math.Min(1 << 18, n / 2)); Console.WriteLine($"portante BPSK a {fc:0} Hz");
var soft = BpskIq.Demodulate(i, q, rate, 1200, fc);
Console.WriteLine($"{soft.Length} simboli ({soft.Length / 1200.0:0.0} s)");
var sd = Math.Sqrt(soft.Sum(x => (double)x * x) / soft.Length); for (var k = 0; k < soft.Length; k++) soft[k] /= (float)sd;
var lat = InmarsatC.Lattice(soft);
Console.WriteLine($"frame sul reticolo: {lat.Count}; correlazione UW (max 128): " + string.Join(" ", lat.Select(l => $"{l.sign * l.score:0}")));
var variant = -1; var allPk = new List<InmarsatC.Packet>();
foreach (var (p, sign, score) in lat)
{
    var f = InmarsatC.DecodeFrame(soft, p, sign, ref variant);
    Console.WriteLine($"frame a simbolo {p}: variante {f.Variant}, pacchetti {f.Packets}, con checksum valido {f.ValidPackets}");
    if (variant < 0 && f.ValidPackets >= 2) { variant = f.Variant; Console.WriteLine($"  -> convenzione trovata: variante {variant}"); }
    allPk.AddRange(f.List);
    foreach (var pk in f.List) if (pk.Descriptor is 0x7D or 0xB1 or 0xB2 or 0xAA) Console.WriteLine("    " + InmarsatC.Describe(pk));
}
foreach (var m in InmarsatC.Reassemble(allPk)) Console.WriteLine($"MESSAGGIO EGC {m.Type} n.{m.Number} priorità {m.Priority} indirizzo {m.Address}, {m.Packets} pacchetti (dal {m.FirstPacket}): {m.Text}");
