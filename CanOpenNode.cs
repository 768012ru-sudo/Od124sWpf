using System;
using System.Linq;

namespace Od124sWpf
{
    public class CanOpenException : Exception
    {
        public CanOpenException(string message) : base(message) { }
    }

    public sealed class CanOpenNode
    {
        private readonly WaveshareCanA _adapter;

        public byte NodeId { get; private set; }
        public uint TxSdo { get { return (uint)(0x600 + NodeId); } }
        public uint RxSdo { get { return (uint)(0x580 + NodeId); } }

        public CanOpenNode(WaveshareCanA adapter, byte nodeId)
        {
            _adapter = adapter;
            NodeId = nodeId;
        }

        private CanFrame WaitSdoResponse(ushort index, byte sub, int timeoutMs)
        {
            long deadline = Environment.TickCount + timeoutMs;
            while (Environment.TickCount - deadline < 0)
            {
                var frame = _adapter.RecvFrame(50);
                if (frame == null) continue;
                if (frame.Id != RxSdo || frame.Data == null || frame.Data.Length != 8) continue;
                if (frame.Data[1] != (byte)(index & 0xFF)) continue;
                if (frame.Data[2] != (byte)(index >> 8)) continue;
                if (frame.Data[3] != sub) continue;
                return frame;
            }
            return null;
        }

        public void SdoWrite(ushort index, byte sub, int value, int size)
        {
            byte cmd;
            switch (size)
            {
                case 1: cmd = 0x2F; break;
                case 2: cmd = 0x2B; break;
                case 4: cmd = 0x23; break;
                default: throw new ArgumentException("size must be 1, 2 or 4");
            }

            byte[] raw = BitConverter.GetBytes(value);
            var payload = new byte[8];
            payload[0] = cmd;
            payload[1] = (byte)(index & 0xFF);
            payload[2] = (byte)(index >> 8);
            payload[3] = sub;
            Buffer.BlockCopy(raw, 0, payload, 4, size);

            _adapter.SendFrame(TxSdo, payload);

            var resp = WaitSdoResponse(index, sub, 500);
            if (resp == null)
                throw new TimeoutException(string.Format("SDO write timeout 0x{0:X4}:{1:X2}", index, sub));
            if (resp.Data[0] == 0x80)
            {
                uint abort = BitConverter.ToUInt32(resp.Data, 4);
                throw new CanOpenException(string.Format("SDO abort 0x{0:X4}:{1:X2}, code=0x{2:X8}", index, sub, abort));
            }
        }

        public byte[] SdoRead(ushort index, byte sub, int timeoutMs = 500)
        {
            var req = new byte[8];
            req[0] = 0x40;
            req[1] = (byte)(index & 0xFF);
            req[2] = (byte)(index >> 8);
            req[3] = sub;

            _adapter.SendFrame(TxSdo, req);

            var resp = WaitSdoResponse(index, sub, timeoutMs);
            if (resp == null)
                throw new TimeoutException(string.Format("SDO read timeout 0x{0:X4}:{1:X2}", index, sub));
            if (resp.Data[0] == 0x80)
            {
                uint abort = BitConverter.ToUInt32(resp.Data, 4);
                throw new CanOpenException(string.Format("SDO abort 0x{0:X4}:{1:X2}, code=0x{2:X8}", index, sub, abort));
            }

            byte cmd = resp.Data[0];
            if ((cmd & 0x43) == 0x43)
            {
                int n = (cmd >> 2) & 0x03;
                int size = 4 - n;
                return resp.Data.Skip(4).Take(size).ToArray();
            }
            return resp.Data.Skip(4).Take(4).ToArray();
        }

        public void WriteU8(ushort index, byte sub, byte value) { SdoWrite(index, sub, value, 1); }
        public void WriteU16(ushort index, byte sub, ushort value) { SdoWrite(index, sub, value, 2); }
        public void WriteU32(ushort index, byte sub, uint value) { SdoWrite(index, sub, unchecked((int)value), 4); }
        public void WriteI32(ushort index, byte sub, int value) { SdoWrite(index, sub, value, 4); }

        public ushort ReadU16(ushort index, byte sub)
        {
            byte[] b = SdoRead(index, sub);
            if (b.Length < 2) return 0;
            return BitConverter.ToUInt16(b, 0);
        }

        public uint ReadU32(ushort index, byte sub)
        {
            byte[] b = SdoRead(index, sub);
            if (b.Length < 4) return 0;
            return BitConverter.ToUInt32(b, 0);
        }

        public short ReadI16(ushort index, byte sub)
        {
            byte[] b = SdoRead(index, sub);
            if (b.Length < 2) return 0;
            return BitConverter.ToInt16(b, 0);
        }

        public int ReadI32(ushort index, byte sub)
        {
            byte[] b = SdoRead(index, sub);
            if (b.Length < 4) return 0;
            return BitConverter.ToInt32(b, 0);
        }
    }
}
