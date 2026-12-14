namespace Huiyi
{
    internal sealed class MeetingSpeaker
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public string Role { get; set; }

        public string Label
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Role))
                {
                    return Name + " · " + Role;
                }
                return Name;
            }
        }

        public override string ToString()
        {
            return Label;
        }
    }
}
