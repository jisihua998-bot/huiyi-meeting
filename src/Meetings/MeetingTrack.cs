namespace Huiyi
{
    internal sealed class MeetingTrack
    {
        public string Id { get; set; }

        public string Label { get; set; }

        public bool Personal { get; set; }

        public string Error { get; set; }

        public override string ToString()
        {
            return Label;
        }
    }
}
