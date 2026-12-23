using System;
using System.IO.Ports;
using System.Threading;

namespace Od124sWpf
{
    public enum CanBaud : byte
    {
        B1M = 0x01,
        B800k = 0x02,
        B500k = 0x03,
        B400k = 0x04,
        B250k = 0x05,
        B200k = 0x06,
        B125k = 0x07,
        B100k = 0x08,
        B50k = 0x09,
        B20k = 0x0A,
        B10k = 0x0B,
        B5k = 0x0C,
    }

    public sealed class CanFrame
    {
        public uint Id { get; set; }
        public byte[] Data { get; set; } = new byte[0];
        public bool Extended { get; set; }
        public bool Remote { get; set; }
    }

    public sealed class CanLogEntry
    {
        public DateTime Time { get; set; }
        public string Direction { get; set; } // TX / RX
        public uint Id { get; set; }
        public byte[] Data { get; set; } = new byte[0];
        public bool Extended { get; set; }
        public bool Remote { get; set; }

        public override string ToString()
        {
            string hex = Data == null ? "" : BitConverter.ToString(Data).Replace("-", " ");
            string flags = (Extended ? " EXT" : "") + (Remote ? " RTR" : "");
            return string.Format("{0:HH:mm:ss.fff} | {1,-2} | ID 0x{2:X3}{3} | {4}",
                Time, Direction, Id, flags, hex);
        }
    }

    public sealed class WaveshareCanA : IDisposable
    {
        private readonly SerialPort _port;
        private readonly object _lock = new object();

        public event Action<CanLogEntry> PacketLogged;

        private void RaisePacketLogged(string direction, uint id, byte[] data, bool extended, bool remote)
        {
            var h = PacketLogged;
            if (h != null)
            {
                h(new CanLogEntry
                {
                    Time = DateTime.Now,
                    Direction = direction,
                    Id = id,
                    Data = data ?? new byte[0],
                    Extended = extended,
                    Remote = remote
                });
            }
        }

        public WaveshareCanA(string portName, int serialBaud = 2_000_000)
        {
            _port = new SerialPort(portName, serialBaud, Parity.None, 8, StopBits.One)
            {
                ReadTimeout = 100,
                WriteTimeout = 1000,
                RtsEnable = false,
                DtrEnable = false
            };
            _port.Open();
        }

        public void Dispose()
        {
            try
            {
                if (_port != null && _port.IsOpen) _port.Close();
            }
            catch { }
        }

        private static byte Checksum(byte[] data)
        {
            int sum = 0;
            for (int i = 2; i < data.Length; i++) sum += data[i];
            return (byte)(sum & 0xFF);
        }

        public void Configure(CanBaud canBaud, byte mode = 0x00)
        {
            var cmd = new byte[20];
            cmd[0] = 0xAA; cmd[1] = 0x55; cmd[2] = 0x12;
            cmd[3] = (byte)canBaud;
            cmd[4] = 0x01; // standard frame filter setting
            cmd[13] = mode; // 0 normal, 1 silent, 2 loopback, 3 loopback-silent
            cmd[14] = 0x00; // auto retransmit on
            cmd[19] = Checksum(cmd);

            lock (_lock)
            {
                _port.DiscardInBuffer();
                _port.Write(cmd, 0, cmd.Length);
            }
            Thread.Sleep(80);
        }

        public void SendFrame(uint canId, byte[] data, bool extended = false, bool remote = false)
        {
            if (data == null) data = new byte[0];
            if (data.Length > 8) throw new ArgumentException("CAN data max 8 bytes");

            byte type = (byte)(0xC0 | ((extended ? 1 : 0) << 5) | ((remote ? 1 : 0) << 4) | (data.Length & 0x0F));
            int idLen = extended ? 4 : 2;
            var pkt = new byte[1 + 1 + idLen + data.Length + 1];
            pkt[0] = 0xAA;
            pkt[1] = type;

            for (int i = 0; i < idLen; i++)
                pkt[2 + i] = (byte)((canId >> (8 * i)) & 0xFF);

            Buffer.BlockCopy(data, 0, pkt, 2 + idLen, data.Length);
            pkt[pkt.Length - 1] = 0x55;

            lock (_lock) _port.Write(pkt, 0, pkt.Length);
            RaisePacketLogged("TX", canId, data, extended, remote);
        }

        public CanFrame RecvFrame(int timeoutMs = 200)
        {
            long deadline = Environment.TickCount + timeoutMs;
            while (Environment.TickCount - deadline < 0)
            {
                int b = ReadByte();
                if (b != 0xAA) continue;

                int t = ReadByte();
                if (t < 0 || (t & 0xC0) != 0xC0) continue;

                bool extended = (t & 0x20) != 0;
                bool remote = (t & 0x10) != 0;
                int dlc = t & 0x0F;
                int idLen = extended ? 4 : 2;
                int need = idLen + dlc + 1;

                int remaining = (int)(deadline - Environment.TickCount);
                byte[] rest = ReadExact(need, Math.Max(1, remaining));
                if (rest == null || rest[rest.Length - 1] != 0x55) continue;

                uint id = 0;
                for (int i = 0; i < idLen; i++) id |= (uint)rest[i] << (8 * i);

                var payload = new byte[dlc];
                Buffer.BlockCopy(rest, idLen, payload, 0, dlc);
                RaisePacketLogged("RX", id, payload, extended, remote);
                return new CanFrame { Id = id, Data = payload, Extended = extended, Remote = remote };
            }
            return null;
        }

        private int ReadByte()
        {
            lock (_lock)
            {
                try { return _port.ReadByte(); }
                catch (TimeoutException) { return -1; }
                catch (InvalidOperationException) { return -1; }
            }
        }

        private byte[] ReadExact(int count, int timeoutMs)
        {
            var buf = new byte[count];
            int got = 0;
            long deadline = Environment.TickCount + timeoutMs;

            while (got < count && Environment.TickCount - deadline < 0)
            {
                try
                {
                    int n;
                    lock (_lock) n = _port.Read(buf, got, count - got);
                    if (n > 0) got += n;
                }
                catch (TimeoutException) { }
                catch (InvalidOperationException) { return null; }
            }
            return got == count ? buf : null;
        }
    }
}
