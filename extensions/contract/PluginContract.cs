using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MonitorPlugin
{
    [DataContract]
    public sealed class Manifest
    {
        [DataMember(Name = "apiVersion", IsRequired = true)] public int ApiVersion { get; set; }
        [DataMember(Name = "id", IsRequired = true)] public string Id { get; set; }
        [DataMember(Name = "name", IsRequired = true)] public string Name { get; set; }
        [DataMember(Name = "version", IsRequired = true)] public string Version { get; set; }
        [DataMember(Name = "minHostVersion", EmitDefaultValue = false)] public string MinHostVersion { get; set; }
        [DataMember(Name = "requiredCapabilities", EmitDefaultValue = false)] public string[] RequiredCapabilities { get; set; }
        [DataMember(Name = "description")] public string Description { get; set; }
        [DataMember(Name = "intervalSeconds", IsRequired = true)] public int IntervalSeconds { get; set; }
        [DataMember(Name = "inputFileName")] public string InputFileName { get; set; }
        [DataMember(Name = "inputFileLabel")] public string InputFileLabel { get; set; }
        [DataMember(Name = "openLabel")] public string OpenLabel { get; set; }
        [DataMember(Name = "liveStatus", EmitDefaultValue = false)] public bool LiveStatus { get; set; }
        [DataMember(Name = "devicePanel", EmitDefaultValue = false)] public bool DevicePanel { get; set; }
        // Opt in to host file entry points. A device panel alone may only display devices.
        [DataMember(Name = "fileShare", EmitDefaultValue = false)] public bool FileShare { get; set; }
        [DataMember(Name = "panelSettings", EmitDefaultValue = false)] public bool PanelSettings { get; set; }
        [DataMember(Name = "multiDisplayItems", EmitDefaultValue = false)] public bool MultiDisplayItems { get; set; }
        [DataMember(Name = "batteryPanel", EmitDefaultValue = false)] public bool BatteryPanel { get; set; }
    }

    [DataContract]
    public sealed class Reading
    {
        [DataMember(Name = "id", EmitDefaultValue = false)] public string Id { get; set; }
        [DataMember(Name = "label", IsRequired = true)] public string Label { get; set; }
        [DataMember(Name = "value", IsRequired = true)] public string Value { get; set; }
        [DataMember(Name = "detail")] public string Detail { get; set; }
        [DataMember(Name = "icon")] public string Icon { get; set; }
        [DataMember(Name = "showOnTaskbar", EmitDefaultValue = false)] public bool? ShowOnTaskbar { get; set; }
        [DataMember(Name = "battery", EmitDefaultValue = false)] public BatteryReading Battery { get; set; }
        [DataMember(Name = "iconOnly", EmitDefaultValue = false)] public bool IconOnly { get; set; }
        [DataMember(Name = "symbol", EmitDefaultValue = false)] public SymbolLayer[] Symbol { get; set; }
    }

    [DataContract]
    public sealed class SymbolLayer
    {
        [DataMember(Name = "path", IsRequired = true)] public string Path { get; set; }
        [DataMember(Name = "opacity", IsRequired = true)] public double Opacity { get; set; }
    }

    [DataContract]
    public sealed class LiveReading
    {
        [DataMember(Name = "id", IsRequired = true)] public string Id { get; set; }
        [DataMember(Name = "state", EmitDefaultValue = false)] public string State { get; set; }
        [DataMember(Name = "value", EmitDefaultValue = false)] public string Value { get; set; }
        [DataMember(Name = "detail", EmitDefaultValue = false)] public string Detail { get; set; }
        [DataMember(Name = "badge", EmitDefaultValue = false)] public int? Badge { get; set; }
        [DataMember(Name = "bytesPerSecond", EmitDefaultValue = false)] public long? BytesPerSecond { get; set; }
        [DataMember(Name = "panel", EmitDefaultValue = false)] public DevicePanelState Panel { get; set; }
    }

    [DataContract]
    public sealed class DevicePanelState
    {
        [DataMember(Name = "discovering")] public bool Discovering { get; set; }
        [DataMember(Name = "devices")] public PanelDevice[] Devices { get; set; }
        [DataMember(Name = "actions")] public PanelAction[] Actions { get; set; }
        [DataMember(Name = "symbols", EmitDefaultValue = false)] public DevicePanelSymbols Symbols { get; set; }
        [DataMember(Name = "settings", EmitDefaultValue = false)] public PanelSetting[] Settings { get; set; }
    }

    [DataContract]
    public sealed class PanelSetting
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "title")] public string Title { get; set; }
        [DataMember(Name = "description", EmitDefaultValue = false)] public string Description { get; set; }
        [DataMember(Name = "locked", EmitDefaultValue = false)] public bool Locked { get; set; }
        [DataMember(Name = "selected", EmitDefaultValue = false)] public string Selected { get; set; }
        [DataMember(Name = "choices", EmitDefaultValue = false)] public PanelSettingChoice[] Choices { get; set; }
        [DataMember(Name = "actions", EmitDefaultValue = false)] public PanelAction[] Actions { get; set; }
    }

    [DataContract]
    public sealed class PanelSettingChoice
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "label")] public string Label { get; set; }
    }

    [DataContract]
    public sealed class DevicePanelSymbols
    {
        [DataMember(Name = "phone", EmitDefaultValue = false)] public string Phone { get; set; }
        [DataMember(Name = "tablet", EmitDefaultValue = false)] public string Tablet { get; set; }
        [DataMember(Name = "computer", EmitDefaultValue = false)] public string Computer { get; set; }
    }

    [DataContract]
    public sealed class PanelDevice
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "kind")] public string Kind { get; set; }
        [DataMember(Name = "detail")] public string Detail { get; set; }
        [DataMember(Name = "canSend")] public bool CanSend { get; set; }
    }

    [DataContract]
    public sealed class PanelAction
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "label")] public string Label { get; set; }
        [DataMember(Name = "primary", EmitDefaultValue = false)] public bool Primary { get; set; }
        [DataMember(Name = "shortcut", EmitDefaultValue = false)] public bool Shortcut { get; set; }
        [DataMember(Name = "target", EmitDefaultValue = false)] public string Target { get; set; }
    }

    [DataContract]
    public sealed class PanelRequest
    {
        [DataMember(Name = "action", IsRequired = true)] public string Action { get; set; }
        [DataMember(Name = "device", EmitDefaultValue = false)] public string Device { get; set; }
        [DataMember(Name = "files", EmitDefaultValue = false)] public string[] Files { get; set; }
        [DataMember(Name = "ownerPid", EmitDefaultValue = false)] public int OwnerPid { get; set; }
        [DataMember(Name = "ownerWindow", EmitDefaultValue = false)] public long OwnerWindow { get; set; }
    }

    public static class PanelChannel
    {
        public const int MaxRequestBytes = 64 * 1024;
        private static readonly int Session = ReadSession();

        public static string Name(string id) => "DeskMonitor.PluginPanel." + Session + "." + id;

        private static int ReadSession()
        {
            using (var process = System.Diagnostics.Process.GetCurrentProcess()) return process.SessionId;
        }

        public static async Task SendAsync(string id, PanelRequest request)
        {
            using (var data = new MemoryStream())
            {
                Protocol.Write(data, request);
                if (data.Length > MaxRequestBytes) throw new InvalidDataException("操作数据过长。");
                using (var pipe = new NamedPipeClientStream(".", Name(id), PipeDirection.Out, PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification))
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1.5)))
                using (timeout.Token.Register(pipe.Dispose))
                {
                    // Closing the pipe is the sole cancellation path (net48).
                    await pipe.ConnectAsync(1000).ConfigureAwait(false);
                    data.Position = 0;
                    await data.CopyToAsync(pipe, 4096).ConfigureAwait(false);
                }
            }
        }
    }

    // The writer owns the lifetime. The host reads a bounded, read-only snapshot without
    // passing a file path, starting a process, or keeping the publisher alive after it closes.
    public sealed class LiveReadingPublisher : IDisposable
    {
        private const int Header = 8;
        private const int Capacity = 64 * 1024;
        private readonly MemoryMappedFile _mapping;
        private readonly MemoryMappedViewAccessor _view;
        private int _sequence;

        public LiveReadingPublisher(string pluginId)
        {
            _mapping = MemoryMappedFile.CreateNew(Name(pluginId), Capacity);
            try { _view = _mapping.CreateViewAccessor(); }
            catch { _mapping.Dispose(); throw; }
        }

        public void Publish(LiveReading reading)
        {
            byte[] bytes;
            using (var stream = new MemoryStream())
            {
                Protocol.Write(stream, reading);
                if (stream.Length > Capacity - Header) return;
                bytes = stream.ToArray();
            }

            // Odd sequence marks a write in progress. Both sides verify ordering before
            // accepting a snapshot. Keep zero reserved for a newly created mapping.
            int writing = _sequence == int.MaxValue - 1 ? 1 : _sequence + 1;
            _view.Write(0, writing);
            Thread.MemoryBarrier();
            _view.WriteArray(Header, bytes, 0, bytes.Length);
            _view.Write(4, bytes.Length);
            Thread.MemoryBarrier();
            _sequence = writing + 1;
            _view.Write(0, _sequence);
        }

        public static bool TryRead(string pluginId, out LiveReading reading) =>
            TryReadCached(pluginId, null, out reading);

        // Owned by one sampling poll. Never retain the mapping: its disappearance
        // tells us that the publisher has exited. A new publisher can reuse a sequence.
        internal sealed class ReadCache
        {
            internal int Sequence;
            internal byte[] Previous;
            internal byte[] Scratch;
            internal LiveReading Reading;

            internal void Clear()
            {
                Sequence = 0;
                Previous = Scratch = null;
                Reading = null;
            }

            internal bool Matches(int sequence, byte[] bytes)
            {
                if (sequence != Sequence || Previous?.Length != bytes.Length) return false;
                for (int i = 0; i < bytes.Length; i++)
                    if (bytes[i] != Previous[i]) return false;
                return true;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFileHandle OpenFileMappingW(uint access, bool inherit, string name);

        internal static bool TryReadCached(string pluginId, ReadCache cache, out LiveReading reading)
        {
            reading = null;
            string name = Name(pluginId);
            // Most interactive plugins are closed most of the time. Avoid a managed
            // FileNotFoundException every tick without keeping a publisher alive.
            if (cache != null && cache.Reading == null)
            {
                const uint fileMapRead = 0x0004;
                using (var probe = OpenFileMappingW(fileMapRead, false, name))
                    if (probe.IsInvalid) return true;
            }
            try
            {
                using (var mapping = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read))
                using (var header = mapping.CreateViewAccessor(0, Header, MemoryMappedFileAccess.Read))
                {
                    int sequence = header.ReadInt32(0);
                    if (sequence == 0 || (sequence & 1) != 0) return false;
                    Thread.MemoryBarrier();
                    int length = header.ReadInt32(4);
                    if (length <= 0 || length > Capacity - Header) return true;
                    var bytes = cache?.Scratch;
                    if (bytes?.Length != length) bytes = new byte[length];
                    using (var view = mapping.CreateViewAccessor(0, Header + length, MemoryMappedFileAccess.Read))
                        view.ReadArray(Header, bytes, 0, length);
                    Thread.MemoryBarrier();
                    if (header.ReadInt32(0) != sequence) return false;
                    if (cache != null && cache.Matches(sequence, bytes))
                    {
                        reading = cache.Reading;
                        cache.Scratch = bytes;
                        return true;
                    }
                    using (var stream = new MemoryStream(bytes, writable: false))
                        reading = Protocol.Read<LiveReading>(stream);
                    if (cache != null)
                    {
                        cache.Scratch = cache.Previous;
                        cache.Previous = bytes;
                        cache.Sequence = sequence;
                        cache.Reading = reading;
                    }
                }
            }
            catch (FileNotFoundException) { cache?.Clear(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException
                || ex is SerializationException || ex is ArgumentException || ex is System.Xml.XmlException) { }
            return true;
        }

        public void Dispose()
        {
            _view.Dispose();
            _mapping.Dispose();
        }

        private static string Name(string id) => @"Local\DeskMonitor.PluginStatus." + id;
    }

    [DataContract]
    public sealed class BatteryReading
    {
        [DataMember(Name = "percent", EmitDefaultValue = false)] public int? Percent { get; set; }
        [DataMember(Name = "charging", EmitDefaultValue = false)] public bool Charging { get; set; }
        [DataMember(Name = "stale", EmitDefaultValue = false)] public bool Stale { get; set; }
    }

    [DataContract]
    public sealed class Report
    {
        [DataMember(Name = "readings", IsRequired = true)] public Reading[] Readings { get; set; }
        [DataMember(Name = "message", EmitDefaultValue = false)] public string Message { get; set; }
    }

    public static class Protocol
    {
        public const int Version = 1;
        public const string PollArgument = "--poll";
        public const string OpenArgument = "--open";
        public const string PanelArgument = "--panel";
        public const string ConfigureArgument = "--configure";
        public const string InputFileVariable = "MONITOR_PLUGIN_INPUT_FILE";

        public static T Read<T>(Stream stream) =>
            (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);

        public static void Write<T>(Stream stream, T value) =>
            new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
    }
}
