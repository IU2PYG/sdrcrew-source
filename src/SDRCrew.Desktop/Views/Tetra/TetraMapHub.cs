using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Desktop.Views.Tetra
{
    /// <summary>The TETRA positions the TETRA tab has heard, shared with the general map (which draws them as one more layer, without trails).</summary>
    public static class TetraMapHub
    {
        private static IReadOnlyList<TetraMapItem> _items = Array.Empty<TetraMapItem>();
        public static IReadOnlyList<TetraMapItem> Items => _items;
        public static int Version { get; private set; }
        public static int Count => _items.Count;

        public static void Publish(IEnumerable<TetraMapItem> items) { _items = items.ToList(); Version++; }
    }
}
