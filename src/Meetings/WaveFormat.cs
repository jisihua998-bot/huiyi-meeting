using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Huiyi
{
    internal sealed class WaveFormat
    {
        internal readonly byte[] Header;

        internal readonly int Rate;

        internal readonly int BlockAlign;

        internal readonly byte Silence;

        internal readonly bool Floating;

        internal WaveFormat(byte[] header)
        {
            if (header.Length < 16)
            {
                throw new InvalidDataException("录音采样格式不完整。");
            }
            Header = header;
            ushort num = BitConverter.ToUInt16(header, 0);
            ushort num2 = BitConverter.ToUInt16(header, 14);
            if (num == 65534 && header.Length >= 40)
            {
                num = BitConverter.ToUInt16(header, 24);
            }
            Rate = BitConverter.ToInt32(header, 4);
            BlockAlign = BitConverter.ToUInt16(header, 12);
            if ((num != 1 && num != 3) || Rate <= 0 || Rate > 384000 || BlockAlign <= 0)
            {
                throw new MeetingError("此音频设备的录音格式暂不支持。");
            }
            Floating = num == 3;
            Silence = (byte)((num == 1 && num2 == 8) ? 128 : 0);
        }

        internal static WaveFormat FromDevice(IntPtr pointer)
        {
            ushort num = (ushort)Marshal.ReadInt16(pointer, 16);
            if (num > 1024)
            {
                throw new MeetingError("音频设备返回了无效的采样格式。");
            }
            int num2 = 18 + num;
            if (Marshal.ReadInt16(pointer, 0) == 1 && num == 0)
            {
                num2 = 16;
            }
            byte[] array = new byte[num2];
            Marshal.Copy(pointer, array, 0, num2);
            return new WaveFormat(array);
        }
    }
}
