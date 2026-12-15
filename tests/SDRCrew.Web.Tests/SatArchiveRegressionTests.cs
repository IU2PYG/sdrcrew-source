using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>Real frame files of the Sat Archive (research_notes/samples/sat, git-ignored): the numbers must not change from one build to the next.</summary>
public class SatArchiveRegressionTests
{
    private readonly ITestOutputHelper _out; public SatArchiveRegressionTests(ITestOutputHelper o) { _out = o; }

    internal static string? Sample(string name)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        {
            var p = Path.Combine(dir, "research_notes", "samples", "sat", name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    [Fact]
    public void WsfM_frames_give_the_radiometer_scans()
    {
        var f = Sample("WSFM_wsf_m_db.cadu"); if (f == null) return;
        var tmp = Path.Combine(Path.GetTempPath(), "sat_reg_wsfm_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
        try
        {
            var rep = CcsdsDump.Analyze(f, tmp); Assert.NotNull(rep);
            _out.WriteLine($"{rep!.Layout} {rep.FrameSize} scid {rep.Scid} frames {rep.Frames}");
            Assert.Equal(120, rep.Scid);
            var pk = Path.Combine(tmp, "vc35_apid1005.bin"); Assert.True(File.Exists(pk));
            var r = WsfmMwi.Assemble(ProbaVSband.ReadPacketFile(pk), Path.Combine(tmp, "wsfm"));
            _out.WriteLine($"scans {r.Scans} images {r.Images.Count}");
            Assert.Equal(2693, rep.Frames); Assert.Equal(48, r.Scans); Assert.Equal(17, r.Images.Count);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void Mats_frames_give_the_nadir_picture()
    {
        var f = Sample("MATS_2023_01_28.cadu"); if (f == null) return;
        var tmp = Path.Combine(Path.GetTempPath(), "sat_reg_mats_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
        try
        {
            var rep = CcsdsDump.Analyze(f, tmp); Assert.NotNull(rep);
            _out.WriteLine($"{rep!.Layout} {rep.FrameSize} scid {rep.Scid} frames {rep.Frames}");
            var pk = Path.Combine(tmp, "vc1_apid100.bin"); Assert.True(File.Exists(pk));
            var r = MatsNadir.Assemble(ProbaVSband.ReadPacketFile(pk), Path.Combine(tmp, "mats"));
            _out.WriteLine($"images {r.Images.Count}");
            Assert.Equal(558, rep.Scid); Assert.Equal(83921, rep.Frames); Assert.Single(r.Images);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void SciSat1_frames_are_found_with_their_packets()
    {
        var f = Sample("SciSat1_2022_11_10.cadu"); if (f == null) return;
        var tmp = Path.Combine(Path.GetTempPath(), "sat_reg_sci_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
        try
        {
            var rep = CcsdsDump.Analyze(f, tmp); Assert.NotNull(rep);
            _out.WriteLine($"{rep!.Layout} {rep.FrameSize} scid {rep.Scid} frames {rep.Frames} apids {rep.Apids.Count} packets {rep.Apids.Sum(a => a.Packets)}");
            Assert.Equal(237, rep.Scid); Assert.Equal(96014, rep.Frames); Assert.Equal(1542, rep.Apids.Sum(a => a.Packets));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    private static string Tmp(string tag) { var t = Path.Combine(Path.GetTempPath(), "sat_reg_" + tag + "_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(t); return t; }

    [Fact]
    public void CloudSat_frames_give_the_radar_profiles()
    {
        var f = Sample("crosswalkersam_cloudsat_link_2023_02_14_13_26_32.frm"); if (f == null) return; var tmp = Tmp("cs");
        try { Assert.True(CloudSatCpr.Looks(f)); var r = CloudSatCpr.Decode(f, tmp); _out.WriteLine($"profiles {r.Profiles} images {r.Images.Count}"); Assert.Equal(88629, r.Profiles); Assert.Equal(45, r.Images.Count); }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void Coriolis_frames_give_the_windsat_scans()
    {
        var f = Sample("crosswalkersam_coriolis_db_2023_01_25_17_57_05.frm"); if (f == null) return; var tmp = Tmp("co");
        try { Assert.True(CoriolisWindsat.Looks(f)); var r = CoriolisWindsat.Decode(f, tmp); _out.WriteLine($"scans {r.Scans} images {r.Images.Count}"); Assert.Equal(366, r.Scans); Assert.Equal(22, r.Images.Count); }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void Jason3_frames_give_the_science_telemetry()
    {
        var f = Sample("crosswalkersam_jason3_link_2023_01_02_17_51_51.cadu"); if (f == null) return; var tmp = Tmp("ja");
        try
        {
            var rep = CcsdsDump.Analyze(f, tmp); Assert.NotNull(rep); Assert.Equal(524, rep!.Scid);
            var r = Jason3Telemetry.Write(Directory.GetFiles(tmp, "vc*_apid*.bin").SelectMany(ProbaVSband.ReadPacketFile), Path.Combine(tmp, "jason3"));
            _out.WriteLine($"frames {rep.Frames} amr2 {r.Amr2} poseidon {r.Poseidon} lpt {r.Lpt} files {r.Files.Count}");
            Assert.Equal(85294, rep.Frames); Assert.Equal(6872, r.Amr2); Assert.Equal(33531, r.Poseidon); Assert.Equal(26961, r.Lpt);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void ProbaV_frames_give_the_vegetation_pictures()
    {
        var f = Sample("crosswalkersam_probav_s_dump_2022_10_21_19_00_15.cadu"); if (f == null) return; var tmp = Tmp("pv");
        try
        {
            var rep = CcsdsDump.Analyze(f, tmp); Assert.NotNull(rep);
            var r = ProbaVSband.Assemble(Directory.GetFiles(tmp, "vc4_apid*.bin").SelectMany(ProbaVSband.ReadPacketFile), Path.Combine(tmp, "probav"));
            _out.WriteLine($"frames {rep!.Frames} images {r.Images.Count} lines {r.Lines}");
            Assert.Equal(52243, rep.Frames); Assert.Equal(6, r.Images.Count); Assert.Equal(817, r.Lines);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void Hinode_frames_are_recognised()
    {
        var f = Sample("hinode_s_dump.cadu"); if (f == null) return; var tmp = Tmp("hi");
        try { var rep = CcsdsDump.Analyze(f, tmp); Assert.NotNull(rep); _out.WriteLine($"{rep!.Layout} {rep.FrameSize} scid {rep.Scid} frames {rep.Frames} packets {rep.Apids.Sum(a => a.Packets)}"); { var keep = Path.Combine(Path.GetDirectoryName(f)!, "out_hinode"); Directory.CreateDirectory(keep); foreach (var b in Directory.GetFiles(tmp, "*.bin")) File.Copy(b, Path.Combine(keep, Path.GetFileName(b)), true); } foreach (var apid in new[] { 426, 459 })
            {
                var pf = Path.Combine(tmp, $"vc4_apid{apid}.bin"); if (!File.Exists(pf)) continue;
                var hr = HinodeXrt.Assemble(ProbaVSband.ReadPacketFile(pf), Path.Combine(tmp, "hinode" + apid));
                _out.WriteLine($"apid {apid}: parts {hr.Parts.Count} decoded {hr.Parts.Count(p => p.Pixels != null)} lost packets {hr.Parts.Sum(p => p.Lost)} pictures {hr.Images.Count}");
                if (apid == 426) { Assert.Equal(19, hr.Parts.Count); Assert.Equal(1, hr.Parts.Count(p => p.Pixels != null)); }
                foreach (var q in hr.Parts) _out.WriteLine($"   main {q.MainId} full {q.FullX}x{q.FullY} at {q.BaseX},{q.BaseY} part {q.PartX}x{q.PartY} comp {q.CompMode} qt {q.Qt} packets {q.Packets} lost {q.Lost}");
                foreach (var im in hr.Images) File.Copy(im, Path.Combine(Path.GetDirectoryName(f)!, "out_hinode", $"{apid}_" + Path.GetFileName(im)), true);
            }
            Assert.Equal(160, rep.Scid); Assert.Equal(4988, rep.Frames); Assert.Equal(1726, rep.Apids.Sum(a => a.Packets)); }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void Dmsp_frames_give_the_ols_pictures()
    {
        var f = Sample("dmsp_rtd.frm"); if (f == null) return; var tmp = Tmp("dm");
        try
        {
            var r = DmspOls.Decode(f, tmp); _out.WriteLine($"lines {r.Lines} images {r.Images.Count}");
            var keep = Path.Combine(Path.GetDirectoryName(f)!, "out_dmsp"); Directory.CreateDirectory(keep);
            foreach (var im in r.Images) File.Copy(im, Path.Combine(keep, Path.GetFileName(im)), true);
            Assert.True(DmspOls.Looks(f)); Assert.Equal(5259, r.Lines); Assert.Equal(2, r.Images.Count);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }
}
