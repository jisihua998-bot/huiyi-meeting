using System.Collections.Generic;

namespace Huiyi
{
    // The same outline is requested at extraction, consolidation and final fact checking.
    internal sealed class MinutesOutline
    {
        public string Title { get; set; }
        public string Overview { get; set; }
        public List<MinuteItem> Items { get; set; }
        internal int SkippedNotes;

        internal MinutesOutline() { Items = new List<MinuteItem>(); }
    }
}
