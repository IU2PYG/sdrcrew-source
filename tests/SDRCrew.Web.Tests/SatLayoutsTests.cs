using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class SatLayoutsTests
    {
        /// <summary>Frames read with the original definitions of gr-satellites (tools/TelemetryImport/gen.py): our reader must read the same.</summary>
        [Fact]
        public void Values_are_those_of_the_original_definitions()
        {
            using var z = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "TestData", "sat_layout_vectors.json.gz")), CompressionMode.Decompress);
            using var doc = JsonDocument.Parse(z);
            var failures = new List<string>();
            var checkedNames = new HashSet<string>();
            int values = 0, expected = 0;
            foreach (var v in doc.RootElement.EnumerateArray())
            {
                var name = v.GetProperty("p").GetString()!;
                if (!SatLayouts.Names.Contains(name)) continue;
                var want = v.GetProperty("v");
                expected += want.EnumerateObject().Count();
                // a name used twice in one structure keeps the later value in the original definitions
                var read = new Dictionary<string, object>();
                foreach (var (p, val) in SatLayouts.Read(name, Convert.FromHexString(v.GetProperty("hex").GetString()!))) read[p] = val;
                foreach (var (path, value) in read)
                {
                    values++;
                    checkedNames.Add(name);
                    if (!want.TryGetProperty(path, out var w)) { failures.Add($"{name}: {path} is not in the original"); continue; }
                    var same = w.ValueKind == JsonValueKind.String
                        ? w.GetString() == value.ToString()
                        : value is double d && (Math.Abs(d - w.GetDouble()) <= 1e-6 * Math.Max(1, Math.Abs(d)) || double.IsNaN(d));
                    if (!same) failures.Add($"{name}: {path} = {value}, original {w}");
                }
            }
            Assert.True(failures.Count == 0, $"{failures.Count}: " + string.Join(" | ", failures.Take(12)));
            Assert.True(SatLayouts.Names.All(checkedNames.Contains), "nothing read for: " + string.Join(", ", SatLayouts.Names.Where(n => !checkedNames.Contains(n))));
            Assert.True(values > expected * 0.4, $"{values} of {expected}");
        }

        [Fact]
        public void The_satellite_followed_chooses_the_layout()
        {
            Assert.Null(SatLayouts.NameFor(1));
            Assert.Empty(SatLayouts.Describe(1, new byte[100]));
        }
    }
}
