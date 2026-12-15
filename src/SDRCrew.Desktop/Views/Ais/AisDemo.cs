using System;
using SDRCrew.Web.Services.Ais;

namespace SDRCrew.Desktop.Views.Ais
{
    // Made-up vessels for screenshots and UI tests (SDRCREW_TAB=ais SDRCREW_DEMO=1), never used in normal operation.
    internal static class AisDemo
    {
        public static void Load(AisViewModel vm)
        {
            AisVessel Make(int mmsi, string name, AisClass cls, int type, double lat, double lon, double sog, double cog, int status, string dest, int len, int beam, params (double, double)[] trail)
            {
                var v = new AisVessel
                {
                    Mmsi = mmsi, Name = name, Class = cls, ShipType = type, Latitude = lat, Longitude = lon, SpeedKnots = sog, CourseDeg = cog,
                    HeadingDeg = (int)cog, NavStatus = status, Destination = dest, Length = len, Beam = beam, CallSign = "IA" + (mmsi % 1000),
                    MessageCount = 20 + mmsi % 40, LastSeen = DateTime.Now.AddSeconds(-(mmsi % 90)), LastPositionAt = DateTime.Now, Channel = 'A',
                };
                foreach (var t in trail) v.Trail.Add(t);
                v.Trail.Add((lat, lon));
                return v;
            }
            vm.AddVessel(Make(247123456, "MSC AURORA", AisClass.ClassA, 70, 44.52, 12.62, 13.4, 160, 0, "RAVENNA", 290, 32, (44.62, 12.52), (44.58, 12.57)));
            vm.AddVessel(Make(247987654, "GRIMALDI VENUS", AisClass.ClassA, 79, 44.40, 12.50, 0.1, 90, 1, "ANCONA", 210, 30));
            vm.AddVessel(Make(247555111, "ALBA CHIARA", AisClass.ClassB, 37, 44.47, 12.31, 5.2, 45, 8, "", 12, 4, (44.44, 12.28)));
            vm.AddVessel(Make(247010203, "NORDIC TANKER", AisClass.ClassA, 80, 44.28, 12.78, 9.8, 340, 0, "TRIESTE", 180, 28, (44.2, 12.82), (44.24, 12.8)));
            vm.AddVessel(Make(992471234, "PO DI GORO", AisClass.AidToNavigation, 0, 44.80, 12.50, 0, 0, 0, "", 0, 0));
            vm.AddVessel(Make(2470001, "", AisClass.BaseStation, 0, 44.49, 12.28, 0, 0, 0, "", 0, 0));
        }
    }
}
