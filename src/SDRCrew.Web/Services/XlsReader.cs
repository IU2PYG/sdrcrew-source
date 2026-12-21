using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SDRCrew.Web.Services
{
    // A small reader for the old Excel format (.xls, BIFF8 inside an OLE2 "compound file"): just enough to read the cells
    // of a plain table - text, numbers and the text results of formulas. No styles, merged cells or dates (a number is a number).
    public sealed class XlsSheet
    {
        public string Name = "";
        public readonly Dictionary<(int Row, int Col), string> Cells = new();
        public int RowCount { get; internal set; }
        public int ColCount { get; internal set; }
        public string Get(int row, int col) => Cells.TryGetValue((row, col), out var v) ? v : "";
    }

    public static class XlsReader
    {
        public static List<XlsSheet> Read(byte[] file)
        {
            var book = ReadStream(file, "Workbook") ?? ReadStream(file, "Book") ?? throw new InvalidDataException("not an Excel 97-2003 file");
            return ParseWorkbook(book);
        }

        // ----- OLE2 compound file: find a named stream and return its bytes -----
        private static byte[]? ReadStream(byte[] f, string wanted)
        {
            if (f.Length < 512 || BitConverter.ToUInt64(f, 0) != 0xE11AB1A1E011CFD0UL) throw new InvalidDataException("not a compound file");
            int sectorSize = 1 << BitConverter.ToUInt16(f, 0x1E);
            int miniSize = 1 << BitConverter.ToUInt16(f, 0x20);
            int fatCount = BitConverter.ToInt32(f, 0x2C);
            int dirStart = BitConverter.ToInt32(f, 0x30);
            int miniCutoff = BitConverter.ToInt32(f, 0x38);
            int miniFatStart = BitConverter.ToInt32(f, 0x3C);
            int difatStart = BitConverter.ToInt32(f, 0x44);
            int difatCount = BitConverter.ToInt32(f, 0x48);

            int SectorOffset(int s) => (s + 1) * sectorSize;
            var fatSectors = new List<int>();
            for (int i = 0; i < 109 && fatSectors.Count < fatCount; i++) fatSectors.Add(BitConverter.ToInt32(f, 0x4C + i * 4));
            for (int d = difatStart, n = 0; d >= 0 && n < difatCount; n++)
            {
                int off = SectorOffset(d);
                for (int i = 0; i < sectorSize / 4 - 1 && fatSectors.Count < fatCount; i++) fatSectors.Add(BitConverter.ToInt32(f, off + i * 4));
                d = BitConverter.ToInt32(f, off + sectorSize - 4);
            }
            var fat = new List<int>();
            foreach (var s in fatSectors)
            {
                int off = SectorOffset(s);
                for (int i = 0; i < sectorSize / 4; i++) fat.Add(BitConverter.ToInt32(f, off + i * 4));
            }

            byte[] Chain(int start, long size, bool exact)
            {
                var ms = new MemoryStream();
                for (int s = start, guard = 0; s >= 0 && s < fat.Count && guard < fat.Count + 1; s = fat[s], guard++)
                {
                    int off = SectorOffset(s);
                    ms.Write(f, off, Math.Min(sectorSize, f.Length - off));
                }
                var all = ms.ToArray();
                if (!exact || size >= all.Length) return all;
                return all.AsSpan(0, (int)size).ToArray();
            }

            var dir = Chain(dirStart, 0, false);
            int rootStart = -1; long rootSize = 0;
            int streamStart = -1; long streamSize = 0; bool found = false;
            for (int p = 0; p + 128 <= dir.Length; p += 128)
            {
                int nameLen = BitConverter.ToUInt16(dir, p + 0x40);
                if (nameLen < 2) continue;
                var name = Encoding.Unicode.GetString(dir, p, nameLen - 2);
                byte type = dir[p + 0x42];
                int start = BitConverter.ToInt32(dir, p + 0x74);
                long size = BitConverter.ToUInt32(dir, p + 0x78);
                if (type == 5) { rootStart = start; rootSize = size; }
                else if (type == 2 && name.Equals(wanted, StringComparison.OrdinalIgnoreCase)) { streamStart = start; streamSize = size; found = true; }
            }
            if (!found) return null;
            if (streamSize >= miniCutoff) return Chain(streamStart, streamSize, true);

            // small streams live in the "mini stream" (the root entry's data), chained by the mini FAT
            var miniStream = Chain(rootStart, rootSize, true);
            var miniFatBytes = Chain(miniFatStart, 0, false);
            var miniFat = new int[miniFatBytes.Length / 4];
            for (int i = 0; i < miniFat.Length; i++) miniFat[i] = BitConverter.ToInt32(miniFatBytes, i * 4);
            var res = new MemoryStream();
            for (int s = streamStart, guard = 0; s >= 0 && s < miniFat.Length && guard < miniFat.Length + 1; s = miniFat[s], guard++)
            {
                int off = s * miniSize;
                if (off >= miniStream.Length) break;
                res.Write(miniStream, off, Math.Min(miniSize, miniStream.Length - off));
            }
            var bytes = res.ToArray();
            return streamSize < bytes.Length ? bytes.AsSpan(0, (int)streamSize).ToArray() : bytes;
        }

        // ----- BIFF8 records -----
        private static List<XlsSheet> ParseWorkbook(byte[] b)
        {
            var sheets = new List<XlsSheet>();
            var sheetAt = new Dictionary<int, XlsSheet>(); // stream position of the sheet's BOF -> sheet
            var sst = new List<string>();
            XlsSheet? cur = null;
            (int row, int col)? pendingFormula = null;
            int pos = 0;
            while (pos + 4 <= b.Length)
            {
                int recStart = pos;
                int id = BitConverter.ToUInt16(b, pos), len = BitConverter.ToUInt16(b, pos + 2);
                int body = pos + 4;
                if (body + len > b.Length) break;
                pos = body + len;

                switch (id)
                {
                    case 0x0809: // BOF
                        {
                            int type = BitConverter.ToUInt16(b, body + 2);
                            cur = type == 0x0010 && sheetAt.TryGetValue(recStart, out var sh) ? sh : null;
                            break;
                        }
                    case 0x0085: // BOUNDSHEET
                        {
                            int lbPly = BitConverter.ToInt32(b, body);
                            int cch = b[body + 6]; bool wide = (b[body + 7] & 1) != 0;
                            var name = wide ? Encoding.Unicode.GetString(b, body + 8, cch * 2) : Encoding.Latin1.GetString(b, body + 8, cch);
                            var sh = new XlsSheet { Name = name };
                            sheets.Add(sh); sheetAt[lbPly] = sh;
                            break;
                        }
                    case 0x00FC: // SST (+ the CONTINUE records that follow it)
                        {
                            var segs = new List<(int Start, int Len)> { (body, len) };
                            while (pos + 4 <= b.Length && BitConverter.ToUInt16(b, pos) == 0x003C)
                            {
                                int cl = BitConverter.ToUInt16(b, pos + 2);
                                segs.Add((pos + 4, cl));
                                pos += 4 + cl;
                            }
                            ParseSst(b, segs, sst);
                            break;
                        }
                    case 0x00FD when cur != null: // LABELSST
                        {
                            int idx = BitConverter.ToInt32(b, body + 6);
                            if (idx >= 0 && idx < sst.Count) Put(cur, BitConverter.ToUInt16(b, body), BitConverter.ToUInt16(b, body + 2), sst[idx]);
                            break;
                        }
                    case 0x0204 when cur != null: // LABEL
                        {
                            int cch = BitConverter.ToUInt16(b, body + 6); byte flags = b[body + 8];
                            int p = body + 9;
                            var s = (flags & 1) != 0 ? Encoding.Unicode.GetString(b, p, Math.Min(cch * 2, body + len - p)) : Encoding.Latin1.GetString(b, p, Math.Min(cch, body + len - p));
                            Put(cur, BitConverter.ToUInt16(b, body), BitConverter.ToUInt16(b, body + 2), s);
                            break;
                        }
                    case 0x0203 when cur != null: // NUMBER
                        Put(cur, BitConverter.ToUInt16(b, body), BitConverter.ToUInt16(b, body + 2), Num(BitConverter.ToDouble(b, body + 6)));
                        break;
                    case 0x027E when cur != null: // RK
                        Put(cur, BitConverter.ToUInt16(b, body), BitConverter.ToUInt16(b, body + 2), Num(Rk(BitConverter.ToUInt32(b, body + 6))));
                        break;
                    case 0x00BD when cur != null: // MULRK
                        {
                            int row = BitConverter.ToUInt16(b, body), first = BitConverter.ToUInt16(b, body + 2);
                            int n = (len - 6) / 6;
                            for (int i = 0; i < n; i++) Put(cur, row, first + i, Num(Rk(BitConverter.ToUInt32(b, body + 4 + i * 6 + 2))));
                            break;
                        }
                    case 0x0006 when cur != null: // FORMULA: the result is a number, or (marker 0xFFFF) text in the STRING record that follows
                        {
                            int row = BitConverter.ToUInt16(b, body), col = BitConverter.ToUInt16(b, body + 2);
                            if (b[body + 6] == 0 && b[body + 12] == 0xFF && b[body + 13] == 0xFF) pendingFormula = (row, col);
                            else if (b[body + 13] != 0xFF) Put(cur, row, col, Num(BitConverter.ToDouble(b, body + 6)));
                            break;
                        }
                    case 0x0207 when cur != null && pendingFormula != null: // STRING (text result of the formula before it)
                        {
                            int cch = BitConverter.ToUInt16(b, body); byte flags = b[body + 2];
                            int p = body + 3;
                            var s = (flags & 1) != 0 ? Encoding.Unicode.GetString(b, p, Math.Min(cch * 2, body + len - p)) : Encoding.Latin1.GetString(b, p, Math.Min(cch, body + len - p));
                            Put(cur, pendingFormula.Value.row, pendingFormula.Value.col, s);
                            pendingFormula = null;
                            break;
                        }
                }
            }
            return sheets;
        }

        private static void Put(XlsSheet sh, int row, int col, string value)
        {
            sh.Cells[(row, col)] = value;
            if (row + 1 > sh.RowCount) sh.RowCount = row + 1;
            if (col + 1 > sh.ColCount) sh.ColCount = col + 1;
        }

        private static string Num(double d) =>
            d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture);

        private static double Rk(uint rk)
        {
            double v;
            if ((rk & 2) != 0) v = (int)rk >> 2;
            else v = BitConverter.Int64BitsToDouble((long)(rk & 0xFFFFFFFC) << 32);
            return (rk & 1) != 0 ? v / 100.0 : v;
        }

        // The shared string table. A string can run across a CONTINUE record; the new record then starts with one byte telling
        // whether the rest of that string is stored as 8-bit or 16-bit characters.
        private static void ParseSst(byte[] b, List<(int Start, int Len)> segs, List<string> into)
        {
            int seg = 0, off = 0; // position inside the segment list
            int Left() => segs[seg].Len - off;
            bool Next() { if (seg + 1 >= segs.Count) return false; seg++; off = 0; return true; }
            int Byte() { while (Left() <= 0) if (!Next()) return -1; return b[segs[seg].Start + off++]; }
            int U16() { int lo = Byte(), hi = Byte(); return lo | hi << 8; }
            int U32() { int lo = U16(), hi = U16(); return lo | hi << 16; }

            U32(); // total count
            int unique = U32();
            for (int n = 0; n < unique; n++)
            {
                if (seg >= segs.Count || (seg == segs.Count - 1 && Left() <= 0)) break;
                int cch = U16();
                int flags = Byte();
                if (flags < 0) break;
                int runs = (flags & 8) != 0 ? U16() : 0;
                int ext = (flags & 4) != 0 ? U32() : 0;
                bool wide = (flags & 1) != 0;
                var sb = new StringBuilder(cch);
                for (int i = 0; i < cch; i++)
                {
                    if (Left() <= 0)
                    {
                        if (!Next()) break;
                        wide = (Byte() & 1) != 0; // option byte at the start of the continued string
                    }
                    int lo = Byte();
                    if (lo < 0) break;
                    if (wide) { int hi = Byte(); sb.Append((char)(lo | hi << 8)); }
                    else sb.Append((char)lo);
                }
                into.Add(sb.ToString());
                for (int i = 0; i < runs * 4 + ext; i++) if (Byte() < 0) break;
            }
        }
    }
}
