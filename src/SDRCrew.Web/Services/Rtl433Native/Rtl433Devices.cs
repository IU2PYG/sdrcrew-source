using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Rtl433Native
{
    /// <summary>The device decoders ported from rtl_433 (one partial file per family). Each returns the messages it found in one set of bit rows.</summary>
    public static partial class Rtl433Devices
    {
        private static readonly List<Rtl433Message> None = new();
        private static List<Rtl433Message> One(Rtl433Message m) => new() { m };
        private static Rtl433Message Msg(string model) => new Rtl433Message().Add("model", model);
        private static int I16(int hi, int lo) => (short)((hi << 8) | lo);

        public static readonly List<DeviceDef> All = Build();
        /// <summary>The same decoders with the ones that rtl_433 keeps off by default (generic flex specs, protocols that collide with others) switched on.</summary>
        public static readonly List<DeviceDef> EverythingOn = All.Select(d => { var c = d.Clone(); c.Disabled = false; return c; }).ToList();

        private static List<DeviceDef> Build()
        {
            var l = new List<DeviceDef>();
            AddPrologueNexus(l);
            AddOregon(l);
            AddSimpleSensors(l);
            AddSensors2(l);
            AddFineOffsetFsk(l);
            AddFineOffset2(l);
            AddSensors3(l);
            AddSensors4(l);
            AddSensors5(l);
            AddBresser(l);
            AddSensors6(l);
            AddSensors7(l);
            AddAcurite(l);
            AddSensors8(l);
            AddSensors9(l);
            AddSecurity(l);
            Auto.AutoRegistry.Register(l);
            l.AddRange(FlexDecoder.LoadEmbedded());          // the conf/ devices of rtl_433 (flex specs), off by default                 // the decoders translated by tools/rtl433-convert
            return l;
        }
    }
}
