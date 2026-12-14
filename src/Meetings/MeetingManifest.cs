using System.Collections.Generic;

namespace Huiyi
{
    internal sealed class MeetingManifest
    {
        public int Version { get; set; }

        public string Title { get; set; }

        public string Started { get; set; }

        public long DurationMs { get; set; }

        public bool Finalized { get; set; }

        public bool Recovered { get; set; }

        public List<MeetingTrack> Tracks { get; set; }
    }
}
