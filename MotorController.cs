using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace Od124sWpf
{
    public sealed class TelemetryInfo
    {
        public int? Position1 { get; set; }
        public int? Position2 { get; set; }
        public int? Current1 { get; set; }
        public int? Current2 { get; set; }
        public string CurrentSource1 { get; set; }
        public string CurrentSource2 { get; set; }
        public string Statusword1 { get; set; }
        public string Statusword2 { get; set; }

        // Концевые датчики читаются только у мотора 1.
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
        public byte NodeId1 { get; set; }
        public byte NodeId2 { get; set; }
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
        private Od124sMotor _motor1;
        private Od124sMotor _motor2;

        private bool _busConnected;
        private bool _nmt1Started;
        private bool _nmt2Started;
        private bool _enabled1;
        private bool _enabled2;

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
        public event Action<int, bool> MotorEnabledChanged;
        public event Action<CanLogEntry> CanPacket;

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

        private void EmitStatus(string text) { var h = Status; if (h != null) h(text); }
        private void EmitError(string text) { var h = Error; if (h != null) h(text); }
        private void EmitTelemetry(TelemetryInfo t) { var h = Telemetry; if (h != null) h(t); }
        private void EmitCalibration(CalibrationInfo c) { var h = Calibration; if (h != null) h(c); }
        private void EmitConnectionChanged(bool connected) { var h = ConnectionChanged; if (h != null) h(connected); }
        private void EmitMotorEnabledChanged(int id, bool enabled) { var h = MotorEnabledChanged; if (h != null) h(id, enabled); }

        private void ForwardCanPacket(CanLogEntry entry) { var h = CanPacket; if (h != null) h(entry); }

        private Od124sMotor Motor(int id) { return id == 1 ? _motor1 : _motor2; }
        private bool IsEnabled(int id) { return id == 1 ? _enabled1 : _enabled2; }

        private IEnumerable<int> EnabledIds()
        {
            if (_enabled1) yield return 1;
            if (_enabled2) yield return 2;
        }

        private void EnsureBusConnected()
        {
            if (!_busConnected || _can == null || _motor1 == null || _motor2 == null)
                throw new InvalidOperationException("Сначала подключитесь к CAN-шине");
        }

        private void EnsureMotorEnabled(int id)
        {
            EnsureBusConnected();
            if (!IsEnabled(id)) throw new InvalidOperationException("Мотор " + id + " не включен (нажмите «Пуск M" + id + "»)");
        }

        private void EnsureAnyMotorEnabled()
        {
            EnsureBusConnected();
            if (!_enabled1 && !_enabled2)
                throw new InvalidOperationException("Нет включенных моторов (нажмите «Пуск M1» и/или «Пуск M2»)");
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

        private readonly JsonLogger _logger = new JsonLogger();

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
                        case "start_motor": StartMotor(Convert.ToInt32(arg)); break;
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
                    foreach (int id in new[] { 1, 2 }) DisableMotor(id);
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

            SetCommand("connect_bus", 0);
            _can = new WaveshareCanA(cfg.PortName, 2_000_000);
            _can.PacketLogged += ForwardCanPacket;
            _can.Configure(cfg.CanBaud, 0x00);

            // Только шина: NMT/опрос/команды не отправляются до нажатия «Пуск Mx».
            _motor1 = new Od124sMotor(_can, cfg.NodeId1);
            _motor2 = new Od124sMotor(_can, cfg.NodeId2);
            _nmt1Started = false;
            _nmt2Started = false;
            _enabled1 = false;
            _enabled2 = false;

            _busConnected = true;
            EmitConnectionChanged(true);

            EmitStatus(string.Format("CAN-шина подключена: {0}, CAN {1}. M1 Node ID {2}, M2 Node ID {3}. Нажмите «Пуск M1»/«Пуск M2» для включения.",
                cfg.PortName, cfg.CanBaud, cfg.NodeId1, cfg.NodeId2));
            SetCommand("bus_connected", 0);
            Log(true);
        }

        private void Disconnect()
        {
            bool was = _busConnected;
            _cycling = false;
            _busy = false;

            if (_motor1 != null || _motor2 != null)
            {
                try { SetCommand("disconnect", 0); Log(true); } catch { }
            }

            foreach (int id in new[] { 1, 2 }) DisableMotor(id);

            if (_can != null)
            {
                try { _can.PacketLogged -= ForwardCanPacket; } catch { }
                try { _can.Dispose(); } catch { }
            }
            _can = null;
            _motor1 = null;
            _motor2 = null;
            _nmt1Started = false;
            _nmt2Started = false;
            _busConnected = false;

            if (was) EmitStatus("Отключено от CAN-шины");
            if (was) EmitConnectionChanged(false);
        }

        private void StartMotor(int id)
        {
            EnsureBusConnected();
            if (id != 1 && id != 2) throw new ArgumentException("Неверный номер мотора");

            Od124sMotor m = Motor(id);
            if (m == null) throw new InvalidOperationException("Мотор " + id + " не настроен");

            // NMT отправляется только при первом включении конкретного мотора.
            if (id == 1 && !_nmt1Started) { m.NmtStart(); _nmt1Started = true; }
            if (id == 2 && !_nmt2Started) { m.NmtStart(); _nmt2Started = true; }

            m.EnableVelocityMode();

            if (id == 1) _enabled1 = true;
            else _enabled2 = true;

            EmitMotorEnabledChanged(id, true);
            SetCommand("start_motor", 0);
            EmitStatus(string.Format("Мотор {0} включен (Profile Velocity).", id));
            Poll(true);
            Log(true);
        }

        private void DisableMotor(int id)
        {
            if (!IsEnabled(id)) return;

            Od124sMotor m = Motor(id);
            if (m != null) { try { m.Stop(); } catch { } }

            if (id == 1) _enabled1 = false;
            else _enabled2 = false;

            EmitMotorEnabledChanged(id, false);
        }

        private static string LimitText(LimitState l)
        {
            if (l == null) return "?";
            return string.Format("0x{0:X8}('-':{1},'+':{2})", l.Raw, l.Negative ? "1" : "0", l.Positive ? "1" : "0");
        }

        private void CheckLimits()
        {
            EnsureMotorEnabled(1);
            TelemetryInfo t = ReadTelemetry(true);
            EmitStatus("Концевики M1: " + LimitText(t.Limits));
        }

        private void MoveVelocity(int speed, string direction)
        {
            EnsureAnyMotorEnabled();
            _cycling = false;

            foreach (int id in EnabledIds()) Motor(id).SetVelocity(speed);

            SetCommand(direction, speed);
            EmitStatus("Скорость (только включенные моторы): " + speed);
            Poll(true);
            Log(true);
        }

        private void StopMotor()
        {
            _cycling = false;
            _busy = false;
            if (!_busConnected) { SetCommand("stop", 0); return; }

            foreach (int id in new[] { 1, 2 }) DisableMotor(id);

            SetCommand("stop", 0);
            EmitStatus("Стоп: все включенные моторы остановлены и выключены");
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

        private TelemetryInfo ReadTelemetry(bool emit)
        {
            var t = new TelemetryInfo();

            // Ни одного SDO-запроса к выключенным моторам.
            if (_enabled1 && _motor1 != null)
            {
                try { t.Position1 = _motor1.ReadPosition(); } catch { }
                try { var c = _motor1.ReadCurrent(); t.Current1 = c.Value; t.CurrentSource1 = c.Source; } catch { }
                try { t.Statusword1 = string.Format("0x{0:X4}", _motor1.ReadStatusword()); } catch { }
                try { t.Limits = _motor1.ReadLimits(); } catch { } // концевики только у M1
            }

            if (_enabled2 && _motor2 != null)
            {
                try { t.Position2 = _motor2.ReadPosition(); } catch { }
                try { var c = _motor2.ReadCurrent(); t.Current2 = c.Value; t.CurrentSource2 = c.Source; } catch { }
                try { t.Statusword2 = string.Format("0x{0:X4}", _motor2.ReadStatusword()); } catch { }
                // 0x60FD у M2 не читаем.
            }

            // Для лога оставляем "основные" значения от M1.
            _lastPosition = t.Position1;
            _lastCurrent = t.Current1;
            _lastCurrentSource = t.CurrentSource1 ?? "";
            _lastStatusword = t.Statusword1 ?? "";

            if (emit) EmitTelemetry(t);
            return t;
        }

        private void Calibrate(CalibrateConfig cfg)
        {
            EnsureMotorEnabled(1); // концевики есть только у M1
            if (_busy) throw new InvalidOperationException("Устройство занято");
            if (cfg == null) throw new ArgumentNullException("cfg");
            if (cfg.Speed <= 0) throw new ArgumentException("Скорость поиска должна быть > 0");

            _cycling = false;
            _busy = true;
            SetCommand("calibrate_start", cfg.Speed);
            EmitStatus("Калибровка: M1 → верхний концевик (включенные моторы едут синхронно)");
            Log(true);

            try
            {
                foreach (int id in EnabledIds()) Motor(id).EnableVelocityMode();

                bool topReached = false;
                int upper1 = 0;
                int upper2 = 0;

                long deadline = Environment.TickCount + Math.Max(1, cfg.TimeoutSec) * 1000;
                while (Environment.TickCount - deadline < 0)
                {
                    if (DrainStopRequests()) { EmitStatus("Калибровка прервана"); return; }

                    TelemetryInfo t = ReadTelemetry(true);
                    if (t.Limits != null && t.Limits.Positive)
                    {
                        upper1 = t.Position1.HasValue ? t.Position1.Value : _motor1.ReadPosition();
                        if (_enabled2) upper2 = t.Position2.HasValue ? t.Position2.Value : _motor2.ReadPosition();

                        foreach (int id in EnabledIds()) { try { Motor(id).SetVelocity(0); } catch { } }
                        topReached = true;
                        break;
                    }

                    foreach (int id in EnabledIds()) Motor(id).SetVelocity(cfg.Speed);
                    SetCommand("calibrate_move_up", cfg.Speed);
                    Log(false);
                    Thread.Sleep(100);
                }
                if (!topReached) throw new TimeoutException("Не достигнут верхний концевик M1");

                Thread.Sleep(200);

                bool bottomReached = false;
                int lower1 = 0;
                int lower2 = 0;

                deadline = Environment.TickCount + Math.Max(1, cfg.TimeoutSec) * 1000;
                while (Environment.TickCount - deadline < 0)
                {
                    if (DrainStopRequests()) { EmitStatus("Калибровка прервана"); return; }

                    TelemetryInfo t = ReadTelemetry(true);
                    if (t.Limits != null && t.Limits.Negative)
                    {
                        lower1 = t.Position1.HasValue ? t.Position1.Value : _motor1.ReadPosition();
                        if (_enabled2) lower2 = t.Position2.HasValue ? t.Position2.Value : _motor2.ReadPosition();

                        foreach (int id in EnabledIds()) { try { Motor(id).SetVelocity(0); } catch { } }
                        bottomReached = true;
                        break;
                    }

                    foreach (int id in EnabledIds()) Motor(id).SetVelocity(-cfg.Speed);
                    SetCommand("calibrate_move_down", -cfg.Speed);
                    Log(false);
                    Thread.Sleep(100);
                }
                if (!bottomReached) throw new TimeoutException("Не достигнут нижний концевик M1");

                int travel1 = Math.Abs(upper1 - lower1);
                int travel2 = _enabled2 ? Math.Abs(upper2 - lower2) : travel1;
                int travel = travel1; // диапазон берем по концевикам M1
                _availableRange = travel;

                EmitStatus("Запись позиции 0 включенным приводам...");
                SetCommand("calibrate_set_zero", 0);
                Log(true);

                foreach (int id in EnabledIds())
                {
                    try { Motor(id).SetCurrentPositionAsZero(3000); }
                    catch (Exception ex) { throw new InvalidOperationException("Не удалось записать ноль M" + id + ": " + ex.Message); }
                }

                ReadTelemetry(true);

                int upperTarget = Math.Max(0, travel - Math.Abs(cfg.Margin));
                int lowerTarget = Math.Min(Math.Abs(cfg.Margin), upperTarget);
                if (upperTarget <= lowerTarget) { lowerTarget = 0; upperTarget = travel; }

                EmitCalibration(new CalibrationInfo
                {
                    LowerRaw = Math.Min(lower1, _enabled2 ? lower2 : lower1),
                    UpperRaw = Math.Max(upper1, _enabled2 ? upper2 : upper1),
                    Range = travel,
                    LowerTarget = lowerTarget,
                    UpperTarget = upperTarget
                });

                SetCommand("calibrated", 0);
                EmitStatus(string.Format("Калибровка завершена. Диапазон M1={0}{1}, рабочий={2}, границы {3}..{4}",
                    travel1,
                    _enabled2 ? string.Format(" (M2={0})", travel2) : " (M2 выключен)",
                    travel, lowerTarget, upperTarget));
                Poll(true);
                Log(true);
            }
            finally
            {
                _busy = false;
                foreach (int id in EnabledIds()) { try { Motor(id).SetVelocity(0); } catch { } }
            }
        }

        private void StartCycle(CycleConfig cfg)
        {
            EnsureMotorEnabled(1); // разворот по концевикам M1
            if (_busy) throw new InvalidOperationException("Выполняется калибровка");
            if (cfg == null) throw new ArgumentNullException("cfg");
            if (cfg.Lower >= cfg.Upper) throw new ArgumentException("Нижняя граница должна быть меньше верхней");

            _cycleLower = cfg.Lower;
            _cycleUpper = cfg.Upper;
            _cycleSpeed = Math.Abs(cfg.Speed);
            if (_cycleSpeed <= 0) throw new ArgumentException("Скорость цикла должна быть > 0");

            _cycleDir = 1;
            _cycleTargetSent = null;

            CheckLimits();

            int pos1 = _motor1.ReadPosition();
            int pos2 = _enabled2 ? _motor2.ReadPosition() : pos1;
            int pos = _enabled2 ? (pos1 + pos2) / 2 : pos1;
            if (pos >= _cycleUpper) _cycleDir = -1;

            foreach (int id in EnabledIds()) Motor(id).EnablePositionMode(_cycleSpeed);

            _cycling = true;
            _lastCycleStep = DateTime.MinValue;
            SendCycleTarget();
            SetCommand("cycle_start", _cycleSpeed * _cycleDir);
            EmitStatus(string.Format("Автоцикл запущен ({0}): {1}..{2}, скорость {3}, сначала {4}",
                EnabledText(), _cycleLower, _cycleUpper, _cycleSpeed, _cycleDir > 0 ? "вверх" : "вниз"));
            Log(true);
        }

        private string EnabledText()
        {
            if (_enabled1 && _enabled2) return "M1+M2";
            if (_enabled1) return "M1";
            return "M2";
        }

        private void SendCycleTarget()
        {
            if (!_cycling) return;

            int target = _cycleDir > 0 ? _cycleUpper : _cycleLower;
            foreach (int id in EnabledIds()) Motor(id).MoveToPosition(target, _cycleSpeed);
            _cycleTargetSent = target;

            SetCommand(_cycleDir > 0 ? "cycle_up" : "cycle_down", _cycleSpeed * _cycleDir);
            EmitStatus(string.Format("Автоцикл ({0}): {1} к позиции {2}",
                EnabledText(), _cycleDir > 0 ? "вверх" : "вниз", target));
        }

        private void CycleStep()
        {
            if (!_busConnected || !_cycling) return;
            if ((DateTime.Now - _lastCycleStep).TotalMilliseconds < 150) return;
            _lastCycleStep = DateTime.Now;

            TelemetryInfo t = ReadTelemetry(true);
            Log(false);

            int target = _cycleDir > 0 ? _cycleUpper : _cycleLower;
            if (_cycleTargetSent == null || _cycleTargetSent.Value != target)
            {
                SendCycleTarget();
                return;
            }

            // Концевые датчики только у M1 — разворот только по ним.
            bool positiveLimit = t.Limits != null && t.Limits.Positive;
            bool negativeLimit = t.Limits != null && t.Limits.Negative;

            if (_cycleDir > 0 && positiveLimit)
            {
                _cycleDir = -1; _cycleTargetSent = null;
                EmitStatus("Концевик '+' M1, разворот вниз");
                SendCycleTarget(); Log(true); return;
            }
            if (_cycleDir < 0 && negativeLimit)
            {
                _cycleDir = 1; _cycleTargetSent = null;
                EmitStatus("Концевик '-' M1, разворот вверх");
                SendCycleTarget(); Log(true); return;
            }

            bool allReached = true;
            foreach (int id in EnabledIds())
            {
                bool reached = false;
                try { reached = Motor(id).IsTargetReached(); } catch { }
                allReached &= reached;
            }

            int tolerance = Math.Max(5, (int)(_cycleSpeed * 0.02));
            int p1 = t.Position1.HasValue ? t.Position1.Value : target;
            int p2 = _enabled2 && t.Position2.HasValue ? t.Position2.Value : p1;

            bool reachedUp = _cycleDir > 0 && (allReached || (p1 >= target - tolerance && p2 >= target - tolerance));
            bool reachedDown = _cycleDir < 0 && (allReached || (p1 <= target + tolerance && p2 <= target + tolerance));

            if (reachedUp)
            {
                _cycleDir = -1; _cycleTargetSent = null;
                EmitStatus("Верхняя позиция достигнута, разворот вниз");
                SendCycleTarget(); Log(true); return;
            }
            if (reachedDown)
            {
                _cycleDir = 1; _cycleTargetSent = null;
                EmitStatus("Нижняя позиция достигнута, разворот вверх");
                SendCycleTarget(); Log(true); return;
            }
        }

        private void Poll(bool force)
        {
            if (!_busConnected) return;
            if (!force && (DateTime.Now - _lastPoll).TotalMilliseconds < 300) return;
            _lastPoll = DateTime.Now;

            ReadTelemetry(true);
            Log(force);
        }
    }
}
