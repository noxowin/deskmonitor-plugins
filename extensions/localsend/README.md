# LocalSend（DeskMonitor 插件）

下载 [v0.2.1 预览版](https://github.com/noxowin/deskmonitor-plugins/releases/tag/localsend-v0.2.1-preview.1)，在 [DeskMonitor v0.5.1-preview.3](https://github.com/noxowin/deskmonitor/releases/tag/v0.5.1-preview.3) 的 **设置 → 模块** 中导入。从 0.2.1 起，插件声明支持文件右键分享。在支持该功能的 DeskMonitor 中展开 LocalSend，开启「文件右键分享」，即可从资源管理器选择文件，在面板中选择设备并确认发送。插件也会在相应操作可用时提供设备发现和打开接收文件夹的菜单项。

可在 DeskMonitor 的设备面板里发现同一 IPv4 局域网内的 LocalSend 客户端，选定设备后收发多个文件。对方确认前只发送文件名、类型和大小等必要信息，不发送实际文件。接收始终需要手动同意；未完成或校验失败的文件不保留，同名文件不会覆盖。默认保存到 `Downloads\LocalSend`，可在插件设置修改。

1. 在 DeskMonitor「设置 → 模块」中导入 `localsend.plugin`。
2. 电脑和手机接入同一可信局域网，手机打开 LocalSend（开启加密）。点击任务栏 LocalSend 图标，必要时在插件设置中选对应网卡。
3. 先用一份无敏感内容的小文件从电脑发到手机，再反向发送一次。确认时可在任务栏面板查看传输进度与速率。
4. Windows 若询问网络权限，只允许专用网络。默认发现使用 UDP 53317，收发使用 TCP 53317（端口被占用时会选用空闲端口）。建议不要在同一电脑同时开启官方 LocalSend 和此插件的发现。

首版支持 [LocalSend v2 的加密发现与上传流程](https://github.com/localsend/protocol)，不支持关闭加密、PIN、浏览器下载、文件夹及 IPv6。接入点隔离或阻止组播时无法发现。插件使用自己的设备证书和数据目录，不与华为分享共用状态，不连接中转服务器。

## v0.2.0

- 设备列表可刷新并区分同名设备；设置窗口支持拖放文件，不会自动发送。收到邀请可先查看文件清单。
- 发起和接收都可取消；等待确认或数据中途断开时会释放会话。中途取消不会删除已完整收到的文件，未完成文件不保留。部分成功只显示对方确认收到或本机实际保存的文件。
- 优先在同一个专用网络试一份小文件：电脑发送到手机、手机发回电脑、等待对方确认时取消一次。若找不到设备，确认对方打开了 LocalSend 并启用加密，再选对网卡或按「刷新设备」。这版仍不支持对端 PIN、浏览器下载及 IPv6。

## 构建与回归

Windows x64；使用 DeskMonitor 插件打包格式与 .NET Framework 4.8。修改插件代码、图标或 bridge.py 后，只需重新构建：

~~~powershell
dotnet build extensions/localsend/plugin.csproj -c Release
powershell -NoProfile -File extensions/localsend/verify_plugin.ps1
~~~

若缺少 vendor/localsend-runtime.zip，或需要更新嵌入式 Python 时，再运行 python extensions/localsend/build_runtime.py。它只从华为分享的运行包复制 Python、cryptography、cffi、pycparser 与各自的许可，不复制华为分享传输代码。build_runtime.py 支持 --source 指定原始运行包。

MSBuild 直接打包 bridge.py；解包缓存按 Python 运行包和传输脚本内容区分。验证脚本从成品提取并执行 --poll，再检查是否打包了当前版本的传输脚本、缓存能否修复及本机回环收发。验证脚本不启动 DeskMonitor 或扫描局域网，不替代手机实测。产物在 extensions/localsend/bin/Release/net48/localsend.plugin。

## 图标来源

设置窗口使用 LocalSend v1.19.1 的官方 [PNG](https://github.com/localsend/localsend/blob/v1.19.1/app/assets/img/logo-512.png)，Windows 可执行文件使用同版本的官方 [ICO](https://github.com/localsend/localsend/blob/v1.19.1/app/windows/runner/resources/app_icon.ico)。任务栏单色路径从官方 PNG 的轮廓转换，适配 DeskMonitor 的 48×48 单色图层和主题。图标归 LocalSend 项目，本插件不是其官方客户端；上游许可证见 LocalSend-LICENSE.txt。
