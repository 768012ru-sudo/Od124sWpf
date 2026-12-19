using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Od124sWpf
{
    public sealed class JsonLogger
    {
        private readonly object _lock = new object();

        public string FilePath { get; set; }
        public double IntervalSeconds { get; set; }
        private DateTime _lastWrite = DateTime.MinValue;

        public void Write(string command, int speedSet, int? position, int? current, string currentSource,
                          string statusword, int availableRange, bool force = false)
        {
            if (string.IsNullOrWhiteSpace(FilePath)) return;

            DateTime now = DateTime.Now;
            if (!force && (now - _lastWrite).TotalSeconds < IntervalSeconds) return;
            _lastWrite = now;

            var sb = new StringBuilder();
            sb.Append("{");
            sb.Append("\"time\":\"").Append(now.ToString("o", CultureInfo.InvariantCulture)).Append("\",");
            sb.Append("\"command\":\"").Append(Escape(command)).Append("\",");
            sb.Append("\"speed_set\":").Append(speedSet).Append(",");
            sb.Append("\"position\":").Append(position.HasValue ? position.Value.ToString(CultureInfo.InvariantCulture) : "null").Append(",");
            sb.Append("\"current\":").Append(current.HasValue ? current.Value.ToString(CultureInfo.InvariantCulture) : "null").Append(",");
            sb.Append("\"current_source\":\"").Append(Escape(currentSource ?? "")).Append("\",");
            sb.Append("\"statusword\":\"").Append(Escape(statusword ?? "")).Append("\",");
            sb.Append("\"available_range\":").Append(availableRange);
            sb.Append("}");

            lock (_lock)
            {
                File.AppendAllText(FilePath, sb.ToString() + Environment.NewLine, Encoding.UTF8);
            }
        }

        private static string Escape(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
        }
    }
}
