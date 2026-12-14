using System;

namespace Huiyi
{
    internal sealed class MeetingEntry
    {
        internal string Folder;

        internal MeetingManifest Manifest;

        public string Label
        {
            get
            {
                DateTimeOffset result;
                if (!DateTimeOffset.TryParse(Manifest.Started, out result))
                {
                    return Manifest.Title;
                }
                return result.ToString("yyyy-MM-dd HH:mm") + "  " + Manifest.Title;
            }
        }

        public override string ToString()
        {
            return Label;
        }
    }
}
