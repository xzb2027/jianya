# 简压

> Windows 本地压缩 / 解压工具：7-Zip 内核 + 自包含 WPF 界面。

**[下载最新版](https://github.com/xzb2027/jianya/releases/latest)** · 安装包 `Jianya_v2027.1.2_Setup.exe` / 绿色版 `Jianya_v2027.1.2_Portable.zip`

- **平台**：Windows 10/11 x64
- **Code signing policy**：[签名政策（CODE_SIGNING_POLICY.md）](CODE_SIGNING_POLICY.md)
- **内核**：7-Zip 官方 `7z.dll`（26.06 x64）
- **界面**：C# WPF（.NET 8，自包含发布，无需另装运行时）
- **主题**：简记 7 套配色 + 跟随系统
- **形态**：绿色版 / Inno Setup 安装包

![简压主界面](docs/previews/main.png)

## 这是什么

简压把 7-Zip 的压缩 / 解压能力做成桌面窗口：支持 7z / zip 压缩解压、加密、分卷、包内目录浏览、智能解压和资源管理器右键命令；常用操作在图形界面完成，所有文件都在本机处理，不需要联网。

## 主要功能

- 7z / zip 压缩与解压，支持 7z 加密文件名、zip AES256 加密
- 包内目录层级浏览、8 种视图与详细信息列定制
- 解压到、智能解压、解压 / 压缩后删除（移入回收站）、分卷压缩 / 切卷
- 高级压缩：密码强度提示、压缩等级、可选压缩后 SHA-256 / SHA-512 / SHA-1 / MD5 哈希
- 系统右键菜单与 22 种格式文件关联
- 解压安全护栏：拦截路径穿越、绝对路径、ADS、符号链接与重解析点，检查目标盘空间并熔断

## 快速开始

1. 在 [Releases](https://github.com/xzb2027/jianya/releases/latest) 下载安装包或绿色版。
2. 安装版按向导安装；绿色版解压后直接运行 `简压.exe`。
3. 拖入压缩包，或通过资源管理器右键使用；可在设置里启用右键菜单和文件关联。

## 更多预览

高级压缩勾选「压缩完成后显示哈希值」（SHA-256）及压缩完成后的结果框（带「复制哈希值」按钮）：

![高级压缩哈希选项](docs/previews/hash_advanced_checked_raw.png)

![压缩完成哈希结果与复制按钮](docs/previews/hash_result_copied_raw.png)

22 种支持格式的图标总览：

![格式图标总览](docs/previews/icons_v8_all22.png)

## 快速编译

需要：Windows x64、PowerShell 7、.NET 8 SDK（x64）、w64devkit `g++`（或 VS 2022「x64 Native Tools」）。`7z.dll` 与图标资源已随包附带；安装包另需 Inno Setup 7（可选），冒烟测试另需 `7z.exe`（可选）。

```powershell
# 在源码包根目录执行：编译原生桥 → 编译应用 → 自包含发布绿色版
pwsh -ExecutionPolicy Bypass -File .\build.ps1
# 可选：编译并跑冒烟（84 项）/ 压力（20 项）/ 生成安装包
pwsh -ExecutionPolicy Bypass -File .\build.ps1 -RunSmoke -WithInstaller
```

默认产物：`dist\简压_v2027.1.2_绿色版\简压.exe`（解压即用，整目录可拷走）；安装包产物：`releases\简压_v2027.1.2_安装包.exe`。详细步骤、参数、手动编译命令与常见问题见 [`编译指南.md`](编译指南.md)。

更多文档：[功能总览与目录说明](src/README.md) · [架构与 ABI 契约](src/docs/ARCHITECTURE.md) · [更新记录](docs/更新记录.md) · [界面会议记录](docs/界面会议记录.md) · [测试记录](docs/测试记录.md) · [压力测试记录](docs/压力测试记录.md)

## 测试与性能参考

测试环境：Windows 11 LTSC x64（7-Zip 26.06 x64 / .NET 8），2026-12-25；压力测试数据来自本机，详细记录见 [`docs/测试记录.md`](docs/测试记录.md) 第 20 节与 [`docs/压力测试记录.md`](docs/压力测试记录.md) 第 24 轮。

| 测试项 | 结果 | 说明 |
| --- | --- | --- |
| 冒烟测试 | 84 / 84 通过 | 主流程及第 24 轮新增/回归项 + 第 25 轮新增 3 项（OpenTempStore 临时目录、目标目录自身 junction、大小写冲突路径） |
| 压力测试 | 20 / 20 通过 | 20k 小文件、512MB 大文件、长时间循环等 |
| 云主机破坏性测试 | 7 / 7 通过 | Linux 云主机隔离环境；受平台限制，Windows 专属原生破坏场景（7z.dll/WPF 进程级破坏、>4GB ZIP64 等）不在该轮范围内 |

| 场景 | 格式 | 压缩 | 解压 |
| --- | --- | --- | --- |
| 20,000 个小文件 | 7z | 2.68s（7.7 MB/s，包 0.3 MB） | 60.70s |
| 20,000 个小文件 | zip | 2.00s（10.3 MB/s，包 8.7 MB） | 61.93s |
| 512 MB 半可压缩单文件 | 7z | 4.41s（116.1 MB/s） | 2.31s（221.2 MB/s） |
| 512 MB 半可压缩单文件 | zip | 16.82s（30.4 MB/s） | 2.42s（211.2 MB/s） |

其他压力结果：150 轮压缩/解压循环共 5.32s；结束时工作集增加约 23.2 MB（53.3 MB），峰值工作集 1876 MB。安全护栏覆盖路径穿越、绝对路径/UNC/盘符、ADS、保留设备名、符号链接与重解析点、磁盘空间预检及运行时字节熔断。

## 约定

- 所有临时文件、缓存与构建产物落在源码目录内（`_build\`、`dist\`、`releases\`、`testdata\`），不污染系统盘；安装包向导可选择安装目录，安装/卸载会请求管理员权限（UAC）。
- 冒烟测试会清空源码目录下的 `testdata\`，不要与压力测试同时运行。
- 最终交付形态：纯净源码 + 绿色包 + 安装包「三合一」。

## 维护说明

本项目为个人业余项目，无法及时回复反馈，敬请谅解。

## 许可证

本项目以 MIT 许可发布，详见 [LICENSE](LICENSE)。
所用第三方组件的许可与来源见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

## 同作者的其他开源项目

- **简表** — 轻量、离线的 Windows CSV / Excel 表格查看与编辑器：[xzb2027/jianbiao](https://github.com/xzb2027/jianbiao)
- **简账** — 本地记账与财务看板（Android 记账 + Windows 只读看板）：[xzb2027/jiancai](https://github.com/xzb2027/jiancai)
- **简记** — 轻量、完全离线的 Windows Markdown 编辑器：[xzb2027/jianji](https://github.com/xzb2027/jianji)
- **简聊** — 轻量、本地的 Windows / Android AI 对话助手：[xzb2027/jianliao](https://github.com/xzb2027/jianliao)
- **简示** — Windows 输入状态指示器（仅在可编辑输入框光标旁显示）：[xzb2027/jianshi](https://github.com/xzb2027/jianshi)
- **UWF 系统保护控制台** — Windows 11 LTSC 统一写入筛选器（UWF）图形控制台：[xzb2027/uwfconsole](https://github.com/xzb2027/uwfconsole)
- **MPV配置** — 轻量、好看的 Windows mpv 播放器配置包（悬浮控制条 + 快捷键 + 音频模式）：[xzb2027/mpv-config](https://github.com/xzb2027/mpv-config)
