using System;
using System.Threading;

namespace Huiyi
{
    internal delegate void WaveCapture(AudioSource source, Action<WaveFormat> configure, AudioPacketSink packet, Action ready, CancellationToken stop);
}
