# 第三方组件与许可

本项目以 MIT 许可发布，详见 [LICENSE](LICENSE)。以下第三方组件随源码或产物分发，各自保持原有许可。

## 随源码分发

### 7-Zip（`vendor/7z/x64/7z.dll`）
- 版本：26.06（x64）
- 版权：Copyright (C) 1999-2026 Igor Pavlov
- 许可：主要代码为 GNU LGPL 2.1；部分代码为 LGPL 并附加 unRAR restriction；少量代码为 BSD 3-clause / BSD 2-clause
- 许可文本：`vendor/7z/x64/License.txt`（7-Zip 官方说明）、`vendor/7z/LICENSE-LGPL-2.1.txt`（LGPL 2.1 全文）
- 源码获取：https://www.7-zip.org/ （官方站提供对应版本的源码包）
- 可替换性：`7z.dll` 以独立动态库方式加载，未静态链接进主程序；使用者可用自行编译或获取的同版本库文件替换，符合 LGPL 对可替换库的要求。
- unRAR 条款：本项目仅调用 7-Zip 的解压能力，未使用其 RAR 相关代码实现压缩功能。

## 随产物分发

### .NET 8 运行时与 WPF
- 自包含发布（`dotnet publish --self-contained`）会把 .NET 运行时随产物一起分发。
- 版权：Microsoft Corporation；许可：MIT。
- 许可文本：https://github.com/dotnet/runtime/blob/main/LICENSE.TXT

## 仅用于构建，不随产物分发

- .NET 8 SDK（MIT）
- MinGW-w64（gcc 运行时例外条款 + 各组件许可）
- Inno Setup（Inno Setup License，允许免费分发由其生成的安装程序）
- 7-Zip 命令行（仅测试阶段校验压缩包，LGPL）