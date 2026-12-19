# DeskMonitor Plugins

[DeskMonitor](https://github.com/noxowin/deskmonitor) 的官方插件仓库。各插件可独立安装和构建，使用 [插件 API v1](docs/plugin-api.md)。

## 插件

| 插件 | 功能 | 下载 |
| --- | --- | --- |
| [外设电量](extensions/peripheral-battery) | 显示蓝牙和受支持的 2.4 GHz 外设电量，内置 BatteryHub 采集引擎 | [最新发布](https://github.com/noxowin/deskmonitor-plugins/releases?q=peripheral-battery) |
| [华为分享](extensions/huawei-share) | Windows x64 与支持华为分享的手机在局域网内互传文件，显示进度和速率 | [v0.1.11 预览版](https://github.com/noxowin/deskmonitor-plugins/releases/tag/huawei-share-v0.1.11-preview.1) |
| [LocalSend](extensions/localsend) | 局域网多文件收发与传输进度 | [v0.2.1 预览版](https://github.com/noxowin/deskmonitor-plugins/releases/tag/localsend-v0.2.1-preview.1) |
| [电脑电源](extensions/device-power) | 显示本机电池电量、充电状态和系统提供的剩余续航 | [0.1.0](https://github.com/noxowin/deskmonitor/releases/download/v0.3.0/device-power.plugin) |
| [今日进度](extensions/day-progress) | 显示今天已经过去的比例和距离午夜的时间 | [0.1.0](https://github.com/noxowin/deskmonitor/releases/download/v0.3.0/day-progress.plugin) |

在 DeskMonitor 的 **设置 → 模块 → 官方仓库** 安装或更新插件。也可在模块页点击 **导入插件** 选择下载的 `.plugin`，或将文件放到 `DeskMonitor.exe` 同目录的 `plugins/`。电脑电源和今日进度的下载来自 DeskMonitor 首发版本。

**外设电量 v0.3.2 需要 [DeskMonitor v0.5.0](https://github.com/noxowin/deskmonitor/releases/tag/v0.5.0) 或更高版本。** 升级后，在「外观 → 状态栏」拖动鼠标、键盘等设备分别排序。相邻的两个半行设备可以共用一列。暂未升级宿主时请保留 [v0.3.1](https://github.com/noxowin/deskmonitor-plugins/releases/tag/peripheral-battery-v0.3.1)。

## 构建

在 Windows 上使用 .NET SDK 构建，插件目标框架为 .NET Framework 4.8。可以构建整个仓库，也可以定位到单个插件项目。

```powershell
dotnet build DeskMonitor.Plugins.sln -c Release
dotnet build extensions/peripheral-battery/plugin.csproj -c Release
dotnet build extensions/huawei-share/plugin.csproj -c Release
```

每个插件自己的 `bin/Release/net48/` 目录会生成可直接分发的 `.plugin`。构建脚本和协议类型分别位于 `extensions/Directory.Build.targets` 和 `extensions/contract/`。

## 版本与许可

[DeskMonitor v0.5.1-preview.3](https://github.com/noxowin/deskmonitor/releases/tag/v0.5.1-preview.3) 支持这两个分享插件的文件右键入口。预览版需手动下载并在模块页导入。预览标签附加的后缀只标记发布渠道。

插件版本以各自的 `manifest.json` 为准。插件独立发布时使用 `<插件名>-v<版本>` 标签，例如 `peripheral-battery-v0.2.1`。同一插件的清单 ID 应在升级时保持稳定。

[外设电量发布工作流](https://github.com/noxowin/deskmonitor-plugins/actions/workflows/peripheral-battery.yml) 每天检查 [BatteryHub 原作者的 GitHub 正式发布](https://github.com/krisgfx9/Wireless-Device-Battery-Monitor/releases)，也支持手动触发。发现新版本时会校验便携包、打包对应源码，并在 Windows 验证插件采集和源码导出后提交更新、发布 `.plugin`。

本仓库以 [DeskMonitor v0.3.0 的插件源码](https://github.com/noxowin/deskmonitor/tree/v0.3.0/extensions) 为起点。自有插件代码见 [Apache-2.0 许可证](LICENSE)。第三方组件保留各自的许可，详见[外设电量组件说明](extensions/peripheral-battery/vendor/README.md)和[华为分享组件说明](extensions/huawei-share/THIRD-PARTY-NOTICES.md)。
