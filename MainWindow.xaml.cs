using System;
using System.Globalization;
using System.IO.Ports;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Od124sWpf
{
    public partial class MainWindow : Window
    {
        private readonly MotorController _controller;
        private readonly Brush _defaultConnectBackground;
        private readonly Brush _defaultConnectForeground;
        private readonly Brush _defaultStart1Background;
        private readonly Brush _defaultStart1Foreground;
        private readonly Brush _defaultStart2Background;
        private readonly Brush _defaultStart2Foreground;

        // Токовый столбец: 0..5 А. Считаем, что привод отдаёт 0x6078/0x6077 в мА.
        private const double CurrentMaxAmps = 5.0;
        private const double CurrentRawPerAmp = 1000.0;
        private const double CurrentBarFillHeight = 118.0;
        private const int MaxCanLogLines = 1000;

        private int _canPacketCount;

        public MainWindow()
        {
            InitializeComponent();

            _defaultConnectBackground = ConnectButton.Background;
            _defaultConnectForeground = ConnectButton.Foreground;
            _defaultStart1Background = StartMotor1Button.Background;
            _defaultStart1Foreground = StartMotor1Button.Foreground;
            _defaultStart2Background = StartMotor2Button.Background;
            _defaultStart2Foreground = StartMotor2Button.Foreground;

            _controller = new MotorController();
            _controller.Status += OnStatus;
            _controller.Error += OnError;
            _controller.Telemetry += OnTelemetry;
            _controller.Calibration += OnCalibration;
            _controller.ConnectionChanged += OnConnectionChanged;
            _controller.MotorEnabledChanged += OnMotorEnabledChanged;
            _controller.CanPacket += OnCanPacket;
            Closing += MainWindow_Closing;
            RefreshPorts();
        }

        private void Ui(Action action)
        {
            if (!Dispatcher.CheckAccess()) Dispatcher.Invoke(action);
            else action();
        }

        private void OnStatus(string text) { Ui(() => StatusTextBlock.Text = text); }
        private void OnError(string text) { Ui(() => StatusTextBlock.Text = "Ошибка: " + text); }

        private static string FmtInt(int? v) { return v.HasValue ? v.Value.ToString(CultureInfo.InvariantCulture) : "—"; }
        private static string FmtLimit(LimitState l, bool positive)
        {
            if (l == null) return "—";
            bool hit = positive ? l.Positive : l.Negative;
            return hit ? "СРАБОТАН" : "не сработан";
        }
        private static string FmtRaw(LimitState l)
        {
            if (l == null) return "—";
            return string.Format("0x{0:X8} ({0})", l.Raw);
        }

        private static double CurrentToAmps(int? raw)
        {
            if (!raw.HasValue) return 0.0;
            double amps = Math.Max(0.0, raw.Value / CurrentRawPerAmp);
            return Math.Min(CurrentMaxAmps, amps);
        }

        private static void UpdateCurrentBar(Border mask, TextBlock label, int? raw)
        {
            double amps = CurrentToAmps(raw);
            // Маска сверху закрывает незаполненную часть шкалы.
            mask.Height = CurrentBarFillHeight * (1.0 - amps / CurrentMaxAmps);
            label.Text = raw.HasValue
                ? amps.ToString("0.00", CultureInfo.InvariantCulture) + " А"
                : "— А";
        }

        private void OnTelemetry(TelemetryInfo t)
        {
            Ui(() =>
            {
                PositionTextBlock.Text = string.Format("{0} / {1}", FmtInt(t.Position1), FmtInt(t.Position2));
                CurrentTextBlock.Text = string.Format("{0} ({1}) / {2} ({3})",
                    FmtInt(t.Current1), t.CurrentSource1 ?? "?",
                    FmtInt(t.Current2), t.CurrentSource2 ?? "?");
                UpdateCurrentBar(CurrentMask1, CurrentAmp1TextBlock, t.Current1);
                UpdateCurrentBar(CurrentMask2, CurrentAmp2TextBlock, t.Current2);
                StatuswordTextBlock.Text = string.Format("{0} / {1}",
                    string.IsNullOrEmpty(t.Statusword1) ? "—" : t.Statusword1,
                    string.IsNullOrEmpty(t.Statusword2) ? "—" : t.Statusword2);

                // Концевые датчики читаются только у мотора 1.
                NegLimitTextBlock.Text = FmtLimit(t.Limits, false);
                PosLimitTextBlock.Text = FmtLimit(t.Limits, true);
                DiRawTextBlock.Text = FmtRaw(t.Limits);
            });
        }

        private void OnCalibration(CalibrationInfo c)
        {
            Ui(() =>
            {
                RangeTextBlock.Text = string.Format(
                    "Доступный диапазон (M1): {0} ед. | рабочие границы: {1} .. {2} (после нуля)",
                    c.Range, c.LowerTarget, c.UpperTarget);
                LowerTextBox.Text = c.LowerTarget.ToString(CultureInfo.InvariantCulture);
                UpperTextBox.Text = c.UpperTarget.ToString(CultureInfo.InvariantCulture);
            });
        }

        private void OnConnectionChanged(bool connected)
        {
            Ui(() =>
            {
                ConnectButton.Background = connected
                    ? new SolidColorBrush(Color.FromRgb(76, 175, 80))
                    : _defaultConnectBackground;
                ConnectButton.Foreground = connected ? Brushes.White : _defaultConnectForeground;
            });
        }

        private void OnMotorEnabledChanged(int motorId, bool enabled)
        {
            Ui(() =>
            {
                Button button = motorId == 1 ? StartMotor1Button : StartMotor2Button;
                Brush defaultBg = motorId == 1 ? _defaultStart1Background : _defaultStart2Background;
                Brush defaultFg = motorId == 1 ? _defaultStart1Foreground : _defaultStart2Foreground;

                button.Background = enabled ? new SolidColorBrush(Color.FromRgb(76, 175, 80)) : defaultBg;
                button.Foreground = enabled ? Brushes.White : defaultFg;
            });
        }

        private void OnCanPacket(CanLogEntry entry)
        {
            Ui(() =>
            {
                CanLogTextBox.AppendText(entry.ToString() + Environment.NewLine);
                _canPacketCount++;
                CanLogCounterTextBlock.Text = "Пакетов: " + _canPacketCount.ToString(CultureInfo.InvariantCulture);

                // Ограничиваем размер лога, чтобы окно не разрасталось.
                int lines = CanLogTextBox.LineCount;
                if (lines > MaxCanLogLines)
                {
                    int excessChars = CanLogTextBox.GetCharacterIndexFromLineIndex(lines - MaxCanLogLines);
                    if (excessChars > 0)
                    {
                        CanLogTextBox.Select(0, excessChars);
                        CanLogTextBox.SelectedText = "";
                        CanLogTextBox.Select(CanLogTextBox.Text.Length, 0);
                    }
                }

                CanLogTextBox.ScrollToEnd();
            });
        }

        private void ClearCanLog_Click(object sender, RoutedEventArgs e)
        {
            CanLogTextBox.Clear();
            _canPacketCount = 0;
            CanLogCounterTextBlock.Text = "Пакетов: 0";
        }

        private static int ParseInt(TextBox box, int fallback)
        {
            int value;
            return int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                ? value : fallback;
        }

        private static double ParseDouble(TextBox box, double fallback)
        {
            double value;
            return double.TryParse(box.Text.Trim().Replace(",", "."), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                ? value : fallback;
        }

        private CanBaud GetCanBaud()
        {
            int idx = CanBaudComboBox.SelectedIndex;
            if (idx < 0) idx = 2;
            return (CanBaud)(idx + 1);
        }

        private void RefreshPorts()
        {
            try
            {
                string current = (PortComboBox.Text ?? "").Trim();
                string[] ports = SerialPort.GetPortNames() ?? new string[0];
                Array.Sort(ports, StringComparer.OrdinalIgnoreCase);

                PortComboBox.ItemsSource = ports;

                if (ports.Length == 0)
                {
                    if (string.IsNullOrWhiteSpace(current)) PortComboBox.Text = "COM5";
                    return;
                }

                string selected = null;
                foreach (string p in ports)
                {
                    if (string.Equals(p, current, StringComparison.OrdinalIgnoreCase))
                    {
                        selected = p;
                        break;
                    }
                }
                if (selected == null) selected = ports[0];

                PortComboBox.SelectedItem = selected;
                PortComboBox.Text = selected;
            }
            catch
            {
                // Если получение списка портов недоступно, оставляем ручной ввод.
            }
        }

        private void PortComboBox_DropDownOpened(object sender, EventArgs e)
        {
            RefreshPorts();
        }

        private void Connect_Click(object sender, RoutedEventArgs e)
        {
            byte nodeId1;
            byte nodeId2;
            if (!byte.TryParse(NodeId1TextBox.Text.Trim(), out nodeId1) || !byte.TryParse(NodeId2TextBox.Text.Trim(), out nodeId2))
            {
                MessageBox.Show("Node ID должен быть числом 0..127.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            string portName = (PortComboBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(portName))
            {
                MessageBox.Show("Выберите COM-порт.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _controller.SendCommand("connect", new ConnectConfig
            {
                PortName = portName,
                NodeId1 = nodeId1,
                NodeId2 = nodeId2,
                CanBaud = GetCanBaud(),
                LogPath = string.IsNullOrWhiteSpace(LogPathTextBox.Text) ? "od124s_log.jsonl" : LogPathTextBox.Text.Trim(),
                LogInterval = Math.Max(0.1, ParseDouble(LogIntervalTextBox, 0.5))
            });
        }

        private void Disconnect_Click(object sender, RoutedEventArgs e) { _controller.SendCommand("disconnect", null); }
        private void CheckLimits_Click(object sender, RoutedEventArgs e) { _controller.SendCommand("check_limits", null); }

        private void StartMotor1_Click(object sender, RoutedEventArgs e) { _controller.SendCommand("start_motor", 1); }
        private void StartMotor2_Click(object sender, RoutedEventArgs e) { _controller.SendCommand("start_motor", 2); }

        private void Forward_Click(object sender, RoutedEventArgs e)
        {
            _controller.SendCommand("forward", Math.Abs(ParseInt(SpeedTextBox, 500)));
        }

        private void Backward_Click(object sender, RoutedEventArgs e)
        {
            _controller.SendCommand("backward", Math.Abs(ParseInt(SpeedTextBox, 500)));
        }

        private void Stop_Click(object sender, RoutedEventArgs e) { _controller.SendCommand("stop", null); }

        private void Calibrate_Click(object sender, RoutedEventArgs e)
        {
            int speed = Math.Abs(ParseInt(HomingSpeedTextBox, 200));
            if (speed <= 0)
            {
                MessageBox.Show("Скорость поиска должна быть > 0.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            _controller.SendCommand("calibrate", new CalibrateConfig
            {
                Speed = speed,
                TimeoutSec = Math.Max(1, ParseInt(HomingTimeoutTextBox, 60)),
                Margin = Math.Abs(ParseInt(MarginTextBox, 0))
            });
        }

        private void Cycle_Click(object sender, RoutedEventArgs e)
        {
            int lower = ParseInt(LowerTextBox, 0);
            int upper = ParseInt(UpperTextBox, 10000);
            int speed = Math.Abs(ParseInt(CycleSpeedTextBox, ParseInt(SpeedTextBox, 500)));
            if (lower >= upper)
            {
                MessageBox.Show("Нижняя позиция должна быть меньше верхней.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            _controller.SendCommand("cycle_start", new CycleConfig { Lower = lower, Upper = upper, Speed = speed });
        }

        private void MainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _controller.SendCommand("stop", null);
            _controller.SendCommand("disconnect", null);
            _controller.Dispose();
        }
    }
}
