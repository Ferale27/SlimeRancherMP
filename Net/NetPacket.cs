using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace SlimeRancherMP.Net
{
    public sealed class NetPacket
    {
        public const int ProtocolVersion = 2;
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
            int bodyLen = 1 + (payload != null ? payload.Length : 0);
            byte[] framed = new byte[4 + bodyLen];
            byte[] lenBytes = BitConverter.GetBytes(bodyLen);
            Buffer.BlockCopy(lenBytes, 0, framed, 0, 4);
            framed[4] = (byte)type;
            if (payload != null && payload.Length > 0)
            {
                Buffer.BlockCopy(payload, 0, framed, 5, payload.Length);
            }
            return framed;
        }
    }

    public sealed class PacketWriter : IDisposable
    {
        private readonly MemoryStream _ms;
        private readonly BinaryWriter _bw;

        public PacketWriter()
        {
            _ms = new MemoryStream(128);
            _bw = new BinaryWriter(_ms, Encoding.UTF8);
        }

        public void WriteByte(byte v) { _bw.Write(v); }
        public void WriteBool(bool v) { _bw.Write(v); }
        public void WriteInt32(int v) { _bw.Write(v); }
        public void WriteInt64(long v) { _bw.Write(v); }
        public void WriteSingle(float v) { _bw.Write(v); }
        public void WriteDouble(double v) { _bw.Write(v); }

        public void WriteString(string v)
        {
            if (v == null) v = string.Empty;
            byte[] bytes = Encoding.UTF8.GetBytes(v);
            _bw.Write((ushort)Math.Min(bytes.Length, ushort.MaxValue));
            if (bytes.Length > 0)
            {
                _bw.Write(bytes, 0, Math.Min(bytes.Length, ushort.MaxValue));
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
            return _ms.ToArray();
        }

        public void Dispose()
        {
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
            _ms = new MemoryStream(data ?? new byte[0]);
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
