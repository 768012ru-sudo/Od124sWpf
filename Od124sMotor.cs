using System;
using System.Threading;

namespace Od124sWpf
{
    public sealed class LimitState
    {
        public uint Raw { get; set; }
        public bool Negative { get; set; }
        public bool Positive { get; set; }
        public bool Home { get; set; }
    }

    public sealed class CurrentRead
    {
        public int Value { get; set; }
        public string Source { get; set; }
    }

    public sealed class Od124sMotor
    {
        private readonly WaveshareCanA _adapter;
        public CanOpenNode Node { get; private set; }
        public bool Enabled { get; private set; }

        public Od124sMotor(WaveshareCanA adapter, byte nodeId)
        {
            _adapter = adapter;
            Node = new CanOpenNode(adapter, nodeId);
        }

        public void NmtStart()
        {
            _adapter.SendFrame(0x000, new byte[] { 0x01, Node.NodeId });
            Thread.Sleep(100);
        }

        public LimitState ReadLimits()
        {
            uint raw;
            try { raw = Node.ReadU32(0x60FD, 0x00); }
            catch { raw = Node.ReadU16(0x60FD, 0x00); }

            return new LimitState
            {
                Raw = raw,
                Negative = (raw & (1u << 0)) != 0,
                Positive = (raw & (1u << 1)) != 0,
                Home = (raw & (1u << 2)) != 0
            };
        }

        public void FaultReset()
        {
            try { Node.WriteU16(0x6040, 0x00, 0x0080); Thread.Sleep(50); }
            catch { }
        }

        private void EnableOperation()
        {
            Node.WriteU16(0x6040, 0x00, 0x0006);
            Thread.Sleep(50);
            Node.WriteU16(0x6040, 0x00, 0x0007);
            Thread.Sleep(50);
            Node.WriteU16(0x6040, 0x00, 0x000F);
            Thread.Sleep(50);
            Enabled = true;
        }

        public void EnableVelocityMode(int accel = 1000, int decel = 1000)
        {
            FaultReset();
            Node.WriteU8(0x6060, 0x00, 3); // Profile Velocity
            try
            {
                Node.WriteU32(0x6083, 0x00, (uint)accel);
                Node.WriteU32(0x6084, 0x00, (uint)decel);
            }
            catch { }
            EnableOperation();
        }

        public void EnablePositionMode(int profileVelocity = 500, int accel = 1000, int decel = 1000)
        {
            FaultReset();
            Node.WriteU8(0x6060, 0x00, 1); // Profile Position
            try
            {
                Node.WriteU32(0x6083, 0x00, (uint)accel);
                Node.WriteU32(0x6084, 0x00, (uint)decel);
                Node.WriteU32(0x6081, 0x00, (uint)Math.Abs(profileVelocity));
            }
            catch { }
            EnableOperation();
        }

        public void SetVelocity(int velocity)
        {
            if (!Enabled) EnableVelocityMode();
            Node.WriteI32(0x60FF, 0x00, velocity);
        }

        public void MoveToPosition(int target, int profileVelocity)
        {
            if (!Enabled) EnablePositionMode(profileVelocity);

            try { Node.WriteU32(0x6081, 0x00, (uint)Math.Abs(profileVelocity)); }
            catch { }

            Node.WriteI32(0x607A, 0x00, target);

            ushort cw = (ushort)(0x000F | (1 << 4) | (1 << 5)); // new set-point + change immediately
            Node.WriteU16(0x6040, 0x00, 0x000F);
            Thread.Sleep(20);
            Node.WriteU16(0x6040, 0x00, cw);
        }

        public bool IsTargetReached()
        {
            ushort sw = Node.ReadU16(0x6041, 0x00);
            return (sw & (1 << 10)) != 0;
        }

        public void SetCurrentPositionAsZero(int timeoutMs = 3000)
        {
            FaultReset();
            try { Node.WriteI32(0x607C, 0x00, 0); } // Home offset = 0
            catch { }

            Node.WriteU8(0x6060, 0x00, 6);  // Homing mode
            Node.WriteU8(0x6098, 0x00, 35); // Method 35: current position = home

            try
            {
                Node.WriteU32(0x6099, 0x01, 100);
                Node.WriteU32(0x6099, 0x02, 100);
            }
            catch { }

            EnableOperation();
            Node.WriteU16(0x6040, 0x00, 0x001F); // start homing

            long deadline = Environment.TickCount + timeoutMs;
            ushort last = 0;
            while (Environment.TickCount - deadline < 0)
            {
                ushort sw = Node.ReadU16(0x6041, 0x00);
                last = sw;
                bool attained = (sw & (1 << 12)) != 0;
                bool reached = (sw & (1 << 10)) != 0;
                bool error = (sw & (1 << 13)) != 0;
                if (error) throw new CanOpenException(string.Format("Homing error, statusword=0x{0:X4}", sw));
                if (attained || reached)
                {
                    Node.WriteU16(0x6040, 0x00, 0x000F);
                    Enabled = true;
                    return;
                }
                Thread.Sleep(50);
            }
            throw new TimeoutException(string.Format("Timeout set zero, statusword=0x{0:X4}", last));
        }

        public void Stop()
        {
            try { Node.WriteI32(0x60FF, 0x00, 0); }
            catch { }
            Thread.Sleep(30);
            try { Node.WriteU16(0x6040, 0x00, 0x0006); }
            catch { }
            Enabled = false;
        }

        public int ReadPosition() { return Node.ReadI32(0x6064, 0x00); }

        public CurrentRead ReadCurrent()
        {
            try { return new CurrentRead { Value = Node.ReadI16(0x6078, 0x00), Source = "0x6078" }; }
            catch { return new CurrentRead { Value = Node.ReadI16(0x6077, 0x00), Source = "0x6077" }; }
        }

        public ushort ReadStatusword() { return Node.ReadU16(0x6041, 0x00); }
    }
}
