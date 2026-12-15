using System.Collections.Generic;

namespace SDRCrew.Web.Services.Dab
{
    // One in-progress or completed MOT object (ETSI TS 101 756 clause 5.1 / EN 301 234), reached
    // via X-PAD data groups type 3 (header) and type 4 (body segments). Ported from dab-cmdline's
    // mot-object.cpp - body segments can arrive out of order (hence the segment-number-keyed map)
    // and completeness is only known once a segment arrives with lastFlag set, giving the total
    // segment count.
    public class DabMotObject
    {
        private readonly Dictionary<int, byte[]> _segments = new();
        private int _numSegments = -1;
        private int _segmentSize = -1;

        public ushort TransportId { get; }
        public int HeaderSize { get; }
        public int BodySize { get; }
        public int ContentType { get; }
        public int ContentSubType { get; }
        public string Name { get; }
        public bool IsComplete { get; private set; }
        public byte[]? CompleteBytes { get; private set; }

        public DabMotObject(ushort transportId, byte[] headerSegment)
        {
            TransportId = transportId;
            HeaderSize = ((headerSegment[3] & 0x0F) << 9) | (headerSegment[4] << 1) | ((headerSegment[5] >> 7) & 0x01);
            BodySize = (headerSegment[0] << 20) | (headerSegment[1] << 12) | (headerSegment[2] << 4) | ((headerSegment[3] & 0xF0) >> 4);
            ContentType = (headerSegment[5] >> 1) & 0x3F;
            ContentSubType = ((headerSegment[5] & 0x01) << 8) | headerSegment[6];

            // Walk the header's extension parameters (clause 6.2) looking for paramId 12
            // (ContentName) - the only one this project currently has any use for.
            var name = "";
            var pointer = 7;
            while (pointer < HeaderSize && pointer < headerSegment.Length)
            {
                var pli = (headerSegment[pointer] & 0xC0) >> 6;
                var paramId = headerSegment[pointer] & 0x3F;
                switch (pli)
                {
                    case 0: pointer += 1; break;
                    case 1: pointer += 2; break;
                    case 2: pointer += 5; break;
                    default: // 3
                        int length;
                        if (pointer + 1 >= headerSegment.Length) { pointer = HeaderSize; break; }
                        if ((headerSegment[pointer + 1] & 0x80) != 0)
                        {
                            if (pointer + 2 >= headerSegment.Length) { pointer = HeaderSize; break; }
                            length = ((headerSegment[pointer + 1] & 0x7F) << 8) | headerSegment[pointer + 2];
                            pointer += 3;
                        }
                        else
                        {
                            length = headerSegment[pointer + 1] & 0x7F;
                            pointer += 2;
                        }
                        if (paramId == 12 && length > 1 && pointer + length - 1 <= headerSegment.Length)
                            name = System.Text.Encoding.ASCII.GetString(headerSegment, pointer + 1, length - 1);
                        pointer += length;
                        break;
                }
            }
            Name = name;
        }

        // segmentNumber/segmentSize/lastFlag as parsed by DabPadHandler from the type-4 data
        // group's own header (clause 5.1.2) - the size of the LAST segment may legitimately
        // differ from all the others, so it's only ever trusted from a non-last segment.
        public void AddBodySegment(byte[] body, int offset, int segmentNumber, int segmentSize, bool lastFlag)
        {
            if (segmentNumber < 0 || segmentNumber >= 8192 || _segments.ContainsKey(segmentNumber)) return;
            if (!lastFlag && _segmentSize == -1) _segmentSize = segmentSize;

            var segment = new byte[segmentSize];
            System.Array.Copy(body, offset, segment, 0, segmentSize);
            _segments[segmentNumber] = segment;
            if (lastFlag) _numSegments = segmentNumber + 1;
            if (_numSegments == -1) return;

            for (var i = 0; i < _numSegments; i++)
                if (!_segments.ContainsKey(i)) return;

            using var ms = new System.IO.MemoryStream();
            for (var i = 0; i < _numSegments; i++) ms.Write(_segments[i], 0, _segments[i].Length);
            CompleteBytes = ms.ToArray();
            IsComplete = true;
        }
    }
}
