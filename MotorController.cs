using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace Od124sWpf
{
    public sealed class TelemetryInfo
    {
        public int? Position { get; set; }
        public int? Current { get; set; }
        public string CurrentSource { get; set; }
        public string Statusword { get; set; }
        public LimitState Limits { get; set; }
    }

    public sealed class CalibrationInfo
    {
        public int LowerRaw { get; set; }
        public int UpperRaw { get; set; }
        public int Range { get; set; }
        public int LowerTarget { get; set; }
        public int UpperTarget { get; set; }
    }

    public sealed class ConnectConfig
    {
        public string PortName { get; set; }
        public byte NodeId { get; set; }
        public CanBaud CanBaud { get; set; }
        public string LogPath { get; set; }
        public double LogInterval { get; set; }
    }

    public sealed class CalibrateConfig
    {
        public int Speed { get; set; }
        public int TimeoutSec { get; set; }
        public int Margin { get; set; }
    }

    public sealed class CycleConfig
    {
        public int Lower { get; set; }
        public int Upper { get; set; }
        public int Speed { get; set; }
    }

    public sealed class MotorController : IDisposable
    {
        private readonly Thread _thread;
        private readonly ConcurrentQueue<Tuple<string, object>> _commands = new ConcurrentQueue<Tuple<string, object>>();
        private volatile bool _stop;

        private WaveshareCanA _can;
        private Od124sMotor _motor;
        private readonly JsonLogger _logger = new JsonLogger();

        private bool _connected;
        private bool _busy;
        private bool _cycling;
        private int _cycleDir = 1;
        private int _cycleLower;
        private int _cycleUpper;
        private int _cycleSpeed;
        private int? _cycleTargetSent;
        private int _availableRange;

        private string _lastCommand = "idle";
        private int _lastSpeed;
        private int? _lastPosition;
        private int? _lastCurrent;
        private string _lastCurrentSource = "";
        private string _lastStatusword = "";
        private DateTime _lastPoll = DateTime.MinValue;
        private DateTime _lastCycleStep = DateTime.MinValue;

        public event Action<string> Status;
        public event Action<string> Error;
        public event Action<TelemetryInfo> Telemetry;
        public event Action<CalibrationInfo> Calibration;
        public event Action<bool> ConnectionChanged;

        public MotorController()
        {
            _thread = new Thread(Run) { IsBackground = true };
            _thread.Start();
        }

        public void Dispose()
        {
            SendCommand("quit", null);
            if (_thread.IsAlive) _thread.Join(500);
        }

        public void SendCommand(string command, object arg)
        {
            _commands.Enqueue(Tuple.Create(command, arg));
        }

        private void EmitStatus(string text)
        {
            var h = Status; if (h != null) h(text);
        }

        private void EmitError(string text)
        {
            var h = Error; if (h != null) h(text);
        }

        private void EmitTelemetry(TelemetryInfo t)
        {
            var h = Telemetry; if (h != null) h(t);
        }

        private void EmitCalibration(CalibrationInfo c)
        {
            var h = Calibration; if (h != null) h(c);
        }

        private void EmitConnectionChanged(bool connected)
        {
            var h = ConnectionChanged; if (h != null) h(connected);
        }

        private void SetCommand(string name, int speed)
        {
            _lastCommand = name;
            _lastSpeed = speed;
        }

        private void Log(bool force)
        {
            _logger.Write(_lastCommand, _lastSpeed, _lastPosition, _lastCurrent, _lastCurrentSource,
                          _lastStatusword, _availableRange, force);
        }

        private void Run()
        {
            while (!_stop)
            {
                Tuple<string, object> item;
                string cmd = null;
                object arg = null;
                if (_commands.TryDequeue(out item))
                {
                    cmd = item.Item1;
                    arg = item.Item2;
                }

                try
                {
                    switch (cmd)
                    {
                        case "connect": Connect((ConnectConfig)arg); break;
                        case "disconnect": Disconnect(); break;
                        case "check_limits": CheckLimits(); break;
                        case "start": StartVelocity(); break;
                        case "forward": MoveVelocity(Math.Abs(Convert.ToInt32(arg)), "forward"); break;
                        case "backward": MoveVelocity(-Math.Abs(Convert.ToInt32(arg)), "backward"); break;
                        case "stop": StopMotor(); break;
                        case "calibrate": Calibrate((CalibrateConfig)arg); break;
                        case "cycle_start": StartCycle((CycleConfig)arg); break;
                        case "quit": Disconnect(); _stop = true; break;
                    }

                    if (cmd == null)
                    {
                        if (_cycling) CycleStep();
                        else Poll(false);
                    }
                }
                catch (Exception ex)
                {
                    _cycling = false;
                    _busy = false;
                    SetCommand("error", 0);
                    EmitError(ex.Message);
                    try { if (_motor != null) _motor.Stop(); } catch { }
                    Log(true);
                }

                Thread.Sleep(20);
            }
        }

        private void Connect(ConnectConfig cfg)
        {
            Disconnect();
            if (cfg == null) return;

            _logger.FilePath = string.IsNullOrWhiteSpace(cfg.LogPath) ? "od124s_log.jsonl" : cfg.LogPath;
            _logger.IntervalSeconds = cfg.LogInterval <= 0 ? 0.5 : cfg.LogInterval;

            SetCommand("connect", 0);
            _can = new WaveshareCanA(cfg.PortName, 2_000_000);
            _can.Configure(cfg.CanBaud, 0x00);
            _motor = new Od124sMotor(_can, cfg.NodeId);

            try { _motor.NmtStart(); }
            catch { Disconnect(); throw; }

            _connected = true;
            EmitConnectionChanged(true);

            EmitStatus(string.Format("Подключено: {0}, CAN {1}, Node ID {2}. Лог: {3} ({4:0.0} c)",
                cfg.PortName, cfg.CanBaud, cfg.NodeId, _logger.FilePath, _logger.IntervalSeconds));

            CheckLimits();
            Poll(true);
            SetCommand("connected", 0);
            Log(true);
        }

        private void Disconnect()
        {
            bool was = _connected;
            _cycling = false;
            _busy = false;
            if (_motor != null)
            {
                try { SetCommand("disconnect", 0); Log(true); _motor.Stop(); } catch { }
            }
            if (_can != null) { try { _can.Dispose(); } catch { } }
            _can = null;
            _motor = null;
            _connected = false;
            if (was) EmitStatus("Отключено");
            if (was) EmitConnectionChanged(false);
        }

        private void CheckLimits()
        {
            if (!_connected || _motor == null) throw new InvalidOperationException("Сначала подключитесь к адаптеру");
            var limits = _motor.ReadLimits();
            EmitTelemetry(new TelemetryInfo { Limits = limits });
            EmitStatus(string.Format("Концевики: 0x{0:X8} | '-': {1} | '+': {2}",
                limits.Raw,
                limits.Negative ? "сработан" : "не сработан",
                limits.Positive ? "сработан" : "не сработан"));
        }

        private void StartVelocity()
        {
            if (!_connected || _motor == null) throw new InvalidOperationException("Сначала подключитесь к адаптеру");
            _motor.EnableVelocityMode();
            SetCommand("start", 0);
            EmitStatus("Пуск: Profile Velocity включен");
            Poll(true);
            Log(true);
        }

        private void MoveVelocity(int speed, string direction)
        {
            if (!_connected || _motor == null) throw new InvalidOperationException("Сначала подключитесь к адаптеру");
            _cycling = false;
            _motor.SetVelocity(speed);
            SetCommand(direction, speed);
            EmitStatus("Скорость: " + speed);
            Poll(true);
            Log(true);
        }

        private void StopMotor()
        {
            _cycling = false;
            _busy = false;
            if (!_connected || _motor == null) { SetCommand("stop", 0); return; }
            _motor.Stop();
            SetCommand("stop", 0);
            EmitStatus("Стоп: автоцикл остановлен, скорость 0");
            Poll(true);
            Log(true);
        }

        private bool DrainStopRequests()
        {
            Tuple<string, object> item;
            while (_commands.TryDequeue(out item))
            {
                if (item.Item1 == "stop") { StopMotor(); return true; }
                if (item.Item1 == "disconnect") { Disconnect(); return true; }
                if (item.Item1 == "quit") { Disconnect(); _stop = true; return true; }
            }
            return false;
        }

        private void ReadLiveTelemetry(out int position, out LimitState limits)
        {
            position = 0;
            limits = null;
            try { limits = _motor.ReadLimits(); EmitTelemetry(new TelemetryInfo { Limits = limits }); } catch { }
            try { position = _motor.ReadPosition(); } catch { }
            try
            {
                var cur = _motor.ReadCurrent();
                _lastCurrent = cur.Value;
                _lastCurrentSource = cur.Source;
            }
            catch { }
            try { _lastStatusword = string.Format("0x{0:X4}", _motor.ReadStatusword()); } catch { }

            _lastPosition = position;
            EmitTelemetry(new TelemetryInfo
            {
                Position = position,
                Current = _lastCurrent,
                CurrentSource = _lastCurrentSource,
                Statusword = _lastStatusword,
                Limits = limits
            });
            Log(false);
        }

        private void Calibrate(CalibrateConfig cfg)
        {
            if (!_connected || _motor == null) throw new InvalidOperationException("Сначала подключитесь к адаптеру");
            if (_busy) throw new InvalidOperationException("Устройство занято");
            if (cfg == null) throw new ArgumentNullException("cfg");
            if (cfg.Speed <= 0) throw new ArgumentException("Скорость поиска должна быть > 0");

            _cycling = false;
            _busy = true;
            SetCommand("calibrate_start", cfg.Speed);
            EmitStatus("Калибровка: движение к верхнему пределу");
            Log(true);

            try
            {
                _motor.EnableVelocityMode();

                int upper = 0;
                long deadline = Environment.TickCount + Math.Max(1, cfg.TimeoutSec) * 1000;
                while (Environment.TickCount - deadline < 0)
                {
                    if (DrainStopRequests()) { EmitStatus("Калибровка прервана"); return; }
                    int pos;
                    LimitState limits;
                    ReadLiveTelemetry(out pos, out limits);
                    if (limits != null && limits.Positive)
                    {
                        try { _motor.SetVelocity(0); } catch { }
                        Thread.Sleep(100);
                        upper = _motor.ReadPosition();
                        SetCommand("calibrate_upper", 0);
                        EmitStatus("Верхний предел: " + upper);
                        Log(true);
                        break;
                    }
                    _motor.SetVelocity(cfg.Speed);
                    SetCommand("calibrate_move_up", cfg.Speed);
                    Thread.Sleep(100);
                }
                if (Environment.TickCount - deadline >= 0) throw new TimeoutException("Не достигнут верхний концевик");

                Thread.Sleep(200);

                int lower = 0;
                deadline = Environment.TickCount + Math.Max(1, cfg.TimeoutSec) * 1000;
                while (Environment.TickCount - deadline < 0)
                {
                    if (DrainStopRequests()) { EmitStatus("Калибровка прервана"); return; }
                    int pos;
                    LimitState limits;
                    ReadLiveTelemetry(out pos, out limits);
                    if (limits != null && limits.Negative)
                    {
                        try { _motor.SetVelocity(0); } catch { }
                        Thread.Sleep(100);
                        lower = _motor.ReadPosition();
                        SetCommand("calibrate_lower", 0);
                        EmitStatus("Нижний предел: " + lower);
                        Log(true);
                        break;
                    }
                    _motor.SetVelocity(-cfg.Speed);
                    SetCommand("calibrate_move_down", -cfg.Speed);
                    Thread.Sleep(100);
                }
                if (Environment.TickCount - deadline >= 0) throw new TimeoutException("Не достигнут нижний концевик");

                int travel = Math.Abs(upper - lower);
                _availableRange = travel;
                EmitStatus("Запись позиции 0 в привод...");
                SetCommand("calibrate_set_zero", 0);
                Log(true);
                try { _motor.SetCurrentPositionAsZero(3000); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        string.Format("Диапазон измерен ({0}), но не удалось записать ноль: {1}", travel, ex.Message));
                }

                int posAfter = _motor.ReadPosition();
                int upperTarget = Math.Max(0, travel - Math.Abs(cfg.Margin));
                int lowerTarget = Math.Min(Math.Abs(cfg.Margin), upperTarget);
                if (upperTarget <= lowerTarget) { lowerTarget = 0; upperTarget = travel; }

                EmitCalibration(new CalibrationInfo
                {
                    LowerRaw = lower,
                    UpperRaw = upper,
                    Range = travel,
                    LowerTarget = lowerTarget,
                    UpperTarget = upperTarget
                });

                SetCommand("calibrated", 0);
                EmitStatus(string.Format("Калибровка завершена. Диапазон: {0}, границы: {1}..{2}, позиция: {3}",
                    travel, lowerTarget, upperTarget, posAfter));
                Poll(true);
                Log(true);
            }
            finally
            {
                _busy = false;
                try { if (_motor != null) _motor.SetVelocity(0); } catch { }
            }
        }

        private void StartCycle(CycleConfig cfg)
        {
            if (!_connected || _motor == null) throw new InvalidOperationException("Сначала подключитесь к адаптеру");
            if (_busy) throw new InvalidOperationException("Выполняется калибровка");
            if (cfg == null) throw new ArgumentNullException("cfg");
            if (cfg.Lower >= cfg.Upper) throw new ArgumentException("Нижняя граница должна быть меньше верхней");

            _cycleLower = cfg.Lower;
            _cycleUpper = cfg.Upper;
            _cycleSpeed = Math.Abs(cfg.Speed);
            if (_cycleSpeed <= 0) throw new ArgumentException("Скорость цикла должна быть > 0");
            _cycleDir = 1; // сначала вверх
            _cycleTargetSent = null;

            CheckLimits();
            int pos = _motor.ReadPosition();
            if (pos >= _cycleUpper) _cycleDir = -1;

            _motor.EnablePositionMode(_cycleSpeed);
            _cycling = true;
            _lastCycleStep = DateTime.MinValue;
            SendCycleTarget();
            SetCommand("cycle_start", _cycleSpeed * _cycleDir);
            EmitStatus(string.Format("Автоцикл запущен: {0}..{1}, скорость {2}, сначала {3}",
                _cycleLower, _cycleUpper, _cycleSpeed, _cycleDir > 0 ? "вверх" : "вниз"));
            Log(true);
        }

        private void SendCycleTarget()
        {
            if (_motor == null || !_cycling) return;
            int target = _cycleDir > 0 ? _cycleUpper : _cycleLower;
            _motor.MoveToPosition(target, _cycleSpeed);
            _cycleTargetSent = target;
            SetCommand(_cycleDir > 0 ? "cycle_up" : "cycle_down", _cycleSpeed * _cycleDir);
            EmitStatus(string.Format("Автоцикл: {0} к позиции {1}", _cycleDir > 0 ? "вверх" : "вниз", target));
        }

        private void CycleStep()
        {
            if (!_connected || _motor == null || !_cycling) return;
            if ((DateTime.Now - _lastCycleStep).TotalMilliseconds < 150) return;
            _lastCycleStep = DateTime.Now;

            int pos = _motor.ReadPosition();
            var limits = _motor.ReadLimits();
            var cur = _motor.ReadCurrent();
            _lastPosition = pos;
            _lastCurrent = cur.Value;
            _lastCurrentSource = cur.Source;
            _lastStatusword = string.Format("0x{0:X4}", _motor.ReadStatusword());

            EmitTelemetry(new TelemetryInfo
            {
                Position = pos,
                Current = cur.Value,
                CurrentSource = cur.Source,
                Statusword = _lastStatusword,
                Limits = limits
            });

            int target = _cycleDir > 0 ? _cycleUpper : _cycleLower;
            if (_cycleTargetSent == null || _cycleTargetSent.Value != target)
            {
                SendCycleTarget();
                Log(false);
                return;
            }

            if (_cycleDir > 0 && limits.Positive)
            {
                _cycleDir = -1; _cycleTargetSent = null;
                EmitStatus("Концевик '+', разворот вниз");
                SendCycleTarget(); Log(true); return;
            }
            if (_cycleDir < 0 && limits.Negative)
            {
                _cycleDir = 1; _cycleTargetSent = null;
                EmitStatus("Концевик '-', разворот вверх");
                SendCycleTarget(); Log(true); return;
            }

            bool reached = false;
            try { reached = _motor.IsTargetReached(); } catch { }
            int tolerance = Math.Max(5, (int)(_cycleSpeed * 0.02));

            if (_cycleDir > 0 && (reached || pos >= target - tolerance))
            {
                _cycleDir = -1; _cycleTargetSent = null;
                EmitStatus("Верхняя позиция достигнута, разворот вниз");
                SendCycleTarget(); Log(true); return;
            }
            if (_cycleDir < 0 && (reached || pos <= target + tolerance))
            {
                _cycleDir = 1; _cycleTargetSent = null;
                EmitStatus("Нижняя позиция достигнута, разворот вверх");
                SendCycleTarget(); Log(true); return;
            }

            Log(false);
        }

        private void Poll(bool force)
        {
            if (!_connected || _motor == null) return;
            if (!force && (DateTime.Now - _lastPoll).TotalMilliseconds < 300) return;
            _lastPoll = DateTime.Now;

            var t = new TelemetryInfo();
            try { t.Position = _motor.ReadPosition(); _lastPosition = t.Position; } catch { }
            try
            {
                var cur = _motor.ReadCurrent();
                t.Current = cur.Value; t.CurrentSource = cur.Source;
                _lastCurrent = cur.Value; _lastCurrentSource = cur.Source;
            }
            catch { }
            try
            {
                ushort sw = _motor.ReadStatusword();
                t.Statusword = string.Format("0x{0:X4}", sw);
                _lastStatusword = t.Statusword;
            }
            catch { }

            EmitTelemetry(t);
            Log(force);
        }
    }
}
