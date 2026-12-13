using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MonitorPlugin;

namespace HuaweiSharePlugin
{
    [DataContract]
    internal sealed class BackendEvent
    {
        [DataMember(Name = "event")] public string Kind { get; set; }
        [DataMember(Name = "protocol")] public string Transport { get; set; }
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "model")] public string Model { get; set; }
        [DataMember(Name = "sender")] public string Sender { get; set; }
        [DataMember(Name = "files")] public OfferedFile[] OfferedFiles { get; set; }
        [DataMember(Name = "names")] public string[] SavedNames { get; set; }
        [DataMember(Name = "state")] public string State { get; set; }
        [DataMember(Name = "reason")] public string Reason { get; set; }
        [DataMember(Name = "done")] public long Done { get; set; }
        [DataMember(Name = "total")] public long Total { get; set; }
    }

    [DataContract]
    internal sealed class OfferedFile
    {
        [DataMember(Name = "name")] public string Name { get; set; }
    }

    [DataContract]
    internal sealed class BackendCommand
    {
        [DataMember(Name = "do")] public string Kind { get; set; }
        [DataMember(Name = "id", EmitDefaultValue = false)] public string Id { get; set; }
        [DataMember(Name = "peer", EmitDefaultValue = false)] public string Peer { get; set; }
        [DataMember(Name = "files", EmitDefaultValue = false)] public string[] Files { get; set; }
        [DataMember(Name = "accept", EmitDefaultValue = false)] public bool? Accept { get; set; }
        [DataMember(Name = "on", EmitDefaultValue = false)] public bool? On { get; set; }
    }

    internal sealed class ShareNetwork
    {
        private ShareNetwork(NetworkInterface adapter, UnicastIPAddressInformation address, bool hardware)
        {
            Id = adapter.Id + "/" + address.Address;
            Name = adapter.Name;
            Address = address.Address;
            Prefix = address.PrefixLength;
            IsWifi = adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            IsHardware = hardware;
        }

        public string Name { get; }
        public string Id { get; }
        public IPAddress Address { get; }
        public int Prefix { get; }
        public bool IsWifi { get; }
        public bool IsHardware { get; }
        public bool IsPrivateLan
        {
            get
            {
                byte[] bytes = Address.GetAddressBytes();
                return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                    || (bytes[0] == 192 && bytes[1] == 168);
            }
        }
        public override string ToString() => $"{Name}  ({Address})";

        public static ShareNetwork[] Available()
        {
            var networks = new List<ShareNetwork>();
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up
                    || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback
                    || adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel
                    || !adapter.Supports(NetworkInterfaceComponent.IPv4))
                    continue;
                var properties = adapter.GetIPProperties();
                var ipv4 = properties.GetIPv4Properties();
                if (ipv4 == null) continue;
                bool hardware = PhysicalNetwork.IsConnectedHardware(ipv4.Index);
                foreach (var address in properties.UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork
                        && address.PrefixLength > 0 && address.PrefixLength < 32)
                        networks.Add(new ShareNetwork(adapter, address, hardware));
                }
            }
            return networks.OrderByDescending(item => item.IsHardware).ThenByDescending(item => item.IsPrivateLan)
                .ThenByDescending(item => item.IsWifi).ToArray();
        }
    }

    internal sealed class ShareBackend
    {
        private readonly Process _process;
        private readonly SemaphoreSlim _writeGate = new SemaphoreSlim(1);
        private string _lastError;
        private int _stopping;

        public ShareBackend(string runtime, ShareNetwork network, string destination)
        {
            string python = Path.Combine(runtime, BundledTransport.Python);
            string bridge = Path.Combine(runtime, BundledTransport.Bridge);
            var utf8 = new UTF8Encoding(false);
            var start = new ProcessStartInfo
            {
                FileName = python,
                Arguments = $"-I -X utf8 {Quote(bridge)} --address {network.Address} --prefix {network.Prefix}"
                    + $" --name {Quote(Environment.MachineName)} --folder {Quote(destination)}",
                WorkingDirectory = runtime,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = utf8,
                StandardErrorEncoding = utf8,
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            // The external worker derives its identity path from this environment variable.
            start.EnvironmentVariables["LOCALAPPDATA"] = Program.DataDirectory;
            _process = new Process { StartInfo = start };
            _process.OutputDataReceived += (_, e) => Receive(e.Data);
            _process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == "huawei: discovery on") ListeningChanged?.Invoke(true);
                else if (e.Data == "huawei: discovery off") ListeningChanged?.Invoke(false);
                else if (e.Data?.StartsWith("huawei: send stopped: last=", StringComparison.Ordinal) == true
                    || e.Data?.StartsWith("huawei: detail=huawei_send_worker_exited exit_code=", StringComparison.Ordinal) == true
                    || e.Data?.StartsWith("huawei: detail=huawei_send_performance ", StringComparison.Ordinal) == true)
                    RecordTransferDiagnostic(e.Data);
                else if (!string.IsNullOrWhiteSpace(e.Data)) Volatile.Write(ref _lastError, e.Data);
            };
            _process.Exited += (_, __) =>
            {
                // Wait for the readers so the last transfer event and diagnostic arrive before exit.
                try
                {
                    _process.WaitForExit();
                    if (Volatile.Read(ref _stopping) == 0)
                        Exited?.Invoke(Volatile.Read(ref _lastError), _process.ExitCode);
                }
                catch (InvalidOperationException) { }
            };
        }

        public event Action<BackendEvent> Message;
        public event Action<bool> ListeningChanged;
        public event Action<string, int> Exited;

        private static void RecordTransferDiagnostic(string note)
        {
            try
            {
                Directory.CreateDirectory(Program.DataDirectory);
                string path = Path.Combine(Program.DataDirectory, "transfer.log");
                var log = new FileInfo(path);
                string entry = $"{DateTimeOffset.Now:O} {note}{Environment.NewLine}";
                if (log.Exists && log.Length >= 64 * 1024) File.WriteAllText(path, entry, Encoding.UTF8);
                else File.AppendAllText(path, entry, Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Start()
        {
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            _process.EnableRaisingEvents = true;
        }

        public async Task SendAsync(BackendCommand command)
        {
            string line;
            using (var output = new MemoryStream())
            {
                Protocol.Write(output, command);
                line = Encoding.UTF8.GetString(output.ToArray());
            }
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _stopping) != 0) return;
                // Write UTF-8 directly, independent of the current Windows console code page.
                byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
                var input = _process.StandardInput.BaseStream;
                await input.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                await input.FlushAsync().ConfigureAwait(false);
            }
            finally { _writeGate.Release(); }
        }

        public Task StopAsync()
        {
            if (Interlocked.Exchange(ref _stopping, 1) != 0) return Task.CompletedTask;
            return Task.Run(() =>
            {
                using (_process)
                {
                    // EOF is the bridge's graceful shutdown command and cancels its active transfer.
                    try { _process.StandardInput.Close(); }
                    catch (IOException) { }
                    catch (InvalidOperationException) { }
                    try
                    {
                        if (!_process.WaitForExit(3000)) _process.Kill();
                    }
                    catch (InvalidOperationException) { }
                    catch (Win32Exception) { }
                }
            });
        }

        private void Receive(string line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.Length > 65536 || Volatile.Read(ref _stopping) != 0) return;
            try
            {
                using (var input = new MemoryStream(Encoding.UTF8.GetBytes(line), writable: false))
                {
                    var message = Protocol.Read<BackendEvent>(input);
                    if (message?.Transport == "huawei") Message?.Invoke(message);
                }
            }
            catch (SerializationException) { }
        }

        private static string Quote(string value)
        {
            var quoted = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char character in value)
            {
                if (character == '\\') { backslashes++; continue; }
                quoted.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes);
                quoted.Append(character);
                backslashes = 0;
            }
            return quoted.Append('\\', backslashes * 2).Append('"').ToString();
        }
    }
}
