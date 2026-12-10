using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace SlimeRancherMP.Net
{
    public sealed class NetPacket
    {
        public const int ProtocolVersion = 4;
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

        public const float PosQuantStep = 0.0025f; // 2.5 mm resolution, covers +/-81.9175 m per axis
        public const float PosQuantInvStep = 400f;
        public const float QuatMaxComp = 0.70710678f;
        private const float QuatInvRange = 1023f / (2f * QuatMaxComp);
        public const float QuatDecodeStep = (2f * QuatMaxComp) / 1023f;

        public int Length
        {
            get
            {
                _bw.Flush();
                return (int)_ms.Length;
            }
        }

        public void WriteByte(byte v) { _bw.Write(v); }
        public void WriteSByte(sbyte v) { _bw.Write(v); }
        public void WriteBool(bool v) { _bw.Write(v); }
        public void WriteInt16(short v) { _bw.Write(v); }
        public void WriteUInt16(ushort v) { _bw.Write(v); }
        public void WriteInt32(int v) { _bw.Write(v); }
        public void WriteUInt32(uint v) { _bw.Write(v); }
        public void WriteInt64(long v) { _bw.Write(v); }
        public void WriteSingle(float v) { _bw.Write(v); }
        public void WriteDouble(double v) { _bw.Write(v); }

        public void WriteVarUInt64(ulong v)
        {
            while (v >= 0x80UL)
            {
                _bw.Write((byte)((v & 0x7FUL) | 0x80UL));
                v >>= 7;
            }
            _bw.Write((byte)v);
        }

        public static int GetVarUInt64Size(ulong v)
        {
            int n = 1;
            while (v >= 0x80UL)
            {
                v >>= 7;
                n++;
            }
            return n;
        }

        public void WriteQuantizedOffset(Vector3 pos, Vector3 origin)
        {
            short dx = (short)Mathf.Clamp(Mathf.RoundToInt((pos.x - origin.x) * PosQuantInvStep), -32767, 32767);
            short dy = (short)Mathf.Clamp(Mathf.RoundToInt((pos.y - origin.y) * PosQuantInvStep), -32767, 32767);
            short dz = (short)Mathf.Clamp(Mathf.RoundToInt((pos.z - origin.z) * PosQuantInvStep), -32767, 32767);
            _bw.Write(dx);
            _bw.Write(dy);
            _bw.Write(dz);
        }

        public void WriteCompressedQuaternion(Quaternion q)
        {
            float sqr = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (sqr < 1e-8f)
            {
                q = Quaternion.identity;
            }
            else if (Mathf.Abs(sqr - 1f) > 1e-4f)
            {
                float inv = 1f / Mathf.Sqrt(sqr);
                q.x *= inv;
                q.y *= inv;
                q.z *= inv;
                q.w *= inv;
            }

            float ax = Mathf.Abs(q.x);
            float ay = Mathf.Abs(q.y);
            float az = Mathf.Abs(q.z);
            float aw = Mathf.Abs(q.w);
            uint maxIdx = 3;
            float maxVal = aw;
            if (ax > maxVal) { maxVal = ax; maxIdx = 0; }
            if (ay > maxVal) { maxVal = ay; maxIdx = 1; }
            if (az > maxVal) { maxVal = az; maxIdx = 2; }

            float sign = 1f;
            if (maxIdx == 0 && q.x < 0f) sign = -1f;
            else if (maxIdx == 1 && q.y < 0f) sign = -1f;
            else if (maxIdx == 2 && q.z < 0f) sign = -1f;
            else if (maxIdx == 3 && q.w < 0f) sign = -1f;

            float c0, c1, c2;
            if (maxIdx == 0) { c0 = q.y * sign; c1 = q.z * sign; c2 = q.w * sign; }
            else if (maxIdx == 1) { c0 = q.x * sign; c1 = q.z * sign; c2 = q.w * sign; }
            else if (maxIdx == 2) { c0 = q.x * sign; c1 = q.y * sign; c2 = q.w * sign; }
            else { c0 = q.x * sign; c1 = q.y * sign; c2 = q.z * sign; }

            uint q0 = (uint)Mathf.Clamp(Mathf.RoundToInt((c0 + QuatMaxComp) * QuatInvRange), 0, 1023);
            uint q1 = (uint)Mathf.Clamp(Mathf.RoundToInt((c1 + QuatMaxComp) * QuatInvRange), 0, 1023);
            uint q2 = (uint)Mathf.Clamp(Mathf.RoundToInt((c2 + QuatMaxComp) * QuatInvRange), 0, 1023);

            uint packed = (maxIdx << 30) | (q0 << 20) | (q1 << 10) | q2;
            _bw.Write(packed);
        }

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
            else if (_ms.CanWrite == false)
            {
                return;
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
        public sbyte ReadSByte() { return _br.ReadSByte(); }
        public bool ReadBool() { return _br.ReadBoolean(); }
        public short ReadInt16() { return _br.ReadInt16(); }
        public ushort ReadUInt16() { return _br.ReadUInt16(); }
        public int ReadInt32() { return _br.ReadInt32(); }
        public uint ReadUInt32() { return _br.ReadUInt32(); }
        public long ReadInt64() { return _br.ReadInt64(); }
        public float ReadSingle() { return _br.ReadSingle(); }
        public double ReadDouble() { return _br.ReadDouble(); }

        public ulong ReadVarUInt64()
        {
            ulong result = 0UL;
            int shift = 0;
            while (shift < 64)
            {
                byte b = _br.ReadByte();
                result |= ((ulong)(b & 0x7F)) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            return result;
        }

        public Vector3 ReadQuantizedOffset(Vector3 origin)
        {
            short dx = _br.ReadInt16();
            short dy = _br.ReadInt16();
            short dz = _br.ReadInt16();
            return new Vector3(
                origin.x + dx * PacketWriter.PosQuantStep,
                origin.y + dy * PacketWriter.PosQuantStep,
                origin.z + dz * PacketWriter.PosQuantStep);
        }

        public Quaternion ReadCompressedQuaternion()
        {
            uint packed = _br.ReadUInt32();
            uint maxIdx = (packed >> 30) & 3U;
            float c0 = ((packed >> 20) & 1023U) * PacketWriter.QuatDecodeStep - PacketWriter.QuatMaxComp;
            float c1 = ((packed >> 10) & 1023U) * PacketWriter.QuatDecodeStep - PacketWriter.QuatMaxComp;
            float c2 = (packed & 1023U) * PacketWriter.QuatDecodeStep - PacketWriter.QuatMaxComp;
            float sq = 1f - (c0 * c0 + c1 * c1 + c2 * c2);
            float d = sq > 0f ? Mathf.Sqrt(sq) : 0f;
            if (maxIdx == 0) return new Quaternion(d, c0, c1, c2);
            if (maxIdx == 1) return new Quaternion(c0, d, c1, c2);
            if (maxIdx == 2) return new Quaternion(c0, c1, d, c2);
            return new Quaternion(c0, c1, c2, d);
        }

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
            long remaining = _ms.Length - _ms.Position;
            if (len > NetPacket.MaxPacketBytes || len > remaining)
            {
                throw new EndOfStreamException("Invalid byte array length in packet: " + len);
            }
            return _br.ReadBytes(len);
        }

        public void Dispose()
        {
            _br.Close();
            _ms.Dispose();
        }
    }
}
