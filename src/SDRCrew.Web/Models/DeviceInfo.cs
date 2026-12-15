namespace SDRCrew.Web.Models
{
    public class DeviceInfo
    {
        public int Index { get; set; }
        public string Name { get; set; } = "";

        /// <summary>What the dongle lists show: "#0  name", or just the name for a receiver type that is not connected.</summary>
        public string Label => Index >= 60 && Index < 100 ? Name : $"#{Index}  {Name}";

        // True once rtl_test could actually open the device (driver bound to WinUSB/libusb,
        // not the stock Windows TV-tuner driver). A device can be enumerated at the USB level
        // and still fail to open - see AppPaths remarks on Zadig.
        public bool Usable { get; set; }

        public ModuleKind? ActiveModule { get; set; }
    }
}
