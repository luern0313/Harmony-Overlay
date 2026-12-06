# 第三方依赖与可选模型

## 模型

源码构建版使用 `Initialize-Models.ps1` 一次安装 BTC 和 Beat This! Live Zero。

| 模型 | 代码许可 | 权重说明 |
| --- | --- | --- |
| Beat This! Live Zero | MIT 许可证 | 发布权重采用 MIT 许可证。 |
| BTC-ISMIR19 | MIT 许可证 | 作者公开提供 170 类权重，上游未单独说明权重的再分发许可。 |

Beat This! 的 CPU 适配将上游的提前编译调用改为由本项目适配器执行 PyTorch SDPA。

## 桌面依赖

构建时由 NuGet 还原 Avalonia、NAudio 等依赖，自包含发布包带 .NET 运行时。 [Avalonia](https://github.com/AvaloniaUI/Avalonia) · [NAudio](https://github.com/naudio/NAudio) · [.NET 运行时](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT)
