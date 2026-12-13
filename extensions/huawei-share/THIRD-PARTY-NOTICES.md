# 华为分享插件的第三方组件

本插件为社区项目。华为、HarmonyOS 和华为分享等名称用于说明兼容性。设备面板中的手机、平板和电脑轮廓来自 [HarmonyOS Symbol](https://developer.huawei.com/consumer/cn/design/harmonyos-symbol/) 的 Regular 字形，见[字形来源](https://github.com/ErBWs/hm-symbol/blob/6a2a13eabe9382396b79fe7aea39fc1e06c8c691/HMSymbolVF.ttf)。

## Windows 界面

- [iNKORE.UI.WPF 1.2.8](licenses/iNKORE.UI.WPF.txt) 和 [iNKORE.UI.WPF.Modern 0.10.2.1](licenses/iNKORE.UI.WPF.Modern.txt) 提供 WPF 控件与样式。
- 构建和依赖打包使用 [Fody 6.8.0](licenses/Fody.txt) 和 [Costura.Fody 5.7.0](licenses/Costura.Fody.txt)。
- System.Diagnostics.DiagnosticSource 与 System.ValueTuple 随附 [.NET 许可](licenses/Microsoft.NET.txt)和[第三方组件声明](licenses/Microsoft.NET.ThirdParty.txt)。
- [Gravity UI 图标许可](licenses/GravityUI.Icons.txt)。

上述许可文件与本说明嵌入单文件安装包的 `DeskMonitor.HuaweiShare.Notices` 资源中。可从此目录获取插件源代码，使用 `dotnet build plugin.csproj -c Release -p:DisableFody=true` 构建使用外部程序集的版本。

## 独立传输程序

插件通过标准输入输出与独立进程通信。[传输组件归档](vendor/huawei-share-runtime.zip) 同时内嵌在安装包中，SHA-256 为 `7d5034711cc561dfa9b219cf0b1c79f4d681c90806eba2435f5449ad32f21930`。解压后，以下路径均相对于 `huawei-share-runtime/`。

- [NekoDrop Windows 桥接程序与适配层](https://github.com/zheznanohana/nekodrop/tree/b8173a9ac5766c9a1c46d295ccb93404c7dcbef2/installer/huaweishare) 和 [anDrop](https://github.com/TakeruF/androp/tree/e16323d9adfc14af0683b5e8f602a14760516e45) 的相关源码在 `huaweishare/`，随附 GPL-3.0-only 许可文本 `LICENSE`、`NOTICE.anDrop.md` 及 `SOURCE.txt`。DeskMonitor 的修改包括 Windows 文件读取、发送进度和完成确认处理。上游提交、构建步骤和修改见 [build_backend.py](build_backend.py) 与 [transport_patches.py](transport_patches.py)。
- [CPython 3.12.10 Windows x64 嵌入版](https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip) 的许可见 `python/LICENSE.txt`。
- cffi 2.1.1、cryptography 50.0.2 和 pycparser 3.12 的许可位于 `pydeps/` 下各自的 `.dist-info/licenses/` 目录。版本及校验信息见 [backend-requirements.txt](backend-requirements.txt)。
