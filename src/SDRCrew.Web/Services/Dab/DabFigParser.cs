using System;
using System.Collections.Generic;
using System.Text;
using SDRCrew.Web.Models.Dab;

namespace SDRCrew.Web.Services.Dab
{
    // Parses the Fast Information Groups (FIGs) inside one already CRC-verified FIB data field
    // (30 bytes) per ETSI EN 300 401 clause 5.2.2. Extracts: ensemble label (FIG 1/0), programme
    // service label (FIG 1/1), the basic service list (FIG 0/2, including each audio component's
    // ASCTy - needed to tell classic DAB/MPEG audio from DAB+/AAC, clause 6.3.1) and basic
    // sub-channel organization (FIG 0/1, clause 6.2.1 - where each sub-channel's bits live inside
    // a CIF and how they're protected, needed for MSC/audio extraction). Everything else (SI,
    // announcements, FEC, packet mode, data-service labels, ...) is skipped, not because it
    // wouldn't decode, but because nothing in the UI/decoder uses it yet.
    public static class DabFigParser
    {
        public static void ParseFib(ReadOnlySpan<byte> data, DabEnsembleInfo ensemble, Dictionary<uint, DabServiceInfo> services)
            => ParseFib(data, ensemble, services, null);

        public static void ParseFib(ReadOnlySpan<byte> data, DabEnsembleInfo ensemble, Dictionary<uint, DabServiceInfo> services, Dictionary<int, DabSubChannelInfo>? subChannels)
        {
            var pos = 0;
            while (pos < data.Length)
            {
                var header = data[pos];
                var type = (header >> 5) & 0x7;
                var length = header & 0x1F;
                if (type == 7 && length == 31) break; // end marker
                pos++;
                if (pos + length > data.Length) break; // malformed/truncated - bail on this FIB
                var fig = data.Slice(pos, length);
                pos += length;

                switch (type)
                {
                    case 0: ParseType0(fig, ensemble, services, subChannels); break;
                    case 1: ParseType1(fig, ensemble, services); break;
                }
            }
        }

        private static void ParseType0(ReadOnlySpan<byte> fig, DabEnsembleInfo ensemble, Dictionary<uint, DabServiceInfo> services, Dictionary<int, DabSubChannelInfo>? subChannels)
        {
            if (fig.Length < 1) return;
            var pd = (fig[0] >> 5) & 1;
            var extension = fig[0] & 0x1F;
            var field = fig.Slice(1);

            // C/N set on the multiplex configuration means "the NEXT configuration", announced a few seconds before it starts: taking it as the
            // current one would move sub-channels under the listener's feet
            if ((fig[0] & 0x80) != 0 && extension is 1 or 2) return;

            switch (extension)
            {
                case 0: // FIG 0/0 - ensemble information: EId in the first 2 bytes
                    if (field.Length >= 2) ensemble.EId = (field[0] << 8) | field[1];
                    break;
                case 1: // FIG 0/1 - basic sub-channel organization
                    if (subChannels != null) ParseSubChannelOrganization(field, subChannels);
                    break;
                case 2: // FIG 0/2 - basic service organization
                    ParseServiceOrganization(field, pd == 1, services);
                    break;
                case 3: ParsePacketComponents(field, ensemble); break;
                case 9: // FIG 0/9 - local time offset of the ensemble (half hours, sign in the third bit) and extended country code
                    if (field.Length >= 2)
                    {
                        var half = field[0] & 0x1F;
                        ensemble.LocalOffsetMinutes = ((field[0] & 0x20) != 0 ? -half : half) * 30;
                        ensemble.Ecc = field[1];
                    }
                    break;
                case 10: ParseDateTime(field, ensemble); break;
                case 17: ParseProgrammeType(field, services); break;
                case 21: ParseFrequencies(field, ensemble); break;
            }
        }

