using System.Diagnostics;

namespace Huiyi
{
    internal static class MeetingClock
    {
        internal static long Now
        {
            get
            {
                return (long)((double)Stopwatch.GetTimestamp() * (10000000.0 / (double)Stopwatch.Frequency));
            }
        }
    }
}
