using System.Collections.Generic;
using System.Linq;

namespace Huiyi
{
    internal sealed class MinutesLine
    {
        internal MinuteItem Item;

        internal List<TranscriptLine> Evidence;
        public List<DocumentNote> Documents { get { return Item.Documents; } }

        public string Heading
        {
            get
            {
                if (!string.IsNullOrEmpty(Item.Section))
                    return Item.Section + (string.IsNullOrEmpty(Item.Subsection) ? "" : " / " + Item.Subsection) + " / " + Item.Label
                        + "　" + MeetingMinutes.TimeRanges(Evidence.Select(line => line.Turn));
                return MeetingMinutes.Heading(Item.Category) + "  ·  " + string.Join("、", Evidence.Select((TranscriptLine line) => line.Turn.TimeLabel));
            }
        }

        public string Text
        {
            get
            {
                return MeetingMinutes.Describe(Item);
            }
        }
    }
}