        // Clause 6.2.1: for each sub-channel, where its bits start inside a CIF (in 64-bit Capacity
        // Units) and how they're protected - either UEP "short form" (a single 6-bit index into the
        // fixed 64-entry ProtLevel table, which also implies the sub-channel size) or EEP "long
        // form" (option A/B, explicit protLevel + size). Ported bit-for-bit from dab-cmdline's
        // HandleFIG0Extension1 (fib-processor.cpp).
        private static void ParseSubChannelOrganization(ReadOnlySpan<byte> field, Dictionary<int, DabSubChannelInfo> subChannels)
        {
            var pos = 0; // byte offset within `field`
            while (pos + 3 <= field.Length)
            {
                var bitOffset = pos * 8;
                var subChId = (int)ReadBits(field, bitOffset, 6);
                var startAddr = (int)ReadBits(field, bitOffset + 6, 10);

                if (!subChannels.TryGetValue(subChId, out var sub))
                {
                    sub = new DabSubChannelInfo { SubChId = subChId };
                    subChannels[subChId] = sub;
                }
                sub.StartAddrCu = startAddr;
                sub.InUse = true;

                if (pos + 3 > field.Length) break;
                var shortLongBit = ReadBits(field, bitOffset + 16, 1);
                if (shortLongBit == 0) // short form (UEP)
                {
                    if (pos + 3 > field.Length) break;
                    var tableIndex = (int)ReadBits(field, bitOffset + 18, 6);
                    if (tableIndex < 0 || tableIndex >= DabProtectionTables.UepProtLevelTable.Length) { pos += 3; continue; }
                    var (length, protLevel, bitRate) = DabProtectionTables.UepProtLevelTable[tableIndex];
                    sub.ShortForm = true;
                    sub.LengthCu = length;
                    sub.ProtLevel = protLevel;
                    sub.BitRateKbps = bitRate;
                    pos += 3;
                }
                else // long form (EEP)
                {
                    if (pos + 4 > field.Length) break;
                    var option = (int)ReadBits(field, bitOffset + 17, 3);
                    var protLevel = (int)ReadBits(field, bitOffset + 20, 2);
                    var subChanSize = (int)ReadBits(field, bitOffset + 22, 10);
                    sub.ShortForm = false;
                    sub.LengthCu = subChanSize;
                    if (option == 0) // option A
                    {
                        sub.ProtLevel = protLevel;
                        sub.BitRateKbps = subChanSize / EepTableA[protLevel] * 8;
                    }
                    else // option B (should be 1)
                    {
                        sub.ProtLevel = protLevel + 4; // dab-cmdline's own `protLevel + (1<<2)` encoding
                        sub.BitRateKbps = subChanSize / EepTableB[protLevel] * 32;
                    }
                    pos += 4;
                }
            }
        }

        // clause 11.3.2 - bit-rate divisors for EEP option A / option B, indexed by protLevel 0-3.
        private static readonly int[] EepTableA = { 12, 8, 6, 4 };
        private static readonly int[] EepTableB = { 27, 21, 18, 15 };

        private static uint ReadBits(ReadOnlySpan<byte> data, int bitOffset, int count)
        {
            uint result = 0;
            for (var i = 0; i < count; i++)
            {
                var bit = bitOffset + i;
                var byteIndex = bit / 8;
                if (byteIndex >= data.Length) return result << (count - i);
                var bitIndex = 7 - (bit % 8);
                var b = (uint)((data[byteIndex] >> bitIndex) & 1);
                result = (result << 1) | b;
            }
            return result;
        }

        private static void ParseServiceOrganization(ReadOnlySpan<byte> field, bool dataService, Dictionary<uint, DabServiceInfo> services)
        {
            var sidBytes = dataService ? 4 : 2;
            var pos = 0;
            while (pos + sidBytes + 1 <= field.Length)
            {
                uint sid = 0;
                for (var i = 0; i < sidBytes; i++) sid = (sid << 8) | field[pos + i];
                pos += sidBytes;

                var numComponents = field[pos] & 0x0F;
                pos++;

                if (!services.TryGetValue(sid, out var svc))
                {
                    svc = new DabServiceInfo { SId = sid, IsDataService = dataService };
                    services[sid] = svc;
                }

                for (var c = 0; c < numComponents; c++)
                {
                    if (pos + 2 > field.Length) return; // truncated - stop, keep what we parsed
                    var b0 = field[pos];
                    var b1 = field[pos + 1];
                    pos += 2;

                    var tmId = (b0 >> 6) & 0x3;
                    var primary = (b1 & 0x02) != 0;
                    if (primary && tmId == 0)
                    {
                        // Audio component (TMid=0): b0's low 6 bits carry ASCTy (Audio Service
                        // Component Type - 0 = MPEG Layer II/classic DAB, 63 = DAB+/HE-AACv2),
                        // SubChId is b1's high 6 bits (b1 bit1 = P/S, bit0 = CA flag) - figure 21.
                        svc.PrimarySubChannelId = (b1 >> 2) & 0x3F;
                        svc.AudioServiceComponentType = b0 & 0x3F;
                    }
                    else if (primary && tmId == 1)
                    {
                        // Data component (TMid=1, e.g. packet-mode): same SubChId position, no ASCTy.
                        svc.PrimarySubChannelId = (b1 >> 2) & 0x3F;
                    }
                }
            }
        }

        // FIG 0/10: Rfu(1) MJD(17) LSI(1) Rfa(1) UTC flag(1) hours(5) minutes(6) [seconds(6) milliseconds(10)]
        private static void ParseDateTime(ReadOnlySpan<byte> field, DabEnsembleInfo ensemble)
        {
            if (field.Length < 4) return;
            var mjd = (int)ReadBits(field, 1, 17);
            var hour = (int)ReadBits(field, 21, 5);
            var minute = (int)ReadBits(field, 26, 6);
            var second = ReadBits(field, 20, 1) == 1 && field.Length >= 6 ? (int)ReadBits(field, 32, 6) : 0;
            // MJD 40587 is 1 January 1970; values outside this century are transmitter nonsense
            if (mjd < 51544 || mjd > 88068 || hour > 23 || minute > 59 || second > 59) return;
            ensemble.UtcTime = DateTime.UnixEpoch.AddDays(mjd - 40587).AddHours(hour).AddMinutes(minute).AddSeconds(second);
        }

