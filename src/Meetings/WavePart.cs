using System;
using System.IO;
using System.Text;

namespace Huiyi
{
    internal sealed class WavePart : IDisposable
    {
        private readonly FileStream stream;

        private readonly BinaryWriter writer;

        private readonly long lengthField;

        private readonly long sampleCountField;

        private readonly WaveFormat format;

        private uint dataLength;

        internal WavePart(string path, WaveFormat format)
        {
            this.format = format;
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
            writer = new BinaryWriter(stream, Encoding.ASCII);
            try
            {
                Tag("RIFF");
                writer.Write(0u);
                Tag("WAVE");
                Tag("fmt ");
                writer.Write((uint)format.Header.Length);
                writer.Write(format.Header);
                if (format.Header.Length % 2 != 0)
                {
                    writer.Write((byte)0);
                }
                if (format.Floating)
                {
                    Tag("fact");
                    writer.Write(4u);
                    sampleCountField = stream.Position;
                    writer.Write(0u);
                }
                Tag("data");
                lengthField = stream.Position;
                writer.Write(0u);
                Checkpoint();
            }
            catch
            {
                writer.Dispose();
                throw;
            }
        }

        private void Tag(string tag)
        {
            writer.Write(Encoding.ASCII.GetBytes(tag));
        }

        internal void Write(byte[] samples, int offset, int bytes)
        {
            if (samples == null && format.Silence == 0)
            {
                long num = stream.Position + bytes;
                stream.SetLength(num);
                stream.Position = num;
            }
            else if (samples == null)
            {
                byte[] array = new byte[Math.Min(bytes, 65536)];
                for (int i = 0; i < array.Length; i++)
                {
                    array[i] = format.Silence;
                }
                for (int num2 = bytes; num2 > 0; num2 -= Math.Min(num2, array.Length))
                {
                    writer.Write(array, 0, Math.Min(num2, array.Length));
                }
            }
            else
            {
                writer.Write(samples, offset, bytes);
            }
            dataLength += (uint)bytes;
        }

        internal void Checkpoint()
        {
            long position = stream.Position;
            stream.Position = 4L;
            writer.Write((uint)(position - 8 + (dataLength & 1)));
            if (sampleCountField > 0)
            {
                stream.Position = sampleCountField;
                writer.Write(dataLength / (uint)format.BlockAlign);
            }
            stream.Position = lengthField;
            writer.Write(dataLength);
            stream.Position = position;
            writer.Flush();
        }

        public void Dispose()
        {
            try
            {
                Checkpoint();
                if ((dataLength & 1u) != 0)
                {
                    writer.Write((byte)0);
                }
                writer.Flush();
                stream.Flush(true);
            }
            finally
            {
                writer.Dispose();
            }
        }

        internal static double Duration(string path, bool repair)
        {
            using (FileStream fileStream = new FileStream(path, FileMode.Open, (!repair) ? FileAccess.Read : FileAccess.ReadWrite, FileShare.Read))
            {
                using (BinaryReader binaryReader = new BinaryReader(fileStream, Encoding.ASCII, true))
                {
                    if (ReadTag(binaryReader) != "RIFF")
                    {
                        throw new InvalidDataException("无法识别录音格式。请检查录音文件是否完整。");
                    }
                    binaryReader.ReadUInt32();
                    if (ReadTag(binaryReader) != "WAVE")
                    {
                        throw new InvalidDataException("录音文件头损坏。");
                    }
                    WaveFormat waveFormat = null;
                    long num = 0L;
                    while (fileStream.Position + 8 <= fileStream.Length)
                    {
                        string text = ReadTag(binaryReader);
                        uint num2 = binaryReader.ReadUInt32();
                        long position = fileStream.Position;
                        if (text == "fmt " && num2 >= 16 && num2 <= 1042)
                        {
                            waveFormat = new WaveFormat(binaryReader.ReadBytes((int)num2));
                        }
                        if (text == "fact" && num2 >= 4)
                        {
                            num = position;
                        }
                        if (text == "data" && waveFormat != null)
                        {
                            long num3 = fileStream.Length - position;
                            long num4 = Math.Min(num3, num2);
                            if (repair && num3 > num2 && (num2 % 2 != 1 || num3 != num2 + 1))
                            {
                                num4 = num3;
                            }
                            num4 -= num4 % waveFormat.BlockAlign;
                            if (repair && num4 != num2)
                            {
                                using (BinaryWriter binaryWriter = new BinaryWriter(fileStream, Encoding.ASCII, true))
                                {
                                    fileStream.SetLength(position + num4 + (num4 & 1));
                                    fileStream.Position = 4L;
                                    binaryWriter.Write((uint)(fileStream.Length - 8));
                                    if (num > 0)
                                    {
                                        fileStream.Position = num;
                                        binaryWriter.Write((uint)(num4 / waveFormat.BlockAlign));
                                    }
                                    fileStream.Position = position - 4;
                                    binaryWriter.Write((uint)num4);
                                    binaryWriter.Flush();
                                    fileStream.Flush(true);
                                }
                            }
                            return 1000.0 * (double)num4 / (double)waveFormat.BlockAlign / (double)waveFormat.Rate;
                        }
                        fileStream.Position = position + num2 + (num2 & 1);
                    }
                    throw new InvalidDataException("录音文件缺少采样数据。");
                }
            }
        }

        private static string ReadTag(BinaryReader reader)
        {
            return Encoding.ASCII.GetString(reader.ReadBytes(4));
        }
    }
}
