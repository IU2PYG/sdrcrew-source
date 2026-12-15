using SDRCrew.Web.Services.Satellite;
public static class RiceProbe
{
    /// <summary>GOES-R image packets (VC 8, APID 263): Rice (CCSDS 121) 8 bit, block size 32, nearest-neighbour preprocessing. Compared with libaec's output saved by the Python probe.</summary>
    public static void Run()
    {
        var rows = File.ReadAllLines(Path.Combine(Path.GetTempPath(), "goes_packets.csv")).Select(l => l.Split(',')).Where(r => r[0] == "8").ToList();
        var pk = rows.Select(r => Convert.FromHexString(r[4])).ToList();
        const int W = 5424;
        var img = new byte[pk.Count * W]; var okRows = 0;
        for (var i = 0; i < pk.Count; i++)
        {
            var line = HritAssembler.LritFile.DecodeRiceLine(pk[i], W);
            if (line[5272] != 0 || line[5000] != 0) okRows++;
            Array.Copy(line, 0, img, i * W, W);
        }
        Console.WriteLine($"pacchetti {pk.Count}, righe con >=5273 campioni: {okRows}");
        File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "goes_vc8_cs.raw"), img);
    }
}
