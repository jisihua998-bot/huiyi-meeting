namespace Huiyi
{
    internal sealed class MeetingTurn
    {
        public string Id { get; set; }

        public string Track { get; set; }

        public string Speaker { get; set; }

        public string Text { get; set; }
        public string RawText { get; set; }
        public string PriorText { get; set; }
        public string RawSpeaker { get; set; }
        public bool ManuallyConfirmed { get; set; }

        internal MeetingTurn Copy() { return (MeetingTurn)MemberwiseClone(); }

        public long StartMs { get; set; }

        public long EndMs { get; set; }

        public bool Overlap { get; set; }

        public string TimeLabel
        {
            get
            {
                return MeetingFiles.Time(StartMs);
            }
        }
    }
}
