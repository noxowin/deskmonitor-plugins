using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using MonitorPlugin;
using Forms = System.Windows.Forms;

namespace HuaweiSharePlugin
{
    public sealed partial class ShareWindow : Window
    {
        private readonly ObservableCollection<Peer> _peers = new ObservableCollection<Peer>();
        private readonly DispatcherTimer _rateTimer;
        private readonly DispatcherTimer _ownerTimer;
        private readonly LiveReadingPublisher _status;
        private string[] _files = Array.Empty<string>();
        private string _destination;
        private ShareBackend _backend;
        private Transfer _transfer;
        private CompletedTransfer _completion;
        private Task<string> _prepareRuntime;
        private Task _disconnectTask = Task.CompletedTask;
        private bool _listening;
        private bool _changingConnection;
        private bool _closing;
        private bool _closed;
        private int _panelOwner;
        private bool _forceExit;

        public ShareWindow()
        {
            InitializeComponent();
            Icon = ShareSymbol.WindowImage();
            try { _status = new LiveReadingPublisher(Program.PluginId); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            Devices.ItemsSource = _peers;
            _destination = ReceiveFolderPreference.Load();
            ReceivePath.Text = _destination;
            _rateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _rateTimer.Tick += (_, __) => RenderRate();
            _ownerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _ownerTimer.Tick += (_, __) => CheckPanelOwner();
            LoadInterfaces();
            Interfaces.SelectionChanged += (_, __) => PublishStatus();
            RefreshButtons();
        }

        private void LoadInterfaces()
        {
            try
            {
                var networks = ShareNetwork.Available();
                Interfaces.ItemsSource = networks;
                Interfaces.SelectedItem = networks.FirstOrDefault(item => item.IsHardware);
                ConnectionStatus.Text = networks.Length == 0 ? "没有可用的 IPv4 网络，请连接局域网后再试。"
                    : Interfaces.SelectedItem == null ? "没有已连接的实体网卡，可在设置中手动选择网络。"
                    : "尚未开始发现。";
            }
            catch (System.Net.NetworkInformation.NetworkInformationException)
            {
                ConnectionStatus.Text = "无法读取本机网络，请连接局域网后再试。";
            }
        }

        private async void Connect_Click(object sender, RoutedEventArgs e) => await ToggleDiscoveryAsync();

        private async Task ToggleDiscoveryAsync()
        {
            if (_changingConnection) return;
            if (_backend == null) await ConnectAsync();
            else await DisconnectAsync("已停止发现。");
        }

        private async Task ConnectAsync()
        {
            if (_changingConnection || _closing) return;
            if (Interfaces.SelectedItem == null) LoadInterfaces();
            if (!(Interfaces.SelectedItem is ShareNetwork network))
            {
                PublishStatus();
                return;
            }
            _changingConnection = true;
            ConnectionStatus.Text = "正在准备传输组件…";
            RefreshButtons();
            try
            {
                _prepareRuntime = Task.Run(() => BundledTransport.Resolve(Program.DataDirectory));
                string runtime = await _prepareRuntime;
                if (_closing) return;
                Directory.CreateDirectory(_destination);
                var backend = new ShareBackend(runtime, network, _destination);
                backend.Message += message => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (ReferenceEquals(_backend, backend) && !_closing) ApplyMessage(message);
                }));
                backend.ListeningChanged += listening => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!ReferenceEquals(_backend, backend) || _closing) return;
                    _listening = listening;
                    if (!listening) _peers.Clear();
                    ConnectionStatus.Text = listening ? "正在发现设备，等待对方分享。"
                        : "所选网络暂不可用，请检查连接或切换到局域网适配器。";
                    RefreshButtons();
                }));
                backend.Exited += (error, exitCode) => Dispatcher.BeginInvoke(new Action(async () =>
                {
                    if (ReferenceEquals(_backend, backend) && !_closing)
                        await DisconnectAsync(BackendError(error, exitCode));
                }));
                _backend = backend;
                backend.Start();
                ConnectionStatus.Text = "正在启动设备发现…";
                RefreshButtons();
                await SendCommandAsync(new BackendCommand { Kind = "look", On = true });
            }
            catch (Exception ex)
            {
                if (!_closing) await DisconnectAsync(ex.Message);
            }
            finally
            {
                _prepareRuntime = null;
                _changingConnection = false;
                RefreshButtons();
            }
        }

        private async Task DisconnectAsync(string status)
        {
            var backend = _backend;
            _backend = null;
            _listening = false;
            _changingConnection = true;
            _peers.Clear();
            if (_transfer != null) EndTransfer("传输已中断。");
            ConnectionStatus.Text = status;
            RefreshButtons();
            _disconnectTask = backend?.StopAsync() ?? Task.CompletedTask;
            await _disconnectTask;
            _changingConnection = false;
            RefreshButtons();
        }

        private static string BackendError(string error, int exitCode)
        {
            if (error?.Contains("10048") == true)
                return "华为分享端口已被占用。请关闭其他正在监听的华为分享程序后重试。";
            if (error?.Contains("10013") == true)
                return "Windows 拒绝监听华为分享端口。请检查网络权限或端口占用。";
            return string.IsNullOrWhiteSpace(error)
                ? $"传输组件已退出（{exitCode}）。" : "传输组件已退出：" + ShortText(error, 180);
        }

        private async Task SendCommandAsync(BackendCommand command)
        {
            var backend = _backend;
            if (backend == null) return;
            try { await backend.SendAsync(command); }
            catch (Exception ex) when (ex is IOException || ex is InvalidOperationException)
            {
                if (ReferenceEquals(_backend, backend)) await DisconnectAsync("传输组件连接中断：" + ex.Message);
            }
        }

        private async void ApplyMessage(BackendEvent message)
        {
            if (string.IsNullOrWhiteSpace(message.Id)) return;
            switch (message.Kind)
            {
                case "peer":
                    var selected = Devices.SelectedItem as Peer;
                    var existing = _peers.FirstOrDefault(item => item.Id == message.Id);
                    var peer = new Peer(message.Id, ShortText(message.Name, 90), ShortText(message.Model, 60));
                    if (existing == null) _peers.Add(peer);
                    else
                    {
                        _peers[_peers.IndexOf(existing)] = peer;
                        if (ReferenceEquals(selected, existing)) Devices.SelectedItem = peer;
                    }
                    if (Devices.SelectedItem == null && _peers.Count == 1) Devices.SelectedItem = peer;
                    PublishStatus();
                    return;
                case "peer_gone":
                    var gone = _peers.FirstOrDefault(item => item.Id == message.Id);
                    if (gone != null) _peers.Remove(gone);
                    PublishStatus();
                    return;
                case "asked":
                    if (_transfer != null)
                    {
                        await SendCommandAsync(new BackendCommand { Kind = "answer", Id = message.Id, Accept = false });
                        return;
                    }
                    var sender = ShortText(message.Sender, 90);
                    _completion = null;
                    _transfer = new Transfer(message.Id, $"来自 {sender}", message.Total, awaitingConsent: true);
                    OfferText.Text = $"{sender} 请求发送 {message.OfferedFiles?.Length ?? 0} 个文件"
                        + (message.Total > 0 ? $"（{FormatBytes(message.Total)}）" : "") + "。";
                    TransferStatus.Text = "等待确认接收。";
                    ReceiveDecision.Visibility = Visibility.Visible;
                    RefreshButtons();
                    return;
            }

            if (_transfer?.Id != message.Id) return;
            switch (message.Kind)
            {
                case "incoming":
                    UpdateProgress(message);
                    break;
                case "stored":
                    string[] saved = message.SavedNames ?? Array.Empty<string>();
                    CompleteTransfer(saved, message.Total, _destination);
                    break;
                case "lost":
                    EndTransfer(message.Reason == "cancelled" ? "接收已取消或被拒绝。"
                        : "接收失败：" + ShortText(message.Reason, 120));
                    break;
                case "send":
                    switch (message.State)
                    {
                        case "preparing": UpdateSendPhase("正在准备文件", message.Total); break;
                        case "waiting": UpdateSendPhase("等待对方接收", message.Total); break;
                        case "sending": UpdateProgress(message); break;
                        case "confirming":
                            UpdateProgress(message);
                            UpdateSendPhase("等待对方确认接收完成", message.Total);
                            break;
                        case "sent":
                            _files = Array.Empty<string>();
                            FileSelection.Text = "尚未选择文件";
                            FileSelection.ToolTip = null;
                            CompleteTransfer(_transfer.FileNames, message.Total, null);
                            break;
                        case "declined": EndTransfer("对方拒绝接收。"); break;
                        case "cancelled": EndTransfer("发送已取消。"); break;
                        case "failed": EndTransfer("发送失败：" + ShortText(message.Reason, 120)); break;
                    }
                    break;
            }
        }

        private void PickFiles_Click(object sender, RoutedEventArgs e)
        {
            var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true };
            if (picker.ShowDialog(this) != true) return;
            _files = picker.FileNames;
            FileSelection.Text = _files.Length == 1 ? Path.GetFileName(_files[0]) : $"已选择 {_files.Length} 个文件";
            FileSelection.ToolTip = string.Join(Environment.NewLine, _files.Select(Path.GetFileName));
            RefreshButtons();
        }

        private async void Send_Click(object sender, RoutedEventArgs e)
        {
            if (Devices.SelectedItem is Peer peer) await SendFilesAsync(peer, _files);
        }

        private async Task SendFilesAsync(Peer peer, string[] files)
        {
            if (!_listening || _transfer != null || files == null || files.Length == 0
                || files.Any(file => string.IsNullOrWhiteSpace(file) || !Path.IsPathRooted(file))) return;
            _transfer = new Transfer(Guid.NewGuid().ToString("N"), $"发送给 {peer.Name}", 0)
            {
                FileNames = files.Select(Path.GetFileName).ToArray(),
                Phase = "正在准备文件",
            };
            BeginTransfer("正在准备文件…");
            await SendCommandAsync(new BackendCommand { Kind = "send", Id = _transfer.Id, Peer = peer.Id, Files = files });
        }

        private async void Accept_Click(object sender, RoutedEventArgs e) => await AnswerAsync(true);
        private async void Decline_Click(object sender, RoutedEventArgs e) => await AnswerAsync(false);

        private async Task AnswerAsync(bool accept)
        {
            var transfer = _transfer;
            if (transfer?.AwaitingConsent != true) return;
            transfer.AwaitingConsent = false;
            ReceiveDecision.Visibility = Visibility.Collapsed;
            if (accept) BeginTransfer("正在准备接收…");
            else TransferStatus.Text = "已拒绝，正在结束请求…";
            PublishStatus();
            await SendCommandAsync(new BackendCommand { Kind = "answer", Id = transfer.Id, Accept = accept });
        }

        private async void Cancel_Click(object sender, RoutedEventArgs e) => await CancelTransferAsync();

        private async Task CancelTransferAsync()
        {
            var transfer = _transfer;
            if (transfer == null || !CancelButton.IsEnabled) return;
            CancelButton.IsEnabled = false;
            PublishStatus();
            await SendCommandAsync(new BackendCommand { Kind = "cancel", Id = transfer.Id });
            await Task.Delay(TimeSpan.FromSeconds(5));
            if (ReferenceEquals(_transfer, transfer) && !_closing)
                await DisconnectAsync("传输未响应取消，已停止传输组件。");
        }

        private async void ChooseFolder_Click(object sender, RoutedEventArgs e) =>
            await ChooseFolderAsync(new System.Windows.Interop.WindowInteropHelper(this).Handle);

        private async Task ChooseFolderAsync(IntPtr owner)
        {
            if (_transfer != null || _changingConnection) return;
            using (var picker = new Forms.FolderBrowserDialog { SelectedPath = _destination })
            {
                var result = owner == IntPtr.Zero ? picker.ShowDialog() : picker.ShowDialog(new DialogOwner(owner));
                if (result != Forms.DialogResult.OK || _transfer != null || _closing || _changingConnection) return;
                try { ReceiveFolderPreference.Save(picker.SelectedPath); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
                {
                    TransferStatus.Text = "无法保存接收文件夹：" + ex.Message;
                    PublishStatus();
                    return;
                }
                _destination = picker.SelectedPath;
                ReceivePath.Text = _destination;
            }
            PublishStatus();
            if (_backend == null) return;
            await DisconnectAsync("正在更改接收位置…");
            if (!_closing) await ConnectAsync();
        }

        private sealed class DialogOwner : Forms.IWin32Window
        {
            public DialogOwner(IntPtr handle) => Handle = handle;
            public IntPtr Handle { get; }
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(_destination);

        private void OpenFolder(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception ex) { TransferStatus.Text = "无法打开接收文件夹：" + ex.Message; }
        }

        private void BeginTransfer(string status)
        {
            _completion = null;
            TransferStatus.Text = status;
            CancelButton.IsEnabled = true;
            TransferProgress.Visibility = Visibility.Visible;
            Progress.IsIndeterminate = true;
            Progress.Value = 0;
            Rate.Text = "";
            _transfer.Clock.Restart();
            _rateTimer.Start();
            RefreshButtons();
        }

        private void UpdateProgress(BackendEvent message)
        {
            if (_transfer.AwaitingConsent || TransferProgress.Visibility != Visibility.Visible) return;
            if (!_transfer.DataClock.IsRunning) _transfer.DataClock.Start();
            _transfer.Phase = null;
            if (message.Total > 0) _transfer.Total = message.Total;
            _transfer.Done = Math.Max(_transfer.Done, message.Done);
            TransferStatus.Text = _transfer.Title;
            Progress.IsIndeterminate = _transfer.Total <= 0 || _transfer.Done == 0;
            if (_transfer.Total > 0) Progress.Value = 100d * _transfer.Done / _transfer.Total;
        }

        private void UpdateSendPhase(string phase, long size)
        {
            _transfer.Phase = phase;
            if (size > 0) _transfer.Total = size;
            TransferStatus.Text = $"{phase} · {_transfer.Title}";
            PublishStatus();
        }

        private void RenderRate()
        {
            var transfer = _transfer;
            if (transfer == null) return;
            double seconds = transfer.Clock.Elapsed.TotalSeconds;
            if (seconds <= 0) return;
            var speed = (long)((transfer.Done - transfer.PreviousBytes) / seconds);
            transfer.Clock.Restart();
            transfer.PreviousBytes = transfer.Done;
            transfer.Rate = speed;
            string total = transfer.Total > 0 ? $" / {FormatBytes(transfer.Total)}" : "";
            Rate.Text = transfer.Phase == null
                ? $"{FormatBytes(transfer.Done)}{total}  ·  {FormatBytes(speed)}/s"
                : $"{FormatBytes(transfer.Done)}{total}";
            PublishStatus();
        }

        private void EndTransfer(string status)
        {
            _rateTimer.Stop();
            _transfer = null;
            ReceiveDecision.Visibility = Visibility.Collapsed;
            TransferProgress.Visibility = Visibility.Collapsed;
            TransferStatus.Text = status;
            RefreshButtons();
        }

        private void CompleteTransfer(string[] names, long finalBytes, string folder)
        {
            var transfer = _transfer;
            long total = finalBytes > 0 ? finalBytes : Math.Max(transfer.Done, transfer.Total);
            TimeSpan elapsed = transfer.DataClock.Elapsed;
            string summary = $"{transfer.Title} · {names.Length} 个文件 · {FormatBytes(total)}";
            if (elapsed.TotalSeconds >= 1)
            {
                string duration = elapsed.TotalMinutes < 1 ? $"{elapsed.TotalSeconds:0} 秒"
                    : $"{(int)elapsed.TotalMinutes} 分 {elapsed.Seconds} 秒";
                summary += $" · {duration} · 平均 {FormatBytes((long)(total / elapsed.TotalSeconds))}/s";
            }
            if (names.Length > 0) summary += " · " + ShortText(names[0], 72) + (names.Length > 1 ? " 等" : "");
            _completion = new CompletedTransfer(transfer.Id, folder == null ? "发送完成" : "接收完成", summary, folder);
            EndTransfer($"{_completion.Title}\n{summary}" + (folder == null ? "" : $"\n已保存至 {folder}"));
        }

        private void Devices_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshButtons();

        private void RefreshButtons()
        {
            if (SendButton == null) return; // SelectionChanged can run while XAML is loading.
            bool connected = _backend != null;
            ConnectButton.Content = connected ? "停止发现与接收" : "开始发现与接收";
            ConnectButton.IsEnabled = !_changingConnection && !_closing;
            Interfaces.IsEnabled = !connected && !_changingConnection && !_closing;
            Devices.IsEnabled = _listening && _transfer == null;
            PickFilesButton.IsEnabled = ChooseFolderButton.IsEnabled = _transfer == null && !_changingConnection;
            SendButton.IsEnabled = _listening && _transfer == null && _files.Length > 0 && Devices.SelectedItem is Peer;
            PublishStatus();
        }

        private void PublishStatus()
        {
            if (_status == null || _closing) return;
            var reading = new LiveReading
            {
                Id = Program.ReadingId,
                Panel = new DevicePanelState
                {
                    Discovering = _listening || _changingConnection,
                    Symbols = DeviceSymbols.Panel,
                    Devices = _peers.Select(peer => new PanelDevice
                    {
                        Id = peer.Id, Name = peer.Name, Detail = peer.Model, CanSend = _listening && _transfer == null,
                        Kind = peer.Model.Contains("手机") ? "phone" : peer.Model.Contains("平板") ? "tablet" : "computer",
                    }).ToArray(),
                    Actions = PanelActions(),
                    Settings = PanelSettings(),
                },
            };
            if (_transfer?.AwaitingConsent == true)
            {
                reading.State = "ready";
                reading.Badge = 1;
                reading.Value = "待接收";
                reading.Detail = OfferText.Text;
            }
            else if (_transfer != null && TransferProgress.Visibility == Visibility.Visible)
            {
                reading.State = _transfer.Receiving ? "receiving" : "sending";
                reading.BytesPerSecond = _transfer.Rate;
                reading.Value = _transfer.Phase ?? $"{FormatBytes(_transfer.Rate)}/s";
                reading.Detail = _transfer.Title + (_transfer.Phase != null
                    ? (_transfer.Total > 0 ? "  ·  " + FormatBytes(_transfer.Total) : "")
                    : "  ·  " + FormatBytes(_transfer.Done) + (_transfer.Total > 0 ? $" / {FormatBytes(_transfer.Total)}" : ""));
            }
            else
            {
                reading.State = _listening ? "ready" : null;
                reading.Value = _listening ? "等候分享" : _changingConnection ? "连接中" : "未开启";
                reading.Detail = TransferStatus.Text == "暂无传输" ? ConnectionStatus.Text : TransferStatus.Text;
                if (_completion != null)
                {
                    reading.Value = _completion.Title;
                    reading.Detail = _completion.Summary;
                }
                else if (reading.Detail.Contains("失败"))
                {
                    reading.State = "error";
                    reading.Badge = 0;
                }
            }
            _status.Publish(reading);
        }

        private PanelAction[] PanelActions()
        {
            if (_transfer?.AwaitingConsent == true)
                return new[]
                {
                    new PanelAction { Id = "accept", Label = "接收", Primary = true, Target = _transfer.Id },
                    new PanelAction { Id = "decline", Label = "拒绝", Target = _transfer.Id },
                };
            if (_transfer != null && TransferProgress.Visibility == Visibility.Visible && CancelButton.IsEnabled)
                return new[] { new PanelAction { Id = "cancel", Label = "取消传输", Target = _transfer.Id } };
            if (_completion?.Folder != null && _transfer == null)
                return new[] { new PanelAction { Id = "open-received", Label = "打开接收文件夹", Target = _completion.Id } };
            if (_backend == null && !_changingConnection)
                return new[] { new PanelAction { Id = "discover", Label = "搜索设备" } };
            return Array.Empty<PanelAction>();
        }

        private PanelSetting[] PanelSettings() => new[]
        {
            new PanelSetting
            {
                Id = "select-network", Title = "本机网络", Locked = !Interfaces.IsEnabled,
                Selected = (Interfaces.SelectedItem as ShareNetwork)?.Id,
                Choices = Interfaces.Items.OfType<ShareNetwork>()
                    .Select(network => new PanelSettingChoice { Id = network.Id, Label = network.ToString() }).ToArray(),
            },
            new PanelSetting
            {
                Title = "设备发现与接收", Description = ConnectionStatus.Text, Locked = !ConnectButton.IsEnabled,
                Actions = new[] { new PanelAction { Id = "toggle-discovery", Label = (string)ConnectButton.Content, Shortcut = true } },
            },
            new PanelSetting
            {
                Title = "接收文件夹", Description = _destination, Locked = !ChooseFolderButton.IsEnabled,
                Actions = new[]
                {
                    new PanelAction { Id = "choose-receive-folder", Label = "更改位置…" },
                    new PanelAction { Id = "open-receive-folder", Label = "打开接收文件夹", Shortcut = true },
                },
            },
        };

        internal async void ApplyPanelRequest(PanelRequest request)
        {
            if (_closing || _forceExit) return;
            switch (request.Action)
            {
                case "settings":
                    if (!IsVisible) Show();
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Activate();
                    return;
                case "configure":
                case "discover":
                    if (request.OwnerPid > 0)
                    {
                        _panelOwner = request.OwnerPid;
                        _ownerTimer.Start();
                    }
                    if (request.Action == "discover" && _backend == null) await ConnectAsync();
                    else PublishStatus();
                    return;
                case "select-network":
                    if (Interfaces.IsEnabled)
                    {
                        var network = Interfaces.Items.OfType<ShareNetwork>().FirstOrDefault(item => item.Id == request.Device);
                        if (network != null) Interfaces.SelectedItem = network;
                    }
                    return;
                case "toggle-discovery":
                    await ToggleDiscoveryAsync();
                    return;
                case "choose-receive-folder":
                    await ChooseFolderAsync(new IntPtr(request.OwnerWindow));
                    return;
                case "open-receive-folder":
                    OpenFolder(_destination);
                    return;
                case "send":
                    var peer = _peers.FirstOrDefault(item => item.Id == request.Device);
                    if (peer != null) await SendFilesAsync(peer, request.Files);
                    else
                    {
                        TransferStatus.Text = "这台设备已离开，请重新选择。";
                        PublishStatus();
                    }
                    return;
                case "accept":
                case "decline":
                    if (_transfer?.Id == request.Device) await AnswerAsync(request.Action == "accept");
                    return;
                case "cancel":
                    if (_transfer?.Id == request.Device) await CancelTransferAsync();
                    return;
                case "open-received":
                    if (_completion?.Folder != null && _completion.Id == request.Device) OpenFolder(_completion.Folder);
                    return;
            }
        }

        private void CheckPanelOwner()
        {
            try { using (Process.GetProcessById(_panelOwner)) { } }
            catch (ArgumentException)
            {
                _ownerTimer.Stop();
                _forceExit = true;
                Close();
            }
        }

        protected override async void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (_panelOwner > 0 && !_forceExit && !_closed)
            {
                e.Cancel = true;
                _ = Dispatcher.BeginInvoke(new Action(Hide));
                return;
            }
            if (_closed || (_backend == null && !_changingConnection)) return;
            e.Cancel = true;
            if (_closing) return;
            _closing = true;
            await Task.Yield();
            var preparation = _prepareRuntime;
            if (preparation != null)
            {
                try { await preparation; }
                catch (Exception) { } // ConnectAsync owns preparation errors.
            }
            if (_changingConnection) await _disconnectTask;
            if (_backend != null) await DisconnectAsync("正在停止传输组件…");
            _closed = true;
            Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            _ownerTimer.Stop();
            _status?.Dispose();
            base.OnClosed(e);
            Application.Current.Shutdown();
        }

        private static string ShortText(string value, int limit)
        {
            string text = string.IsNullOrWhiteSpace(value) ? "未知" : new string(value.Where(c => !char.IsControl(c)).Take(limit).ToArray());
            return string.IsNullOrWhiteSpace(text) ? "未知" : text;
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return $"{value:0.#} {units[unit]}";
        }

        private sealed class Peer
        {
            public Peer(string id, string name, string model) { Id = id; Name = name; Model = model; }
            public string Id { get; }
            public string Name { get; }
            public string Model { get; }
            public override string ToString() => $"{Name}  ·  {Model}";
        }

        private sealed class Transfer
        {
            public Transfer(string id, string title, long total, bool awaitingConsent = false)
            {
                Id = id;
                Title = title;
                Total = total;
                AwaitingConsent = awaitingConsent;
                Receiving = awaitingConsent;
            }
            public string Id { get; }
            public string Title { get; }
            public Stopwatch Clock { get; } = new Stopwatch();
            public Stopwatch DataClock { get; } = new Stopwatch();
            public string[] FileNames { get; set; }
            public string Phase { get; set; }
            public long PreviousBytes { get; set; }
            public long Done { get; set; }
            public long Total { get; set; }
            public long Rate { get; set; }
            public bool AwaitingConsent { get; set; }
            public bool Receiving { get; }
        }

        private sealed class CompletedTransfer
        {
            public CompletedTransfer(string id, string title, string summary, string folder)
            {
                Id = id;
                Title = title;
                Summary = summary;
                Folder = folder;
            }
            public string Id { get; }
            public string Title { get; }
            public string Summary { get; }
            public string Folder { get; }
        }
    }
}
