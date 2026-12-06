<img src="docs/logo.png" alt="和弦窗图标" width="80">

# 和弦窗

**实时显示电脑所放音乐的和弦、级数、调性和节拍。所有识别在本地完成。**


## ✨ 功能特性

- 显示当前和弦、数字级数、罗马级数和最近的和弦走向。
- 显示大小调、调号和调内和弦。如和弦为调外和弦，会有调外的提示。
- 可以置顶窗口、锁定调性、暂停查看当前结果，也可以清空结果后重新识别。
- 安装识别模型后，可以用 BTC 识别和弦，用 Beat This! Live 显示 BPM 和拍点。

> 软件使用AI辅助编码


## 界面示例

![和弦窗显示当前和弦、级数、D 小调和 BPM](docs/overlay-chord-example.png)

![和弦窗标记当前的调外和弦](docs/overlay-out-of-scale-example.png)


## 🚀 快速开始

### 1. Windows 离线 Release

1. 从 Releases 下载 Windows x64 离线 ZIP，完整解压。
2. 双击 `HarmonyOverlay.exe`。包内已附带两个模型和 Python，启动时会自动生成配置。

### 2. 从源码构建

#### Windows

1. 安装 .NET 10 SDK，用 Windows 自带的 PowerShell 5.1 或 PowerShell 7，在仓库根目录运行：

   ```powershell
   .\scripts\Build-Windows.ps1
   ```

   构建时会从 NuGet 还原程序依赖，生成文件位于 `artifacts/windows-x64`。
2. 安装识别模型。准备 PowerShell 7 和 64 位 Python 3.13，在生成的程序目录运行：

   ```powershell
   pwsh -File .\scripts\Initialize-Models.ps1
   ```

   脚本会下载固定版本的 **BTC 170 类和弦模型**和 **Beat This! Live Zero**，校验 SHA-256，在 `LOCALAPPDATA` 下建立独立的 Python 环境和模型缓存，再写入模型配置。
3. 安装完成后，双击 `HarmonyOverlay.exe`，然后播放音乐。

   如果要把源码构建的程序打成 ZIP，在仓库根目录用同一个构建脚本指定新的输出目录和 ZIP 路径：

   ```powershell
   .\scripts\Build-Windows.ps1 -OutputDirectory .\artifacts\release-x64 -ZipPath .\artifacts\HarmonyOverlay-win-x64.zip
   ```

   逐文件复现标准包时，请使用相同的源码、.NET SDK 和 NuGet 依赖版本。Windows x64 发布验证使用 .NET SDK `10.0.404`。

#### macOS

1. 使用 Apple Silicon Mac、macOS 15 或更新版本，准备 .NET 10 SDK 和包含 macOS SDK 的 Xcode 或 Command Line Tools。在源码根目录运行：

   ```text
   dotnet publish src/Harmony.Desktop -c Release -r osx-arm64 --self-contained true -o artifacts/mac-arm64/publish
   ```

2. 构建完成后先安装模型。准备 PowerShell 7 和 arm64 Python 3.13，在源码根目录运行：

   ```text
   pwsh -File ./scripts/Initialize-Models.ps1 -Python python3.13 -AppDirectory ./artifacts/mac-arm64/HarmonyOverlay.app
   ```

   模型与配置保存在 `~/Library/Application Support/HarmonyOverlay`。
3. 安装完成后打开 `artifacts/mac-arm64/HarmonyOverlay.app`，按系统提示允许录制系统音频。

#### 模型安装脚本参数

Windows 使用默认构建输出时，也可以在源码根目录运行安装脚本。

| 参数               | 用途                    |
|------------------|-----------------------|
| `-RhythmOnly`    | 只安装节拍模型，和弦由内置算法识别     |
| `-ReplaceConfig` | 更新之前生成的模型配置           |
| `-BtcDirectory`  | 使用本机已有的兼容 BTC 资产      |
| `-Python`        | 指定 Python 3.13 的可执行文件 |
| `-AppDirectory`  | 指定程序所在目录              |
| `-CacheRoot`     | 指定模型和 Python 环境的存放位置  |


## 🗃️ 反馈与贡献

遇到问题欢迎提 Issue，也欢迎通过 Pull Request 提交修改。


## 📜 开源协议

项目代码采用 [MIT License](LICENSE)。第三方依赖和模型的来源及许可见 [第三方声明](THIRD_PARTY_NOTICES.md)。
