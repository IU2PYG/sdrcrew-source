using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// File names and text lines for the per-call recordings and the activity log of the digital voice tabs (DMR, TETRA). Pure functions plus one small writer:
    /// the recorder itself lives in the desktop project.
    /// </summary>
    public static class CallLog
    {
        private static readonly object Lock = new();

        /// <summary>Removes what a file name cannot hold and keeps it short.</summary>
        public static string Clean(string s, int max = 24)
        {
            var t = string.Concat((s ?? "").Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Replace(' ', '-').Trim('-', '.');
            return t.Length > max ? t[..max] : t;
        }

        private static string Stamp(DateTime t) => t.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

        /// <summary>"DMR_TG222_RID2229545_CC1_TS2_IU2PYG_20261129_141500" (empty parts are left out).</summary>
        public static string DmrBase(DateTime t, string tg, string rid, string colourCode, string slot, string callsign)
        {
            var parts = new StringBuilder("DMR");
            void Add(string key, string v) { if (!string.IsNullOrWhiteSpace(v)) parts.Append('_').Append(key).Append(Clean(v)); }
            Add("TG", tg); Add("RID", rid); Add("CC", colourCode); Add("TS", slot);
            if (!string.IsNullOrWhiteSpace(callsign)) parts.Append('_').Append(Clean(callsign));
            return parts.Append('_').Append(Stamp(t)).ToString();
        }

        /// <summary>"TETRA_MCC222_MNC1_SSI1001-1002_20261129_141500": the addresses seen in the call (at most four).</summary>
        public static string TetraBase(DateTime t, int mcc, int mnc, System.Collections.Generic.IEnumerable<long> ssis)
        {
            var sb = new StringBuilder("TETRA");
            if (mcc > 0) sb.Append("_MCC").Append(mcc.ToString(CultureInfo.InvariantCulture));
            if (mnc > 0 || mcc > 0) sb.Append("_MNC").Append(mnc.ToString(CultureInfo.InvariantCulture));
            var list = ssis.Distinct().Take(4).ToList();
            if (list.Count > 0) sb.Append("_SSI").Append(string.Join("-", list.Select(x => x.ToString(CultureInfo.InvariantCulture))));
            return sb.Append('_').Append(Stamp(t)).ToString();
        }

        /// <summary>
        /// Name from what the cell said about the call: group call "TETRA_MCC222_MNC1_GSSI100601_ISSI100702_…", individual call "…_ISSI{called}_ISSI{calling}", and when the set-up was not heard
        /// (kind 0) "…_TO100601_ISSI100702" (the addressed SSI may be a group or a radio).
        /// </summary>
        public static string TetraCallBase(DateTime t, int mcc, int mnc, long addressed, long calling, int kind)
        {
            var sb = new StringBuilder("TETRA");
            if (mcc > 0 || mnc > 0) sb.Append("_MCC").Append(mcc.ToString(CultureInfo.InvariantCulture)).Append("_MNC").Append(mnc.ToString(CultureInfo.InvariantCulture));
            var ci = CultureInfo.InvariantCulture;
            if (addressed > 0) sb.Append(kind == 1 ? "_GSSI" : kind == 2 ? "_ISSI" : "_TO").Append(addressed.ToString(ci));
            if (calling > 0) sb.Append("_ISSI").Append(calling.ToString(ci));
            return sb.Append('_').Append(Stamp(t)).ToString();
        }

        /// <summary>A path in <paramref name="folder"/> for this name and extension that does not exist yet (a counter is added when it does).</summary>
        public static string UniquePath(string folder, string baseName, string ext)
        {
            var p = Path.Combine(folder, baseName + "." + ext);
            for (var i = 2; File.Exists(p); i++) p = Path.Combine(folder, $"{baseName}_{i}.{ext}");
            return p;
        }

        /// <summary>One tab-separated line: time, then the fields, then the duration in seconds.</summary>
        public static string ActivityLine(DateTime start, double seconds, params string[] fields) =>
            start.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "\t" + string.Join("\t", fields.Select(f => (f ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '))) + "\t"
            + seconds.ToString("0", CultureInfo.InvariantCulture) + " s";

        /// <summary>Appends a line to the day's file "SDRCrew_{mode}_activity_yyyyMMdd.txt" in <paramref name="folder"/> (a header is written when the file is new).</summary>
        public static void AppendActivity(string folder, string mode, DateTime start, string header, string line)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, $"SDRCrew_{mode}_activity_{start.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.txt");
                lock (Lock)
                {
                    var isNew = !File.Exists(path);
                    File.AppendAllText(path, (isNew ? header + Environment.NewLine : "") + line + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch { /* a full disk or a locked file must not stop the reception */ }
        }
    }
}
