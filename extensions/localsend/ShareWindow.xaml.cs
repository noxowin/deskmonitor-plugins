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

namespace LocalSendPlugin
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
        private bool _failed;
        private bool _loadingInterfaces;
        private const int MaxFiles = 256;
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
            Interfaces.SelectionChanged += (_, __) =>
            {
                if (_loadingInterfaces || _backend != null) return;
                ConnectionStatus.Text = "已选择网络，点击“开始发现与接收”即可连接。";
                ShowNotice("暂无传输");
            };
            RefreshButtons();
        }

        private void LoadInterfaces()
        {
            _loadingInterfaces = true;
            try
            {
                string selected = (Interfaces.SelectedItem as ShareNetwork)?.Id;
                var networks = ShareNetwork.Available();
                Interfaces.ItemsSource = networks;
                Interfaces.SelectedItem = networks.FirstOrDefault(item => item.Id == selected)
                    ?? networks.FirstOrDefault(item => item.IsHardware);
                _failed = Interfaces.SelectedItem == null;
                ConnectionStatus.Text = networks.Length == 0 ? "未连接 IPv4 网络。连接局域网后请刷新网络。"
                    : _failed ? "未找到已连接的实体网卡，请在设置中手动选择网络。"
                    : "尚未开始发现。请在对方设备上打开 LocalSend 并启用加密。";
            }
            catch (System.Net.NetworkInformation.NetworkInformationException)
            {
                Interfaces.ItemsSource = null;
                _failed = true;
                ConnectionStatus.Text = "无法读取本机网络，请连接局域网后刷新网络。";
            }
            finally { _loadingInterfaces = false; }
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

        private async Task RefreshAsync()
        {
            if (!RefreshButton.IsEnabled || _closing || _transfer != null) return;
            _completion = null;
            _failed = false;
            TransferStatus.Text = "暂无传输";
            if (_backend == null) LoadInterfaces();
            else
            {
                ConnectionStatus.Text = "正在重新搜索同一局域网中的设备…";
                PublishStatus();
                await SendCommandAsync(new BackendCommand { Kind = "look", On = true });
            }
            RefreshButtons();
        }

        private void UpdateDiscoveryStatus()
        {
            ConnectionStatus.Text = $"本机：{Environment.MachineName}  ·  "
                + (_peers.Count == 0 ? "未发现设备，请确认对方已打开 LocalSend 并启用加密。"
                    : $"发现 {_peers.Count} 台设备，接收文件前会询问你。");
        }

        private async void Connect_Click(object sender, RoutedEventArgs e) => await ToggleDiscoveryAsync();

        private async Task ToggleDiscoveryAsync()
        {
            if (_changingConnection || _closing || _transfer != null) return;
            if (_backend == null) await ConnectAsync();
            else await DisconnectAsync("已停止发现。");
        }

        private async Task ConnectAsync()
        {
            if (_changingConnection || _closing || _transfer != null || _backend != null) return;
            _completion = null;
            TransferStatus.Text = "暂无传输";
            // Refresh DHCP addresses while keeping a still-valid manual network choice.
            LoadInterfaces();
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
                    if (listening) UpdateDiscoveryStatus();
                    else
                    {
                        _peers.Clear();
                        ConnectionStatus.Text = "网络暂不可用，请停止发现、刷新网络后重新连接。";
                    }
                    _failed = !listening;
                    RefreshButtons();
                }));
                backend.Exited += (error, exitCode) => Dispatcher.BeginInvoke(new Action(async () =>
                {
                    if (ReferenceEquals(_backend, backend) && !_closing)
                        await DisconnectAsync(BackendError(error, exitCode), failed: true);
                }));
                _backend = backend;
                backend.Start();
                ConnectionStatus.Text = "正在启动设备发现…";
                RefreshButtons();
                await SendCommandAsync(new BackendCommand { Kind = "look", On = true });
            }
            catch (Exception ex)
            {
                if (!_closing) await DisconnectAsync("无法开始发现：" + ex.Message, failed: true);
            }
            finally
            {
                _prepareRuntime = null;
                _changingConnection = false;
                RefreshButtons();
            }
        }

        private async Task DisconnectAsync(string status, bool failed = false)
        {
            var backend = _backend;
            _backend = null;
            _listening = false;
            _changingConnection = true;
            _peers.Clear();
            _completion = null;
            if (_transfer != null) EndTransfer("传输已中断：" + status, failed: true);
            else
            {
                _failed = failed;
                TransferStatus.Text = "暂无传输";
            }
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
                return "端口 53317 已被占用，请关闭其他 LocalSend 实例后重试。";
            if (error?.Contains("10013") == true)
                return "Windows 拒绝监听端口 53317。请检查专用网络权限或端口占用。";
            if (error?.Contains("10049") == true || error?.Contains("10051") == true)
                return "原网络已不可用，请刷新网络后重新选择。";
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
                if (ReferenceEquals(_backend, backend))
                    await DisconnectAsync("传输组件连接中断：" + ex.Message, failed: true);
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
                    var peer = new Peer(message.Id, ShortText(message.Name, 64), ShortText(message.Model, 56), message.Address);
                    if (existing?.Name == peer.Name && existing.Detail == peer.Detail) return;
                    if (existing == null) _peers.Add(peer);
                    else
                    {
                        _peers[_peers.IndexOf(existing)] = peer;
                        if (ReferenceEquals(selected, existing)) Devices.SelectedItem = peer;
                    }
                    if (Devices.SelectedItem == null && _peers.Count == 1) Devices.SelectedItem = peer;
                    if (_listening) UpdateDiscoveryStatus();
                    RefreshButtons();
                    return;
                case "peer_gone":
                    var gone = _peers.FirstOrDefault(item => item.Id == message.Id);
                    if (gone == null) return;
                    _peers.Remove(gone);
                    if (_listening) UpdateDiscoveryStatus();
                    RefreshButtons();
                    return;
                case "asked":
                    if (_transfer != null)
                    {
                        await SendCommandAsync(new BackendCommand { Kind = "answer", Id = message.Id, Accept = false });
                        return;
                    }
                    var sender = ShortText(message.Sender, 64);
                    if (!string.IsNullOrEmpty(message.Address)) sender += $"（{message.Address}）";
                    var offered = (message.OfferedFiles ?? Array.Empty<OfferedFile>())
                        .Select(item => ShortText(item?.Name, 360)).ToArray();
                    _completion = null;
                    _failed = false;
                    _transfer = new Transfer(message.Id, $"来自 {sender}", message.Total, awaitingConsent: true);
                    OfferFiles.ItemsSource = offered;
                    OfferText.Text = $"{sender} 请求发送 {offered.Length} 个文件（{FormatBytes(message.Total)}）"
                        + (offered.Length == 0 ? "" : "：" + PreviewName(offered[0]) + (offered.Length > 1 ? " 等" : ""));
                    TransferStatus.Text = "请核对发送方和文件清单后再接收。";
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
                    bool cancelled = message.Reason == "cancelled";
                    string reason = cancelled ? (_transfer.Declined ? "已拒绝接收。" : "接收已取消或请求已过期。")
                        : "接收失败：" + ShortText(message.Reason, 120);
                    EndTransfer(reason + PartialResult(message), failed: !cancelled);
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
                            if (_transfer.FromPicker) SetFiles(Array.Empty<string>());
                            CompleteTransfer(message.SavedNames ?? _transfer.FileNames, message.Total, null);
                            break;
                        case "declined": EndTransfer("对方拒绝接收。" + PartialResult(message)); break;
                        case "cancelled": EndTransfer("发送已取消。" + PartialResult(message)); break;
                        case "failed":
                            EndTransfer("发送失败：" + ShortText(message.Reason, 120) + PartialResult(message), failed: true);
                            break;
                    }
                    break;
            }
        }

        private string PartialResult(BackendEvent message)
        {
            int count = message.SavedNames?.Length ?? 0;
            if (count == 0) return "";
            return _transfer.Receiving ? $" 已保留 {count} 个接收完成的文件。" : $" 对方已确认接收 {count} 个文件。";
        }

        private static string PreviewName(string name) =>
            name.Length <= 80 ? name : ShortText(name, 50) + "…" + ShortText(name.Substring(name.Length - 28), 28);

        private void Files_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = PickFilesButton.IsEnabled && e.Data.GetDataPresent(DataFormats.FileDrop)
                ? e.AllowedEffects & DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Files_Drop(object sender, DragEventArgs e)
        {
            Files_DragOver(sender, e);
            if (e.Effects == DragDropEffects.Copy && e.Data.GetData(DataFormats.FileDrop) is string[] files)
                SetFiles(files);
        }

        private void ClearFiles_Click(object sender, RoutedEventArgs e) => SetFiles(Array.Empty<string>());

        private void PickFiles_Click(object sender, RoutedEventArgs e)
        {
            var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true };
            if (picker.ShowDialog(this) == true && PickFilesButton.IsEnabled && !_closing)
                SetFiles(picker.FileNames);
        }

        private void SetFiles(string[] files)
        {
            if (files.Length > MaxFiles)
            {
                ShowNotice($"单次最多发送 {MaxFiles} 个文件，请分批选择。", failed: true);
                return;
            }
            _files = files;
            ClearFilesButton.Visibility = files.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            FileSelection.Text = files.Length == 0 ? "可将文件拖到此窗口"
                : files.Length == 1 ? Path.GetFileName(files[0]) : $"已选择 {files.Length} 个文件";
            FileSelection.ToolTip = files.Length == 0 ? null : string.Join(Environment.NewLine, files.Take(8).Select(Path.GetFileName))
                + (files.Length > 8 ? $"{Environment.NewLine}另有 {files.Length - 8} 个文件" : "");
            RefreshButtons();
        }

        private async void Send_Click(object sender, RoutedEventArgs e)
        {
            if (Devices.SelectedItem is Peer peer) await SendFilesAsync(peer, _files);
        }

        private async Task SendFilesAsync(Peer peer, string[] files)
        {
            if (_transfer != null || _closing || _changingConnection) return;
            if (!_listening || files == null || files.Length == 0 || files.Length > MaxFiles
                || files.Any(file => string.IsNullOrWhiteSpace(file) || file.IndexOfAny(Path.GetInvalidPathChars()) >= 0
                    || !Path.IsPathRooted(file)))
            {
                ShowNotice(!_listening ? "请先开始设备发现。" : $"请选择 1 至 {MaxFiles} 个有效文件。", failed: true);
                return;
            }
            _transfer = new Transfer(Guid.NewGuid().ToString("N"), $"发送给 {peer.Name}", 0)
            {
                FromPicker = ReferenceEquals(files, _files),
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
            transfer.Declined = !accept;
            if (accept)
            {
                transfer.Phase = "正在准备接收";
                BeginTransfer("正在准备接收…");
            }
            else TransferStatus.Text = "已拒绝，正在结束请求…";
            PublishStatus();
            await SendCommandAsync(new BackendCommand { Kind = "answer", Id = transfer.Id, Accept = accept });
        }

        private async void Cancel_Click(object sender, RoutedEventArgs e) => await CancelTransferAsync();

        private async Task CancelTransferAsync()
        {
            var transfer = _transfer;
            if (transfer == null || transfer.AwaitingConsent || transfer.Declined || transfer.Cancelling) return;
            transfer.Cancelling = true;
            transfer.Phase = "正在取消";
            transfer.Rate = 0;
            TransferStatus.Text = "正在取消传输…";
            CancelButton.IsEnabled = false;
            PublishStatus();
            await SendCommandAsync(new BackendCommand { Kind = "cancel", Id = transfer.Id });
            await Task.Delay(TimeSpan.FromSeconds(5));
            if (ReferenceEquals(_transfer, transfer) && !_closing)
                await DisconnectAsync("传输未响应取消，已停止传输组件。可重新搜索设备。", failed: true);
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
                    ShowNotice("无法保存接收文件夹：" + ex.Message, failed: true);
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
            catch (Exception ex)
            {
                if (_transfer == null) ShowNotice("无法打开接收文件夹：" + ex.Message, failed: true);
            }
        }

        private void BeginTransfer(string status)
        {
            _completion = null;
            _failed = false;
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
            if (_transfer.AwaitingConsent || _transfer.Cancelling || TransferProgress.Visibility != Visibility.Visible) return;
            if (!_transfer.DataClock.IsRunning) _transfer.DataClock.Start();
            _transfer.Phase = null;
            _transfer.Total = message.Total;
            _transfer.Done = Math.Max(_transfer.Done, message.Done);
            TransferStatus.Text = _transfer.Title;
            Progress.IsIndeterminate = _transfer.Total <= 0;
            if (_transfer.Total > 0) Progress.Value = Math.Min(100d, 100d * _transfer.Done / _transfer.Total);
        }

        private void UpdateSendPhase(string phase, long size)
        {
            if (_transfer.Cancelling) return;
            _transfer.Phase = phase;
            _transfer.Rate = 0;
            _transfer.Total = size;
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
            transfer.Rate = transfer.Phase == null ? speed : 0;
            Rate.Text = transfer.Phase == null
                ? $"{transfer.ProgressText}  ·  {FormatBytes(speed)}/s"
                : transfer.Total > 0 ? FormatBytes(transfer.Total) : "";
            PublishStatus();
        }

        private void ShowNotice(string status, bool failed = false)
        {
            _completion = null;
            _failed = failed;
            TransferStatus.Text = status;
            PublishStatus();
        }

        private void EndTransfer(string status, bool failed = false)
        {
            _rateTimer.Stop();
            _transfer = null;
            _failed = failed;
            OfferFiles.ItemsSource = null;
            ReceiveDecision.Visibility = Visibility.Collapsed;
            TransferProgress.Visibility = Visibility.Collapsed;
            TransferStatus.Text = status;
            RefreshButtons();
        }

        private void CompleteTransfer(string[] names, long finalBytes, string folder)
        {
            var transfer = _transfer;
            long total = finalBytes;
            TimeSpan elapsed = transfer.DataClock.Elapsed;
            bool partial = !transfer.Receiving && names.Length < transfer.FileNames.Length;
            string count = partial ? $"对方仅接收 {names.Length}/{transfer.FileNames.Length} 个文件" : $"{names.Length} 个文件";
            string summary = $"{transfer.Title} · {count} · {FormatBytes(total)}";
            if (elapsed.TotalSeconds >= 1)
            {
                string duration = elapsed.TotalMinutes < 1 ? $"{elapsed.TotalSeconds:0} 秒"
                    : $"{(int)elapsed.TotalMinutes} 分 {elapsed.Seconds} 秒";
                summary += $" · {duration} · 平均 {FormatBytes((long)(total / elapsed.TotalSeconds))}/s";
            }
            if (names.Length > 0) summary += " · " + ShortText(names[0], 72) + (names.Length > 1 ? " 等" : "");
            string title = folder != null ? "接收完成" : partial ? "部分发送完成" : "发送完成";
            _completion = new CompletedTransfer(transfer.Id, title, summary, folder);
            EndTransfer($"{_completion.Title}\n{summary}" + (folder == null ? "" : $"\n已保存至 {folder}"));
        }

        private void Devices_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshButtons();

        private void RefreshButtons()
        {
            if (SendButton == null) return; // SelectionChanged can run while XAML is loading.
            bool connected = _backend != null;
            ConnectButton.Content = connected ? "停止发现与接收" : "开始发现与接收";
            bool idle = !_changingConnection && !_closing && _transfer == null;
            ConnectButton.IsEnabled = idle;
            Interfaces.IsEnabled = idle && !connected;
            RefreshButton.Content = connected ? "刷新设备" : "刷新网络";
            RefreshButton.IsEnabled = idle && (!connected || _listening);
            Devices.IsEnabled = idle && _listening && _peers.Count > 0;
            PickFilesButton.IsEnabled = ClearFilesButton.IsEnabled = ChooseFolderButton.IsEnabled = idle;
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
                        Id = peer.Id, Name = peer.Name, Detail = peer.Detail, CanSend = _listening && _transfer == null,
                        Kind = peer.Kind,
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
                    : "  ·  " + _transfer.ProgressText);
            }
            else
            {
                reading.State = _listening ? "ready" : null;
                reading.Value = _listening ? "等候分享" : _changingConnection ? "连接中" : "未开启";
                reading.Detail = _changingConnection || TransferStatus.Text == "暂无传输"
                    ? ConnectionStatus.Text : TransferStatus.Text;
                if (_completion != null)
                {
                    reading.Value = _completion.Title;
                    reading.Detail = _completion.Summary;
                }
                else if (_failed)
                {
                    reading.State = "error";
                    reading.Value = "需要处理";
                    reading.Badge = 0;
                }
            }
            // The shared snapshot has a 64 KiB ceiling. On a busy LAN prefer preserving
            // every addressable peer over publishing an oversized (silently dropped) update.
            if (reading.Panel.Devices.Length > 48)
            {
                using (var probe = new MemoryStream())
                {
                    Protocol.Write(probe, reading);
                    if (probe.Length > 63 * 1024)
                    {
                        foreach (var device in reading.Panel.Devices)
                        {
                            device.Name = ShortText(device.Name, 32);
                            device.Detail = ShortText(device.Detail, 16);
                        }
                    }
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
                    new PanelAction { Id = "review-offer", Label = "查看清单", Target = _transfer.Id },
                };
            if (_transfer != null && TransferProgress.Visibility == Visibility.Visible && CancelButton.IsEnabled)
                return new[] { new PanelAction { Id = "cancel", Label = "取消传输", Target = _transfer.Id } };
            if (_transfer != null || _changingConnection) return Array.Empty<PanelAction>();
            var refresh = _backend == null
                ? new PanelAction { Id = "discover", Label = "搜索设备" }
                : new PanelAction { Id = "refresh-devices", Label = "刷新设备" };
            if (_completion?.Folder != null)
                return new[] { new PanelAction { Id = "open-received", Label = "打开接收文件夹", Target = _completion.Id }, refresh };
            return _listening || _backend == null ? new[] { refresh } : Array.Empty<PanelAction>();
        }

        private PanelSetting[] PanelSettings() => new[]
        {
            new PanelSetting
            {
                Id = "select-network", Title = "本机网络", Locked = !Interfaces.IsEnabled,
                Description = _backend != null ? "停止发现后可切换网络。" : "请选择与对方设备相同的局域网。",
                Selected = (Interfaces.SelectedItem as ShareNetwork)?.Id,
                Choices = Interfaces.Items.OfType<ShareNetwork>()
                    .Select(network => new PanelSettingChoice { Id = network.Id, Label = network.ToString() }).ToArray(),
            },
            new PanelSetting
            {
                Title = "设备发现与接收", Description = ConnectionStatus.Text, Locked = !ConnectButton.IsEnabled,
                Actions = new[]
                {
                    new PanelAction { Id = _backend == null ? "start-discovery" : "stop-discovery", Label = (string)ConnectButton.Content, Shortcut = true },
                    new PanelAction { Id = _backend == null ? "refresh-networks" : "refresh-devices", Label = (string)RefreshButton.Content },
                },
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
                case "review-offer":
                    if (_transfer?.AwaitingConsent != true || request.Device != _transfer.Id) return;
                    goto case "settings";
                case "settings":
                    if (!IsVisible) Show();
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Activate();
                    if (_transfer?.AwaitingConsent == true) OfferFiles.Focus();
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
                case "refresh-networks":
                case "refresh-devices":
                    if ((request.Action == "refresh-networks") == (_backend == null)) await RefreshAsync();
                    return;
                case "start-discovery":
                case "stop-discovery":
                    if ((request.Action == "start-discovery") == (_backend == null)) await ToggleDiscoveryAsync();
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
                    else if (_transfer == null) ShowNotice("这台设备已离开，请刷新后重新选择。", failed: true);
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
            if (string.IsNullOrWhiteSpace(value)) return "未知";
            // Never let control or bidi override characters obscure a sender or file extension.
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < value.Length && text.Length < limit; ++i)
            {
                char c = value[i];
                if (char.IsSurrogatePair(value, i))
                {
                    if (text.Length + 2 > limit) break;
                    text.Append(c).Append(value[++i]);
                }
                else if (!char.IsControl(c) && !char.IsSurrogate(c)
                    && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)
                    text.Append(c);
            }
            return string.IsNullOrWhiteSpace(text.ToString()) ? "未知" : text.ToString().Trim();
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
            public Peer(string id, string name, string model, string address)
            {
                Id = id;
                Name = name;
                Kind = model.StartsWith("手机", StringComparison.Ordinal) ? "phone"
                    : model.StartsWith("平板", StringComparison.Ordinal) ? "tablet" : "computer";
                Detail = string.IsNullOrEmpty(address) ? model : address + " · " + model;
            }
            public string Id { get; }
            public string Name { get; }
            public string Detail { get; }
            public string Kind { get; }
            public override string ToString() => $"{Name}  ·  {Detail}";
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
            public bool Cancelling { get; set; }
            public bool Declined { get; set; }
            public bool FromPicker { get; set; }
            public string ProgressText => Total > 0
                ? $"{Math.Min(100L, Done * 100L / Total)}%  ·  {FormatBytes(Done)} / {FormatBytes(Total)}"
                : FormatBytes(Done);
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
