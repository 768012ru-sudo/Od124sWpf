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

        public MainWindow()
        {
            InitializeComponent();
            _defaultConnectBackground = ConnectButton.Background;
            _defaultConnectForeground = ConnectButton.Foreground;
            _controller = new MotorController();
            _controller.Status += OnStatus;
            _controller.Error += OnError;
            _controller.Telemetry += OnTelemetry;
            _controller.Calibration += OnCalibration;
            _controller.ConnectionChanged += OnConnectionChanged;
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

        private void OnTelemetry(TelemetryInfo t)
        {
            Ui(() =>
            {
                if (t.Position.HasValue) PositionTextBlock.Text = t.Position.Value.ToString(CultureInfo.InvariantCulture);
                if (t.Current.HasValue)
                    CurrentTextBlock.Text = string.Format("{0} ({1})", t.Current.Value, t.CurrentSource);
                if (!string.IsNullOrEmpty(t.Statusword)) StatuswordTextBlock.Text = t.Statusword;
                if (t.Limits != null)
                {
                    NegLimitTextBlock.Text = t.Limits.Negative ? "СРАБОТАН" : "не сработан";
                    PosLimitTextBlock.Text = t.Limits.Positive ? "СРАБОТАН" : "не сработан";
                    DiRawTextBlock.Text = string.Format("0x{0:X8} ({0})", t.Limits.Raw);
                }
            });
        }

        private void OnCalibration(CalibrationInfo c)
        {
            Ui(() =>
            {
                RangeTextBlock.Text = string.Format(
                    "Доступный диапазон: {0} ед. | рабочие границы: {1} .. {2} (после нуля)",
                    c.Range, c.LowerTarget, c.UpperTarget);
                LowerTextBox.Text = c.LowerTarget.ToString(CultureInfo.InvariantCulture);
                UpperTextBox.Text = c.UpperTarget.ToString(CultureInfo.InvariantCulture);
                PositionTextBlock.Text = c.LowerTarget.ToString(CultureInfo.InvariantCulture);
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
            byte nodeId;
            if (!byte.TryParse(NodeIdTextBox.Text.Trim(), out nodeId))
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
                NodeId = nodeId,
                CanBaud = GetCanBaud(),
                LogPath = string.IsNullOrWhiteSpace(LogPathTextBox.Text) ? "od124s_log.jsonl" : LogPathTextBox.Text.Trim(),
                LogInterval = Math.Max(0.1, ParseDouble(LogIntervalTextBox, 0.5))
            });
        }

        private void Disconnect_Click(object sender, RoutedEventArgs e) { _controller.SendCommand("disconnect", null); }
        private void CheckLimits_Click(object sender, RoutedEventArgs e) { _controller.SendCommand("check_limits", null); }
        private void Start_Click(object sender, RoutedEventArgs e) { _controller.SendCommand("start", null); }
        private void Stop_Click(object sender, RoutedEventArgs e) { _controller.SendCommand("stop", null); }

        private void Forward_Click(object sender, RoutedEventArgs e)
        {
            _controller.SendCommand("forward", Math.Abs(ParseInt(SpeedTextBox, 500)));
        }

        private void Backward_Click(object sender, RoutedEventArgs e)
        {
            _controller.SendCommand("backward", Math.Abs(ParseInt(SpeedTextBox, 500)));
        }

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
