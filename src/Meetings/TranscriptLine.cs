namespace Huiyi
{
    internal sealed class TranscriptLine
    {
        internal MeetingTurn Turn;

        internal string Speaker;
        internal string Pending;

        public string Caption
        {
            get
            {
                return Turn.TimeLabel + "  " + Speaker + (Turn.Overlap ? "  ·  同时发言" : "")
                    + (string.IsNullOrEmpty(Pending) ? "" : "  ·  待回听  " + Pending);
            }
        }

        public string Text
        {
            get
            {
                return Turn.Text;
            }
        }

        public override string ToString()
        {
            return Caption;
        }
    }
}
