using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace RouterFirmwareInstaller
{
    internal sealed class SshSystemSample
    {
        private static readonly char[] Whitespace = { ' ', '\t' };
        public string WorkingDirectory { get; private set; }
        public double? Uptime { get; private set; }
        public string Load { get; private set; }
        public double? CpuBusy { get; private set; }
        public double? CpuIdle { get; private set; }
        public double? MemoryUsed { get; private set; }
        public double? MemoryTotal { get; private set; }
        public double? SwapUsed { get; private set; }
        public double? SwapTotal { get; private set; }

        public static SshSystemSample Parse(string text, string workingDirectory)
        {
            var reading = new SshSystemSample { WorkingDirectory = workingDirectory };
            var memory = new Dictionary<string, double?>(StringComparer.Ordinal);
            foreach (var line in text.Split('\n'))
            {
                string[] fields = line.Trim().Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 2) continue;
                switch (fields[0])
                {
                    case "uptime": reading.Uptime = Number(fields[1]); break;
                    case "load":
                        if (fields.Length >= 4 && fields.Skip(1).Take(3).All(field => Number(field).HasValue))
                            reading.Load = String.Join(" / ", fields.Skip(1).Take(3));
                        break;
                    case "cpu":
                        var counters = fields.Skip(1).Take(8).Select(Number).ToArray();
                        if (counters.Length >= 4 && counters.All(counter => counter.HasValue))
                        {
                            reading.CpuIdle = counters[3] + (counters.Length > 4 ? counters[4] : 0);
                            reading.CpuBusy = counters.Sum() - reading.CpuIdle;
                        }
                        break;
                    default:
                        memory[fields[0]] = fields.Length == 3 && fields[2] == "kB" ? Number(fields[1]) : null;
                        break;
                }
            }
            reading.MemoryTotal = Value(memory, "MemTotal:");
            double? available = Value(memory, "MemAvailable:") ??
                (Value(memory, "MemFree:") + (Value(memory, "Buffers:") ?? 0) + (Value(memory, "Cached:") ?? 0) +
                 (Value(memory, "SReclaimable:") ?? 0) - (Value(memory, "Shmem:") ?? 0));
            reading.MemoryUsed = Used(reading.MemoryTotal, available);
            reading.SwapTotal = Value(memory, "SwapTotal:");
            reading.SwapUsed = Used(reading.SwapTotal, Value(memory, "SwapFree:"));
            return reading;
        }

        public double? CpuPercentSince(SshSystemSample previous)
        {
            if (previous == null) return null;
            double? busy = CpuBusy - previous.CpuBusy;
            double? idle = CpuIdle - previous.CpuIdle;
            if (!busy.HasValue || !idle.HasValue || busy < 0 || idle < 0 || busy + idle <= 0) return null;
            return 100 * busy / (busy + idle);
        }

        private static double? Number(string field)
        {
            double value;
            return Double.TryParse(field, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
                && !Double.IsInfinity(value) && value >= 0 && value <= 1e18 ? (double?)value : null;
        }

        private static double? Value(Dictionary<string, double?> fields, string key)
        {
            double? value;
            return fields.TryGetValue(key, out value) ? value : null;
        }

        private static double? Used(double? total, double? available)
        {
            return total.HasValue && available.HasValue ? Math.Max(0, Math.Min(total.Value, total.Value - available.Value)) : (double?)null;
        }
    }

    internal sealed class SshSystemMonitor
    {
        private readonly FrameworkElement view;
        private readonly DispatcherTimer timer;
        private readonly DispatcherTimer inputRefresh;
        private CancellationTokenSource activeRead;
        private SshSystemSample previous;
        private SshPanel target;

        public SshSystemMonitor(FrameworkElement view)
        {
            this.view = view;
            timer = new DispatcherTimer(DispatcherPriority.Background, view.Dispatcher) { Interval = TimeSpan.FromSeconds(12) };
            timer.Tick += async (sender, args) => await RefreshAsync();
            inputRefresh = new DispatcherTimer(DispatcherPriority.Background, view.Dispatcher) { Interval = TimeSpan.FromMilliseconds(800) };
            inputRefresh.Tick += async (sender, args) =>
            {
                if (activeRead != null) return;
                inputRefresh.Stop();
                await RefreshAsync();
            };
        }

        public void SetTarget(SshPanel device)
        {
            if (target == device) return;
            if (target != null) target.InputSent -= ScheduleInputRefresh;
            target = device;
            timer.Stop();
            inputRefresh.Stop();
            var pending = activeRead;
            activeRead = null;
            if (pending != null) pending.Cancel();
            previous = null;
            Show(null, null);
            if (target == null) return;
            target.InputSent += ScheduleInputRefresh;
            timer.Start();
            RefreshNow();
        }

        private async void RefreshNow() { await RefreshAsync(); }

        private void ScheduleInputRefresh()
        {
            inputRefresh.Stop();
            inputRefresh.Start();
        }

        private async Task RefreshAsync()
        {
            if (target == null || activeRead != null) return;
            var remote = target.Files();
            if (remote == null) return;
            using (var request = new CancellationTokenSource(TimeSpan.FromSeconds(SshSession.ConnectTimeoutSeconds + 10)))
            {
                activeRead = request;
                try
                {
                    var reading = await remote.ReadSystemAsync(request.Token);
                    if (activeRead != request || request.IsCancellationRequested) return;
                    Show(reading, reading.CpuPercentSince(previous));
                    target.ShowWorkingDirectory(reading.WorkingDirectory);
                    previous = reading;
                }
                catch (Exception problem)
                {
                    if (!(problem is IOException || problem is OperationCanceledException || problem is Win32Exception ||
                        problem is InvalidOperationException || problem is UnauthorizedAccessException)) throw;
                    if (activeRead == request)
                    {
                        target.ShowWorkingDirectoryFailure(problem is OperationCanceledException
                            ? "SSH 读取超时。下次采样会重试。" : problem.Message);
                    }
                }
                finally { if (activeRead == request) activeRead = null; }
            }
        }

        private void Show(SshSystemSample reading, double? cpu)
        {
            Text("UptimeValue", Duration(reading == null ? null : reading.Uptime));
            Text("LoadValue", reading == null ? null : reading.Load);
            SetMeter("Cpu", cpu, cpu.HasValue ? "已用 " + Percent(cpu.Value) + " · 空闲 " + Percent(100 - cpu.Value) :
                reading != null && reading.CpuBusy.HasValue ? "采样中" : null);
            SetCapacity("Memory", reading == null ? null : reading.MemoryUsed, reading == null ? null : reading.MemoryTotal);
            SetCapacity("Swap", reading == null ? null : reading.SwapUsed, reading == null ? null : reading.SwapTotal);
        }

        private void Text(string name, string value) { ((TextBlock)view.FindName(name)).Text = value ?? "—"; }

        private static string Duration(double? seconds)
        {
            if (!seconds.HasValue || seconds.Value > TimeSpan.MaxValue.TotalSeconds / 2) return null;
            var time = TimeSpan.FromSeconds(seconds.Value);
            return (time.Days > 0 ? time.Days + " 天 " : "") + time.ToString(@"hh\:mm");
        }

        private void SetMeter(string name, double? percent, string label)
        {
            Text(name + "Value", label);
            ((ProgressBar)view.FindName(name + "Meter")).Value = percent ?? 0;
        }

        private void SetCapacity(string name, double? used, double? total)
        {
            var details = (TextBlock)view.FindName(name + "Capacity");
            if (used.HasValue && total.HasValue && total.Value > 0)
            {
                double percent = 100 * used.Value / total.Value;
                SetMeter(name, percent, Percent(percent));
                details.Text = "已用 " + Size(used.Value) + " · 剩余 " + Size(total.Value - used.Value);
                details.ToolTip = "总量 " + Size(total.Value);
                details.Visibility = Visibility.Visible;
                return;
            }
            SetMeter(name, null, total == 0 ? "未启用" : null);
            details.Text = "";
            details.ToolTip = null;
            details.Visibility = Visibility.Collapsed;
        }

        private static string Percent(double percent) { return percent.ToString("0") + "%"; }

        private static string Size(double kib)
        {
            if (kib >= 1048576) return (kib / 1048576).ToString("0.#") + " GiB";
            if (kib > 0 && kib < 1024) return kib.ToString("0") + " KiB";
            return (kib / 1024).ToString("0") + " MiB";
        }
    }
}
