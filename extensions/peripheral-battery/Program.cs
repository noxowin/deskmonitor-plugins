using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MonitorPlugin;

namespace PeripheralBatteryPlugin
{
    internal sealed class PeripheralBatteryReading
    {
        public PeripheralBatteryReading(string name, string connection, int? percent, string status, string id,
            string kind = null, bool charging = false, bool stale = false)
        {
            Name = name;
            Connection = connection;
            Percent = percent;
            Status = status;
            Id = id;
            Kind = kind;
            Charging = charging;
            Stale = stale;
        }
        public string Name { get; }
        public string Connection { get; }
        public int? Percent { get; }
        public string Status { get; }
        public string Id { get; }
        public string Kind { get; }
        public bool Charging { get; }
        public bool Stale { get; }

        public Reading ToReading()
        {
            string label = Name.ToLowerInvariant();
            string icon = Kind switch
            {
                "headset" => "headphones", "keyboard" => "keyboard", "mouse" => "mouse", "gamepad" => "gamepad",
                _ => Regex.IsMatch(label, "headphone|headset|earbud|airpods|freebuds|galaxy buds|耳机|耳麦") ? "headphones"
                : Regex.IsMatch(label, "keyboard|keychron|键盘") ? "keyboard"
                : Regex.IsMatch(label, "mouse|鼠标") ? "mouse"
                : Regex.IsMatch(label, "controller|dualshock|dualsense|gamepad|game.?sir|xbox|手柄")
                    || Connection.StartsWith("Xbox Wireless", StringComparison.OrdinalIgnoreCase) ? "gamepad" : "battery",
            };
            return new Reading
            {
                Id = Id,
                Label = Name,
                Icon = icon,
                Battery = new BatteryReading { Percent = Percent, Charging = Charging, Stale = Stale },
                Value = Percent.HasValue ? $"{Percent}%" : Status,
                Detail = Percent.HasValue && !string.IsNullOrEmpty(Status) ? $"{Connection} · {Status}" : Connection,
                ShowOnTaskbar = Percent.HasValue || Status == "低" || Status == "极低" || Status == "中"
                    || Status == "良好" || Status == "高" || Status == "满电" || Status == "已耗尽",
            };
        }
    }

    internal static class Program
    {
        internal static readonly string DataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskMonitor", "peripheral-battery");
        private const int MaxOutputBytes = 64 * 1024;

        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--export-third-party")
            {
                BundledBatteryBackend.ExportThirdParty(args[1]);
                return 0;
            }
            if (args.Length != 1 || args[0] != Protocol.PollArgument) return 2;
            var devices = new List<PeripheralBatteryReading>();
            string message = null;
            try
            {
                var readings = ReadWirelessBattery(BundledBatteryBackend.ResolveExecutable());
                if (readings == null) message = "内置采集引擎暂不可用。";
                else devices.AddRange(readings);
            }
            catch (Exception)
            {
                message = "内置采集引擎暂不可用。";
            }
            try
            {
                var ids = new HashSet<string>(devices.Select(device => device.Id), StringComparer.OrdinalIgnoreCase);
                var names = new HashSet<string>(devices.Where(device => device.Connection.StartsWith("蓝牙", StringComparison.Ordinal))
                    .Select(device => device.Name), StringComparer.OrdinalIgnoreCase);
                foreach (var bluetooth in BluetoothBatteryInterop.Read())
                    if (!names.Contains(bluetooth.Name) && ids.Add(bluetooth.Id)) devices.Add(bluetooth);
            }
            catch (System.ComponentModel.Win32Exception) { }

            // Both collectors may report a receiver. Use the same stable identity for
            // history and the host's independently configurable display items.
            devices = devices.Where(device => !string.IsNullOrWhiteSpace(device.Id))
                .GroupBy(device => device.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()).ToList();
            ReceiverBatteryHistory.Apply(devices, DataDirectory);
            if (devices.Count == 0 && message == null) message = "暂无可读取电量的外设。";
            Protocol.Write(Console.OpenStandardOutput(), new Report
            {
                Readings = devices.OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Take(64).Select(device => device.ToReading()).ToArray(),
                Message = message,
            });
            return 0;
        }

        private static PeripheralBatteryReading[] ReadWirelessBattery(string path)
        {
            using (var process = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                Arguments = "--json",
                WorkingDirectory = Path.GetDirectoryName(path),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            }))
            {
                try
                {
                    var output = ReadOutputAsync(process.StandardOutput.BaseStream);
                    if (!process.WaitForExit(12000) || process.ExitCode != 0 || !output.Wait(1000)) return null;
                    return output.Result == null ? null : Parse(output.Result);
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        try { process.Kill(); }
                        catch (InvalidOperationException) { }
                    }
                }
            }
        }

        private static async Task<string> ReadOutputAsync(Stream stream)
        {
            using (var memory = new MemoryStream())
            {
                var buffer = new byte[4096];
                for (int count; (count = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0;)
                {
                    if (memory.Length + count > MaxOutputBytes) return null;
                    memory.Write(buffer, 0, count);
                }
                return Encoding.UTF8.GetString(memory.ToArray());
            }
        }

        internal static PeripheralBatteryReading[] Parse(string text)
        {
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(text)))
                return Protocol.Read<UpstreamDevice[]>(stream)?
                    .Where(device => device != null && !string.IsNullOrWhiteSpace(device.Key) && !string.IsNullOrWhiteSpace(device.Name))
                    .GroupBy(device => device.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First().ToReading()).ToArray();
        }

        [DataContract]
        private sealed class UpstreamDevice
        {
            [DataMember(Name = "key", IsRequired = true)] public string Key { get; set; }
            [DataMember(Name = "name", IsRequired = true)] public string Name { get; set; }
            [DataMember(Name = "via")] public string Via { get; set; }
            [DataMember(Name = "kind")] public string Kind { get; set; }
            [DataMember(Name = "percent", IsRequired = true)] public int Percent { get; set; }
            [DataMember(Name = "level")] public string Level { get; set; }
            [DataMember(Name = "detail")] public string Detail { get; set; }
            [DataMember(Name = "charging")] public bool Charging { get; set; }
            [DataMember(Name = "asleep")] public bool Asleep { get; set; }
            [DataMember(Name = "connected", IsRequired = true)] public bool Connected { get; set; }
            [DataMember(Name = "millivolts")] public int Millivolts { get; set; }

            public PeripheralBatteryReading ToReading()
            {
                int? percent = Connected && !Asleep && Percent >= 0 && Percent <= 100 ? Percent : (int?)null;
                string level = Level switch
                {
                    "Empty" => "已耗尽", "Critical" => "极低", "Low" => "低", "Medium" => "中", "Good" => "良好",
                    "High" => "高", "Full" => "满电", _ => string.IsNullOrEmpty(Level) ? "未知" : Level,
                };
                string status = !Connected ? "未连接" : Asleep ? "休眠" : percent.HasValue
                    ? string.Join(" · ", new[] { Charging ? (percent == 100 ? "已充满" : "充电中") : "",
                        Detail, Millivolts > 0 ? $"{Millivolts} mV" : "" }.Where(value => !string.IsNullOrEmpty(value)))
                    : level;
                return new PeripheralBatteryReading(Name.Trim(), (Via ?? "").Replace("Bluetooth", "蓝牙"), percent,
                    status, Key, Kind, Charging, !Connected || Asleep);
            }
        }
    }
}