        // FIG 0/17: SId(16) SD(1) Rfa(1) L(1) CC(1) Rfa(4) [language(8)] Rfu(3) type(5) [Rfu(3) coarse code(5)]
        // FIG 0/3, service components in packet mode: which sub-channel and packet address carry them, and what kind of data (DSCTy)
        private static void ParsePacketComponents(ReadOnlySpan<byte> field, DabEnsembleInfo ensemble)
        {
            var i = 0;
            while (i + 5 <= field.Length)
            {
                var dscty = field[i + 2] & 0x3F;
                var subChannel = field[i + 3] >> 2;
                var address = ((field[i + 3] & 3) << 8) | field[i + 4];
                if (ensemble.PacketComponents.Count < 128) ensemble.PacketComponents.Add((subChannel, address, dscty));
                i += (field[i + 1] & 1) != 0 ? 7 : 5; // the conditional access field follows when its flag is set
            }
        }

        // FIG 0/21, frequency information: where else the same ensemble (R&M 0000) or the same FM programme (R&M 1000) is on the air
        private static void ParseFrequencies(ReadOnlySpan<byte> field, DabEnsembleInfo ensemble)
        {
            var i = 0;
            while (i + 2 <= field.Length)
            {
                var end = Math.Min(i + 2 + (field[i + 1] & 0x1F), field.Length); // Rfa (11 bits), length of the list (5 bits)
                i += 2;
                while (i + 3 <= end)
                {
                    var id = (field[i] << 8) | field[i + 1];
                    var rm = field[i + 2] >> 4;
                    var next = Math.Min(i + 3 + (field[i + 2] & 7), end);
                    i += 3;
                    if (rm == 0)
                        for (; i + 3 <= next; i += 3)
                        {
                            var khz = 16 * (((field[i] & 7) << 16) | (field[i + 1] << 8) | field[i + 2]);
                            if (khz > 0) ensemble.Frequencies.Add((id, false, khz));
                        }
                    else if (rm == 8)
                        for (; i < next; i++) { if (field[i] is > 0 and < 205) ensemble.Frequencies.Add((id, true, 87500 + 100 * field[i])); }
                    i = next;
                }
                i = end;
            }
        }

        private static void ParseProgrammeType(ReadOnlySpan<byte> field, Dictionary<uint, DabServiceInfo> services)
        {
            var pos = 0;
            while (pos + 4 <= field.Length)
            {
                var sid = (uint)((field[pos] << 8) | field[pos + 1]);
                var language = (field[pos + 2] & 0x20) != 0;
                var coarse = (field[pos + 2] & 0x10) != 0;
                var at = pos + 3 + (language ? 1 : 0);
                if (at >= field.Length) return;
                if (services.TryGetValue(sid, out var svc)) svc.ProgrammeType = field[at] & 0x1F;
                pos = at + 1 + (coarse ? 1 : 0);
            }
        }

        private static void ParseType1(ReadOnlySpan<byte> fig, DabEnsembleInfo ensemble, Dictionary<uint, DabServiceInfo> services)
        {
            if (fig.Length < 1) return;
            var extension = fig[0] & 0x07;
            var charset = fig[0] >> 4;
            var rest = fig.Slice(1);

            switch (extension)
            {
                case 0: // ensemble label: 2-byte EId + 16-byte chars + 2-byte char-flags
                    if (rest.Length >= 20)
                    {
                        var eid = (rest[0] << 8) | rest[1];
                        ensemble.EId = eid;
                        ensemble.Label = DecodeLabel(rest.Slice(2, 16), charset);
                    }
                    break;
                case 1: // programme service label: 2-byte SId + 16-byte chars + 2-byte char-flags
                    if (rest.Length >= 20)
                    {
                        uint sid = (uint)((rest[0] << 8) | rest[1]);
                        if (!services.TryGetValue(sid, out var svc))
                        {
                            svc = new DabServiceInfo { SId = sid };
                            services[sid] = svc;
                        }
                        svc.Label = DecodeLabel(rest.Slice(2, 16), charset);
                    }
                    break;
            }
        }

        // Labels use the same character tables as the dynamic label (EBU Latin unless the FIG says UTF-8 or UCS-2): accented names included.
        private static string DecodeLabel(ReadOnlySpan<byte> chars, int charset)
        {
            var text = DabCharset.ToStringUsingCharset(chars.ToArray(), 0, chars.Length, charset);
            var sb = new StringBuilder(text.Length);
            foreach (var c in text)
                if (c != '\0') sb.Append(char.IsControl(c) ? ' ' : c);
            return sb.ToString().TrimEnd();
        }
    }
}
