using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>Entry point for the ready-made product files of other agencies (Himawari HSD, MSG native, MetOp native, GOES-R/MTG/GK-2A NetCDF, FengYun and GPM HDF): recognises the file and rebuilds its pictures.</summary>
    public static class ProductFiles
    {
        public static bool Looks(string path)
        {
            try { return File.Exists(path) && (AhiHsd.Looks(path) || SeviriNat.Looks(path) || MetopNat.Looks(path) || GeoProducts.Detect(path) != GeoProducts.Kind.None); }
            catch { return false; }
        }

        public static string Describe(string path)
        {
            if (AhiHsd.Looks(path)) return "Himawari AHI";
            if (SeviriNat.Looks(path)) return "MSG SEVIRI";
            if (MetopNat.Looks(path)) return "MetOp";
            return GeoProducts.Detect(path) switch
            {
                GeoProducts.Kind.Abi => "GOES-R ABI",
                GeoProducts.Kind.Fci => "MTG FCI",
                GeoProducts.Kind.Ami => "GK-2A AMI",
                GeoProducts.Kind.Metimage => "MetOp-SG METimage",
                GeoProducts.Kind.Agri => "FengYun-4 AGRI",
                GeoProducts.Kind.Ghi => "FengYun-4 GHI",
                GeoProducts.Kind.Gmi => "GPM GMI",
                GeoProducts.Kind.Ssmis => "DMSP SSMIS",
                GeoProducts.Kind.Svissr => "FengYun-2 S-VISSR",
                GeoProducts.Kind.Mersi => "FengYun-3 MERSI",
                _ => "?"
            };
        }

        public static List<string> Process(string path, string outDir, Action<string>? log = null)
        {
            if (AhiHsd.Looks(path)) return AhiHsd.Process(path, outDir, log);
            if (SeviriNat.Looks(path)) return SeviriNat.Process(path, outDir, log);
            if (MetopNat.Looks(path)) return MetopNat.Process(path, outDir, log);
            return GeoProducts.Process(path, outDir, log);
        }
    }
}
