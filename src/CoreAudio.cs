using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Huiyi
{
    internal sealed class AudioSource
    {
        public string Id, Name;
        public bool Microphone;
        internal string DefaultId;
        internal LiveFeed Live;
        public override string ToString() { return Name; }
    }

    // These are the Windows Core Audio COM vtables, in SDK method order.
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] internal class DeviceEnumerator { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint mask, out IDeviceCollection devices);
        void GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice device);
        void RegisterEndpointNotificationCallback(IntPtr callback);
        void UnregisterEndpointNotificationCallback(IntPtr callback);
    }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDeviceCollection { void GetCount(out uint count); void Item(uint index, out IDevice device); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDevice
    {
        void Activate(ref Guid iid, uint context, IntPtr activation, out IAudioClient client);
        void OpenPropertyStore(uint mode, out IPropertyStore store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out uint state);
    }
    [StructLayout(LayoutKind.Sequential)] internal struct PropertyKey { internal Guid Format; internal uint Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] internal struct PropertyValue
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(8)] internal IntPtr Pointer;
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropertyValue value);
    }
    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        void Initialize(int mode, uint flags, long duration, long periodicity, IntPtr format, IntPtr session);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int mode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long standard, out long minimum);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, out ICaptureClient client);
    }
    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICaptureClient
    {
        void GetBuffer(out IntPtr bytes, out uint frames, out uint flags, out ulong position, out ulong time);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }
    internal static class CoreAudio
    {
        [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropertyValue value);
        private static void Release(object value) { if (value != null) Marshal.ReleaseComObject(value); }

        public static List<AudioSource> Sources()
        {
            var result = new List<AudioSource> {
                new AudioSource { Name = "电脑播放声 · 默认设备" },
                new AudioSource { Name = "麦克风 · 默认设备", Microphone = true }
            };
            IDeviceEnumerator enumerator = null;
            try
            {
                enumerator = (IDeviceEnumerator)new DeviceEnumerator();
                for (int flow = 0; flow <= 1; flow++)
                {
                    IDevice current = null;
                    try
                    {
                        enumerator.GetDefaultAudioEndpoint(flow, 1, out current);
                        current.GetId(out result[flow].DefaultId);
                    }
                    catch (COMException) { /* A computer can have only a microphone or only playback. */ }
                    finally { Release(current); }
                    IDeviceCollection devices = null;
                    try
                    {
                        enumerator.EnumAudioEndpoints(flow, 1, out devices);
                        uint count;
                        devices.GetCount(out count);
                        for (uint i = 0; i < count; i++)
                        {
                            IDevice device = null;
                            IPropertyStore store = null;
                            try
                            {
                                devices.Item(i, out device);
                                string id;
                                device.GetId(out id);
                                device.OpenPropertyStore(0, out store);
                                var key = new PropertyKey { Format = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Id = 14 };
                                PropertyValue value;
                                store.GetValue(ref key, out value);
                                try
                                {
                                    string name = value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : id;
                                    result.Add(new AudioSource { Id = id, Microphone = flow == 1, Name = (flow == 1 ? "麦克风 · " : "播放声 · ") + name });
                                }
                                finally { PropVariantClear(ref value); }
                            }
                            catch (COMException) { /* Device removed during enumeration. */ }
                            finally { Release(store); Release(device); }
                        }
                    }
                    finally { Release(devices); }
                }
            }
            catch (COMException) { /* The default endpoints can be resolved again at start. */ }
            finally { Release(enumerator); }
            return result;
        }

        // All WASAPI interfaces are opened, used and released on this capture thread.
        public static void Capture(AudioSource source, Action<byte[]> frame, Action gap, Action ready, CancellationToken stop)
        {
            PcmConverter converter = null;
            ReadDevice(source, format => converter = PcmConverter.FromWaveFormat(format, frame),
                (samples, frames, flags, timestamp) => converter.Push(samples, frames),
                () => { converter.Flush(); gap(); }, ready, stop);
            if (converter != null) converter.Flush();
        }

        internal static void CaptureWave(AudioSource source, Action<WaveFormat> configure, AudioPacketSink sink, Action ready, CancellationToken stop)
        {
            ReadDevice(source, format => configure(WaveFormat.FromDevice(format)), sink, null, ready, stop);
        }

        private static void ReadDevice(AudioSource source, Action<IntPtr> configure, AudioPacketSink sink, Action gap, Action ready, CancellationToken stop)
        {
            IDeviceEnumerator enumerator = null;
            IDevice device = null;
            IAudioClient client = null;
            ICaptureClient capture = null;
            IntPtr format = IntPtr.Zero;
            bool started = false;
            int pause = source.Live == null ? SpeechGate.PauseMilliseconds : source.Live.PauseMilliseconds;
            try
            {
                stop.ThrowIfCancellationRequested();
                enumerator = (IDeviceEnumerator)new DeviceEnumerator();
                if (source.Id == null) enumerator.GetDefaultAudioEndpoint(source.Microphone ? 1 : 0, 1, out device);
                else enumerator.GetDevice(source.Id, out device);
                var clientId = typeof(IAudioClient).GUID;
                device.Activate(ref clientId, 23, IntPtr.Zero, out client);
                client.GetMixFormat(out format);
                int blockAlign = (ushort)Marshal.ReadInt16(format, 12);
                configure(format);
                const uint loopback = 0x00020000;
                client.Initialize(0, source.Microphone ? 0u : loopback, 1000000, 0, format, IntPtr.Zero);
                var captureId = typeof(ICaptureClient).GUID;
                client.GetService(ref captureId, out capture);
                client.Start();
                started = true;
                ready();
                var idle = Stopwatch.StartNew();
                byte[] packet = new byte[0];
                while (!stop.IsCancellationRequested)
                {
                    uint size;
                    capture.GetNextPacketSize(out size);
                    if (size == 0)
                    {
                        // A loopback endpoint can stop emitting packets when playback stops.
                        if (gap != null && idle.ElapsedMilliseconds >= pause) { gap(); idle.Restart(); }
                        stop.WaitHandle.WaitOne(8);
                        continue;
                    }
                    idle.Restart();
                    IntPtr data;
                    uint frames, flags;
                    ulong position, time;
                    capture.GetBuffer(out data, out frames, out flags, out position, out time);
                    try
                    {
                        int length = checked((int)frames * blockAlign);
                        if (packet.Length < length) packet = new byte[length];
                        if (data == IntPtr.Zero) flags |= 2;
                        if ((flags & 2) != 0) Array.Clear(packet, 0, length);
                        else Marshal.Copy(data, packet, 0, length);
                    }
                    finally { capture.ReleaseBuffer(frames); }
                    if (frames > 0) sink(packet, (int)frames, flags, time);
                }
            }
            catch (COMException ex)
            {
                throw new MeetingError((source.Microphone ? "无法读取麦克风。请确认设备可用，并已允许桌面应用访问麦克风。" : "无法读取播放设备。请选择会议实际使用的耳机或扬声器。") + "  0x" + ex.ErrorCode.ToString("X8"));
            }
            finally
            {
                if (started) { try { client.Stop(); } catch (COMException) { } }
                if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
                Release(capture); Release(client); Release(device); Release(enumerator);
            }
        }
    }
}
