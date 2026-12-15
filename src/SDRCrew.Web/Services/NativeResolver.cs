using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// .NET allows one DllImport resolver per assembly: the native wrappers (librtlsdr, SoapySDR) register the way they find their
    /// DLL here, and this one resolver asks each in turn for its own library name.
    /// </summary>
    internal static class NativeResolver
    {
        private static readonly Dictionary<string, Func<IntPtr>> Handlers = new();
        private static readonly object Lock = new();
        private static bool _installed;

        public static void Register(string library, Func<IntPtr> load)
        {
            lock (Lock)
            {
                Handlers[library] = load;
                if (_installed) return;
                _installed = true;
                NativeLibrary.SetDllImportResolver(typeof(NativeResolver).Assembly, Resolve);
            }
        }

        private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
        {
            Func<IntPtr>? load;
            lock (Lock) { Handlers.TryGetValue(name, out load); }
            return load?.Invoke() ?? IntPtr.Zero;
        }
    }
}
