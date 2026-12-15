using SDRCrew.Web.Services.Satellite;

// J2kBench file.j2k out.raw   decodes a JPEG 2000 file, writes the samples as little-endian 16-bit (component after component) and prints the geometry
var img = Jpeg2000.Decode(File.ReadAllBytes(args[0]));
Console.WriteLine($"{img.Width}x{img.Height}, {img.Components} componenti, {img.BitDepth} bit{(img.Signed ? " con segno" : "")}");
using var fs = File.Create(args[1]);
foreach (var c in img.Data) foreach (var v in c) { fs.WriteByte((byte)(v & 0xFF)); fs.WriteByte((byte)((v >> 8) & 0xFF)); }
