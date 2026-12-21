using System;
using System.IO;
using System.Linq;
using PureHDF;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>Reading helpers for NetCDF-4 / HDF5 product files (PureHDF, a managed reader: no external library): numbers of any stored type as double, strings.</summary>
    internal static class ProductHdf
    {
        /// <summary>The whole file in memory: the managed reader asks for many small pieces and does much better on a MemoryStream than on the disk file.</summary>
        public static byte[] Load(string path) => File.ReadAllBytes(path);

        public static PureHDF.VOL.Native.NativeFile Open(byte[] bytes) => H5File.Open(new MemoryStream(bytes, false));

        public static PureHDF.VOL.Native.NativeFile Open(string path) => Open(Load(path));

        /// <summary>A 2-D dataset of 16-bit words, read by bands of rows on all cores (each band with its own reader on the shared bytes): the single-threaded read of a compressed picture takes minutes.</summary>
        public static ushort[] Words2D(byte[] bytes, string datasetPath, out int width, out int height)
        {
            using var f0 = Open(bytes); var d0 = f0.Dataset(datasetPath); var dims = d0.Space.Dimensions;
            if (dims.Length != 2) throw new InvalidDataException("non è una matrice");
            var signed = d0.Type.FixedPoint.IsSigned; var h = (int)dims[0]; var w = (int)dims[1]; width = w; height = h;
            var result = new ushort[(long)w * h];
            var band = Math.Max(256, (int)Math.Ceiling(h / (double)(Environment.ProcessorCount * 2) / 256.0) * 256); var bands = (h + band - 1) / band;
            System.Threading.Tasks.Parallel.For(0, bands, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, b =>
            {
                using var f = Open(bytes); var d = f.Dataset(datasetPath); var r0 = b * band; var n = Math.Min(band, h - r0);
                var sel = new PureHDF.Selections.HyperslabSelection(2, new ulong[] { (ulong)r0, 0 }, new ulong[] { (ulong)n, (ulong)w });
                if (signed) { var part = d.Read<short[]>(sel); for (var i = 0; i < part.Length; i++) result[(long)r0 * w + i] = unchecked((ushort)part[i]); }
                else { var part = d.Read<ushort[]>(sel); Array.Copy(part, 0, result, (long)r0 * w, part.Length); }
            });
            return result;
        }

        private static double[] To<T>(T[] a) where T : struct => a.Select(v => System.Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();

        private static double[] Pick(IH5DataType t, Func<Type, Array> read)
        {
            var size = (int)t.Size;
            switch (t.Class)
            {
                case H5DataTypeClass.FloatingPoint: return size == 4 ? To((float[])read(typeof(float[]))) : To((double[])read(typeof(double[])));
                case H5DataTypeClass.FixedPoint:
                    var signed = t.FixedPoint.IsSigned;
                    return size switch
                    {
                        1 => signed ? To((sbyte[])read(typeof(sbyte[]))) : To((byte[])read(typeof(byte[]))),
                        2 => signed ? To((short[])read(typeof(short[]))) : To((ushort[])read(typeof(ushort[]))),
                        4 => signed ? To((int[])read(typeof(int[]))) : To((uint[])read(typeof(uint[]))),
                        _ => signed ? To((long[])read(typeof(long[]))) : To((ulong[])read(typeof(ulong[]))),
                    };
                default: throw new NotSupportedException("tipo di dato non numerico: " + t.Class);
            }
        }

        public static double[] Numbers(IH5Dataset ds) => Pick(ds.Type, ty =>
        {
            if (ty == typeof(float[])) return ds.Read<float[]>(); if (ty == typeof(double[])) return ds.Read<double[]>();
            if (ty == typeof(sbyte[])) return ds.Read<sbyte[]>(); if (ty == typeof(byte[])) return ds.Read<byte[]>();
            if (ty == typeof(short[])) return ds.Read<short[]>(); if (ty == typeof(ushort[])) return ds.Read<ushort[]>();
            if (ty == typeof(int[])) return ds.Read<int[]>(); if (ty == typeof(uint[])) return ds.Read<uint[]>();
            if (ty == typeof(long[])) return ds.Read<long[]>(); return ds.Read<ulong[]>();
        });

        /// <summary>Raw 16-bit words of a 2-byte dataset (signed or not).</summary>
        public static ushort[] Words(IH5Dataset ds) => ds.Type.FixedPoint.IsSigned ? ds.Read<short[]>().Select(v => unchecked((ushort)v)).ToArray() : ds.Read<ushort[]>();

        public static double Number(IH5Attribute a) => Pick(a.Type, ty =>
        {
            if (ty == typeof(float[])) return a.Read<float[]>(); if (ty == typeof(double[])) return a.Read<double[]>();
            if (ty == typeof(sbyte[])) return a.Read<sbyte[]>(); if (ty == typeof(byte[])) return a.Read<byte[]>();
            if (ty == typeof(short[])) return a.Read<short[]>(); if (ty == typeof(ushort[])) return a.Read<ushort[]>();
            if (ty == typeof(int[])) return a.Read<int[]>(); if (ty == typeof(uint[])) return a.Read<uint[]>();
            if (ty == typeof(long[])) return a.Read<long[]>(); return a.Read<ulong[]>();
        })[0];

        public static string Text(IH5Attribute a) { try { return a.Read<string>() ?? ""; } catch { return ""; } }
    }
}
