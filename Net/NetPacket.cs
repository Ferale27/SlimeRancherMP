using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace SlimeRancherMP.Net
{
    public sealed class NetPacket
    {
        public const int ProtocolVersion = 3;
        public const int MaxPacketBytes = 16 * 1024 * 1024; // 16 MB guard for full WorldSaveData

        public PacketType Type;
        public int SenderPeerId;
        public byte[] Payload;

        public NetPacket(PacketType type, int senderPeerId, byte[] payload)
        {
            Type = type;
            SenderPeerId = senderPeerId;
            Payload = payload ?? new byte[0];
        }

        public static byte[] Frame(PacketType type, byte[] payload)
        {
            int payloadLen = payload != null ? payload.Length : 0;
            return Frame(type, payload, payloadLen);
        }

        public static byte[] Frame(PacketType type, byte[] payload, int payloadLen)
        {
            int bodyLen = 1 + payloadLen;
            byte[] framed = new byte[4 + bodyLen];
            framed[0] = (byte)(bodyLen & 0xFF);
            framed[1] = (byte)((bodyLen >> 8) & 0xFF);
            framed[2] = (byte)((bodyLen >> 16) & 0xFF);
            framed[3] = (byte)((bodyLen >> 24) & 0xFF);
            framed[4] = (byte)type;
            if (payload != null && payloadLen > 0)
            {
                Buffer.BlockCopy(payload, 0, framed, 5, payloadLen);
            }
            return framed;
        }
    }

    /// <summary>
    /// Pooled binary writer for network packets to reduce GC allocations on 15-20 Hz updates.
    /// Use with 'using (PacketWriter pw = PacketWriter.Rent())' or 'new PacketWriter()'.
    /// </summary>
    public sealed class PacketWriter : IDisposable
    {
        private static readonly Stack<PacketWriter> _pool = new Stack<PacketWriter>(16);
        private static readonly object _poolLock = new object();

        private readonly MemoryStream _ms;
        private readonly BinaryWriter _bw;
        private readonly byte[] _stringScratch = new byte[512];
        private bool _pooled;

        public PacketWriter()
        {
            _ms = new MemoryStream(256);
            _bw = new BinaryWriter(_ms, Encoding.UTF8);
            _pooled = false;
        }

        public static PacketWriter Rent()
        {
            PacketWriter pw = null;
            lock (_poolLock)
            {
                if (_pool.Count > 0)
                {
                    pw = _pool.Pop();
                }
            }
            if (pw == null)
            {
                pw = new PacketWriter();
            }
            pw.Reset();
            pw._pooled = true;
            return pw;
        }

        public void Reset()
        {
            _bw.Flush();
            _ms.Position = 0;
            _ms.SetLength(0);
        }

        public void WriteByte(byte v) { _bw.Write(v); }
        public void WriteBool(bool v) { _bw.Write(v); }
        public void WriteInt32(int v) { _bw.Write(v); }
        public void WriteInt64(long v) { _bw.Write(v); }
        public void WriteSingle(float v) { _bw.Write(v); }
        public void WriteDouble(double v) { _bw.Write(v); }

        public void WriteString(string v)
        {
            if (string.IsNullOrEmpty(v))
            {
                _bw.Write((ushort)0);
                return;
            }

            int maxBytes = Encoding.UTF8.GetMaxByteCount(v.Length);
            if (maxBytes <= _stringScratch.Length)
            {
                int count = Encoding.UTF8.GetBytes(v, 0, v.Length, _stringScratch, 0);
                ushort clamped = (ushort)Math.Min(count, ushort.MaxValue);
                _bw.Write(clamped);
                if (clamped > 0) _bw.Write(_stringScratch, 0, clamped);
            }
            else
            {
                byte[] bytes = Encoding.UTF8.GetBytes(v);
                ushort clamped = (ushort)Math.Min(bytes.Length, ushort.MaxValue);
                _bw.Write(clamped);
                if (clamped > 0) _bw.Write(bytes, 0, clamped);
            }
        }

        public void WriteVector3(Vector3 v)
        {
            _bw.Write(v.x);
            _bw.Write(v.y);
            _bw.Write(v.z);
        }

        public void WriteQuaternion(Quaternion q)
        {
            _bw.Write(q.x);
            _bw.Write(q.y);
            _bw.Write(q.z);
            _bw.Write(q.w);
        }

        public void WriteBytes(byte[] data)
        {
            int len = data != null ? data.Length : 0;
            _bw.Write(len);
            if (len > 0) _bw.Write(data, 0, len);
        }

        public byte[] ToArray()
        {
            _bw.Flush();
            int len = (int)_ms.Length;
            byte[] result = new byte[len];
            if (len > 0)
            {
                Buffer.BlockCopy(_ms.GetBuffer(), 0, result, 0, len);
            }
            return result;
        }

        public void Dispose()
        {
            if (_pooled)
            {
                _pooled = false;
                if (_ms.Capacity <= 65536)
                {
                    lock (_poolLock)
                    {
                        if (_pool.Count < 32)
                        {
                            _pool.Push(this);
                            return;
                        }
                    }
                }
            }
            _bw.Close();
            _ms.Dispose();
        }
    }

    public sealed class PacketReader : IDisposable
    {
        private readonly MemoryStream _ms;
        private readonly BinaryReader _br;

        public PacketReader(byte[] data)
        {
            _ms = new MemoryStream(data ?? new byte[0], false);
            _br = new BinaryReader(_ms, Encoding.UTF8);
        }

        public bool HasBytes(int count)
        {
            return (_ms.Length - _ms.Position) >= count;
        }

        public byte ReadByte() { return _br.ReadByte(); }
        public bool ReadBool() { return _br.ReadBoolean(); }
        public int ReadInt32() { return _br.ReadInt32(); }
        public long ReadInt64() { return _br.ReadInt64(); }
        public float ReadSingle() { return _br.ReadSingle(); }
        public double ReadDouble() { return _br.ReadDouble(); }

        public string ReadString()
        {
            ushort len = _br.ReadUInt16();
            if (len == 0) return string.Empty;
            byte[] bytes = _br.ReadBytes(len);
            return Encoding.UTF8.GetString(bytes);
        }

        public Vector3 ReadVector3()
        {
            float x = _br.ReadSingle();
            float y = _br.ReadSingle();
            float z = _br.ReadSingle();
            return new Vector3(x, y, z);
        }

        public Quaternion ReadQuaternion()
        {
            float x = _br.ReadSingle();
            float y = _br.ReadSingle();
            float z = _br.ReadSingle();
            float w = _br.ReadSingle();
            return new Quaternion(x, y, z, w);
        }

        public byte[] ReadBytes()
        {
            int len = _br.ReadInt32();
            if (len <= 0) return new byte[0];
            return _br.ReadBytes(len);
        }

        public void Dispose()
        {
            _br.Close();
            _ms.Dispose();
        }
    }
}
