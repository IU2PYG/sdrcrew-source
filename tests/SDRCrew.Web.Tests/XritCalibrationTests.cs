using System;
using System.Buffers.Binary;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class XritCalibrationTests
    {
        [Fact]
        public void Text_table_of_a_temperature_channel()
        {
            var t = XritCalibration.Parse("$HALFTONE:=8\n_NAME:=toa_brightness_temperature\n_UNIT:=K\n0:=330.0\n100:=280.0\n255:=180.0\n")!;
            Assert.True(t.IsTemperature);
            Assert.True(double.IsNaN(t.Value(0, 255)));
            Assert.Equal(305.0, t.Value(50, 255), 6);
            Assert.Equal(280.0, t.Value(100, 255), 6);
            Assert.Equal(180.0, t.Value(255, 255), 6);
        }

        [Fact]
        public void Percent_table_with_more_bits_than_the_picture()
        {
            var t = XritCalibration.Parse("HALFTONE:=10\r_NAME:=visible\r_UNIT:=ALBEDO(%)\r0:=0\r1023:=100\r")!;
            Assert.False(t.IsTemperature);
            Assert.Equal(100 * 1023.0 / 255 / 1023, t.Value(100, 255), 3);
            Assert.Null(XritCalibration.Parse("something else"));
        }

        [Fact]
        public void Elektro_tables_of_the_PRO_file()
        {
            var data = new byte[612 + 10 * 1024 * 4];
            for (var c = 0; c < 10; c++)
                for (var i = 0; i < 1024; i++) BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(612 + (c * 1024 + i) * 4), (uint)((c + 1) * 1000 + i));
            var tables = XritCalibration.ElektroTables(data)!;
            Assert.False(tables[0].IsTemperature);
            Assert.True(tables[3].IsTemperature);
            Assert.Equal(4.5, tables[3].Value(500, 1023), 6);
            Assert.Null(XritCalibration.ElektroTables(new byte[612]));
        }
    }
}
