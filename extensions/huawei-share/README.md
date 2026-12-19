# 华为分享

在 Windows x64 上通过手机自带的华为分享与电脑互传文件。此项目由社区维护，与华为官方无隶属关系。不同机型和系统版本的兼容性可能不同。

## 安装与使用

下载 [v0.1.11 预览版](https://github.com/noxowin/deskmonitor-plugins/releases/tag/huawei-share-v0.1.11-preview.1)，在 [DeskMonitor v0.5.1-preview.3](https://github.com/noxowin/deskmonitor/releases/tag/v0.5.1-preview.3) 的 **设置 → 模块** 中导入。从 0.1.11 起，插件声明支持文件右键分享。在支持该功能的 DeskMonitor 中展开华为分享，开启「文件右键分享」，即可从资源管理器选择文件，在面板中选择设备并确认发送。插件也会在相应操作可用时提供设备发现和打开接收文件夹的菜单项。

如需使用正式版，建议使用 [DeskMonitor v0.5.0](https://github.com/noxowin/deskmonitor/releases/tag/v0.5.0) 或更新版本。打开 **设置 → 模块 → 官方仓库**，选择 `huawei-share`，或下载 [huawei-share.plugin](https://github.com/noxowin/deskmonitor-plugins/releases/download/huawei-share-v0.1.10/huawei-share.plugin)，在模块页点击 **导入插件**。安装后显示为「华为分享」。传输组件已内置，首次开始发现时解压到当前用户的 DeskMonitor 缓存目录，无需单独安装 Python。

1. 电脑和手机接入同一可信局域网，在手机上开启华为分享。若找不到手机，可临时打开「所有人可见」，传输后恢复原设置。
2. 点击任务栏图标发现附近设备。右上角的方格和信号图标切换设备头像和雷达。选好接收设备和文件后点 **发送**，由对方确认。打开 **设置** 可选择本机网络、接收位置，或停止发现。
3. 从手机发文件时，在手机的华为分享面板选电脑名称。任务栏出现红色角标后，点击图标打开面板并确认接收。同名文件保存为另一份。

任务栏只显示图标，收发时图标分层变色。鼠标悬停可查看状态和实时速率。传输使用私有 IPv4 局域网，监听需要 UDP 5684 和 TCP 38790–38819。Windows 防火墙若询问 Python 的网络权限，只需允许可信的专用网络。点击任务栏开始发现后，后台运行至在设置中停止发现或退出 DeskMonitor。

自动发现优先使用已连接的 Wi-Fi 或实体以太网。没有通用实体网卡时，可在设置里手动选择系统列出的接口。

## 构建

在仓库根目录执行以下命令，即可使用仓库内附带的传输组件独立打包。

```powershell
dotnet build extensions/huawei-share/plugin.csproj -c Release
```

安装包位于 `extensions/huawei-share/bin/Release/net48/huawei-share.plugin`。[第三方组件及许可说明](THIRD-PARTY-NOTICES.md)

## 配置与诊断

自定义接收目录保存在 `%LOCALAPPDATA%\DeskMonitor\HuaweiShare\receive-folder.txt`，跨版本保留。
传输诊断保存在 `%LOCALAPPDATA%\DeskMonitor\HuaweiShare\transfer.log`。发送成功时记录有效载荷、耗时、CPU 时间、数据准备、套接字写入、进度更新和完成确认的用时。Windows 提供 TCP 统计时一并记录延迟、重传和各发送受限状态的时间。发送失败时记录协议阶段和固定的原因代码。日志不含文件名、设备名和地址。

## 传输组件

Windows 发送进程先打开只允许共享读取的文件句柄，再发送邀请。接收方同意后，从这些句柄直接读取数据。发送端在写入一批 DFile 数据帧时准备下一批，套接字线程继续处理对端响应。约 256 KiB 的批次共用同一条 TCP 数据连接，该连接单独配置 2 MiB 发送缓冲。每帧大小和校验保持协议定义。[传输性能参考](https://github.com/Octopustank/huawei-share-linux/blob/main/docs/performance.md)

全部数据交给 TCP 后，面板显示「等待对方确认接收完成」。插件最多等三分钟，收到每个文件经认证的 DFile 完成确认才报告发送成功。[anDrop 协议记录](https://github.com/TakeruF/androp/blob/main/docs/huawei-share-research.md)

只有更新传输组件时才需重新生成依赖包，然后再构建插件。

```powershell
python extensions/huawei-share/build_backend.py extensions/huawei-share/vendor/huawei-share-runtime.zip
```

传输组件由 NekoDrop Windows 适配程序和 anDrop 华为分享实现组成，内嵌 ZIP 附有源码和许可。首次开始发现后，也可在 `%LOCALAPPDATA%\DeskMonitor\HuaweiShare\transport` 中查看。
