using System.Collections.Generic;

namespace Huiyi
{
    internal sealed class MinuteItem
    {
        public string Section { get; set; }
        public string Subsection { get; set; }
        public string Label { get; set; }
        public string Category { get; set; }

        public string Text { get; set; }

        public string Owner { get; set; }

        public string Due { get; set; }

        public List<string> Sources { get; set; }
        public List<DocumentNote> Documents { get; set; }
    }
}
