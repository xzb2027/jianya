# 简压（JianYa）

自用 Windows 压缩 / 解压工具。内核为 7-Zip 官方 `7z.dll`，界面是 C# WPF（.NET 8）+ 自包含发布；沿用简记的七套主题（纯净素白 / 深邃暗黑 / 护眼米黄 / 淡豆沙绿 / 淡中国红 / 沉敛暗紫 / 墨绿护眼）+ 跟随系统，选中色与模态进度条使用当前主题强调色。7-Zip 的 COM 风格接口全部封在 C++ 原生桥 `JianYa.Native.dll`（ABI 2）里。

> **当前版本：v2027.1.2-rc2（第 28 轮：提示/确认框改为主题化自绘窗口，深色主题下不再闪白）**（自包含绿色包 + Inno Setup 安装包）。功能：7z/zip 压缩与解压、包内目录层级浏览（返回 / 上一级 / 面包屑路径、双击进入、8 种视图共用）与多种视图、解压到/智能解压（顶层实体判定）/压缩为 zip/7z 及「并删除（移入回收站）」、高级压缩（7-Zip 风格双栏 + 密码强度提示 + 可选压缩后显示哈希值）、分卷读取/切卷、加密（7z 加密文件名 / zip AES256）、暂停/继续/取消状态机、系统右键菜单与文件关联、七套 + 跟随系统主题、详细信息列右键定制、主题强调色单进度条与实时速度显示。**第 24 轮**：①解压/压缩「并删除」只有预检通过（CRC/结构）且无跳过、无失败条目时才回收源包，`.001` 整组连续分卷一起回收；逐项询问（Ask）冲突策略在右键无主界面命令中也能弹 `ConflictDialog`；②回收站只回收硬闸（固定盘 / NTFS / `NoRecycleFiles` / 逐卷 `NukeOnDelete`）+ `IFileOperation + FOFX_RECYCLEONDELETE`，系统拒绝则保留源文件；③分卷切分移入后台并支持取消/失败清理（含写到一半的当前分卷）/恢复让位名，切分后按 SHA-256 拼接复验；解压预检、压缩校验、分卷复验、哈希计算均为独立阶段显示在进度框状态栏，不以假 100% 进度干扰进度条；④`FileHashService` + 高级压缩「压缩完成后显示哈希值」开关/算法下拉（SHA-256 / SHA-512 / SHA-1 / MD5，默认关闭、默认 SHA-256），完成后弹 `HashResultDialog`（文本可选中、带「复制哈希值」按钮，分卷逐卷显示）；⑤`AppLog` 滚动诊断日志（`config\logs\jianya.log`，2 MB 轮转 `.old`，不记密码）。第 23 轮安全护栏：`ExtractSafetyGuard` 在写盘前拦截路径穿越、绝对路径/UNC/盘符/冒号 ADS、保留设备名、符号链接与重解析点条目及目标目录既有链接，按声明总量检查目标盘空间并预留安全余量，解压中按实际字节熔断；失败/取消清理临时文件且不删除源压缩包。`SmartExtractPlanner` 按包内顶层实体数量决定目标目录；`ArchiveFolderTree` 还原包内目录树（兼容无显式目录条目的压缩包）；`MainWindow` 增加目录导航；`ThemeManager` 接入简记七套配色。

## 目录结构

```
jianya/                          仓库根目录
├─ build.ps1                     一键构建脚本（原生桥 → 应用 → 绿色版 → 可选测试/安装包）
├─ VERSION.txt                   版本与变更
├─ 编译指南.md                   工具链、构建步骤、常见坑
├─ src\
│  ├─ JianYa.sln                 解决方案（Core + App；原生桥单独构建）
│  ├─ README.md                  本文件
│  ├─ docs\ARCHITECTURE.md       分层、ABI 契约、线程/错误模型、取舍
│  ├─ native\                    C++ 原生桥源码（include\jianya_bridge.h、src\bridge.cpp 等）
│  ├─ artifacts\                 原生桥构建产物落点（不入库，见 .gitignore）
│  ├─ installer\JianYa.iss       Inno Setup 安装脚本
│  ├─ installer\default-settings.json  安装包自带默认配置
│  └─ src\
│     ├─ JianYa.Core\            类库（net8.0，无界面依赖）
│     │  ├─ Engine\              IArchiveEngine、请求/结果模型、错误模型
│     │  ├─ Interop\             P/Invoke + NativeArchiveEngine（含分卷合并）
│     │  ├─ Jobs\                OperationJob / OperationState 十态状态机
│     │  ├─ Services\            FormatCatalog、VolumeService、ContextMenuService、FileAssociationService、RecycleBin、PasswordStrength、SmartExtractPlanner、ArchiveFolderTree、ExtractSafetyGuard、FileHashService、AppLog
│     │  └─ Settings\            AppSettings、SettingsStore
│     └─ JianYa.App\             WPF 程序（输出 简压.exe）
│        ├─ Themes\Monochrome.xaml  唯一主题字典（七套主题默认值、控件与强调色实体进度条样式）
│        ├─ Services\            ThemeManager、ShellIconService、OperationCoordinator、HeadlessCommandRunner、ConflictPromptService、DialogHost、AppIcons
│        ├─ MainWindow.xaml(.cs) 主窗口：空状态 / 包内视图 / 列定制 / 拖放
│        ├─ App.xaml(.cs)       命令行 `--cmd` 无主界面入口（右键命令由 HeadlessCommandRunner 执行）
│        ├─ Dialogs\             ProgressDialog、AdvancedCompressDialog、ExtractDialog、SettingsDialog、PasswordDialog、ConflictDialog、HashResultDialog
│        └─ EntryRow.cs / Formatting.cs
├─ tests\
│  ├─ JianYa.Smoke\              冒烟自动测试（81 项）
│  └─ JianYa.Stress\             压力测试（8 组 20 项）
├─ assets\icons\                 主图标与 22 种格式图标（每格式 1 个 ICO + 7 档 PNG；第 21 轮换为扁平「彩色文档页 + 折角」v8 图标：16/20/24px 像素手绘、32–256px 矢量）
├─ vendor\7z\x64\7z.dll          7-Zip 26.06 x64 内核
├─ docs\                         界面会议记录.md、测试记录.md、压力测试记录.md
├─ dist\                         构建产物落点（不入库）
├─ releases\                     绿色版目录/zip 与安装包（不入库）
├─ testdata\                     测试临时数据（不入库）
└─ _work\                        构建工具链、发布暂存、日志（非交付物）
```

依赖方向只有一个方向：`JianYa.App → JianYa.Core.Engine ← JianYa.Core.Interop → JianYa.Native.dll → 7z.dll`。界面层不出现任何 P/Invoke、GUID、PROPVARIANT。

## 功能范围（v2027.1.2-rc2）

- **内核**：动态 `LoadLibrary` 7z.dll，不注册 COM，运行时枚举格式处理器；压缩支持 7z（LZMA2，等级 0–9，默认 5）与 zip（Deflate / AES256）；7z 支持加密文件名。
- **列表 / 视图与目录层级**：包内条目视图，状态栏「查看」菜单对标资源管理器提供 8 种视图：超大图标 / 大图标 / 中图标 / 小图标 / 列表 / 详细信息 / 平铺 / 内容（图标按 16/32/48/256px 取 Windows 系统 Shell 图标）；列表为竖向多列、横向滚动、长名称省略；平铺显示名称与大小；内容显示名称与大小·类型·修改时间；详细信息表头右键可定制 8 个字段（名称固定首列，另有大小、压缩后、压缩率、类型、修改时间、CRC32、加密）并可恢复默认；选择写入 `config\settings.json` 持久化（安装在受保护目录时自动改存 `%LOCALAPPDATA%\JianYa\config\settings.json`）。包内浏览按压缩包原始路径还原目录树（兼容没有显式目录条目的压缩包，自动补隐式文件夹），当前文件夹显示直接子项，文件夹优先、再按名称排序；顶部提供「← 返回」「↑ 上一级」与可点击的面包屑路径，双击文件夹进入、Enter 进入选中文件夹，快捷键 Alt+← / Backspace 返回、Alt+↑ 上一级；8 种视图共用同一目录导航。
- **解压**：解压选项框宽 480，同名文件策略合并为一个下拉框（自动重命名 / 跳过 / 覆盖 / 仅较新时覆盖 / 逐项询问）；全部或所选条目；保留或扁平化目录结构；失败条目只删本次临时文件；安全写盘（同目录随机唯一 `.jytmp`，成功后原子替换，绝不覆盖已有 `.jytmp` 或压缩包内成对条目）；分卷 `.001` 自动合并临时文件读取并在结束后清理。解压前先做只读 CRC/结构预检（进度框状态栏显示「正在校验压缩包…」），坏包在写盘前拦住；预检通过才把压缩包结构判断为 Clean。**「解压并删除」硬门槛**：仅当任务 `Completed` 且预检为 Clean、`SkippedCount == 0`、`FailedCount == 0` 时才回收源包（`.001` 连同 `.002+`）；结构残缺、预检被跳过（如需要密码）或有同名文件被跳过时保留源包并在完成后提示。**智能解压**按顶层实体判定：包内只有一个顶层实体（单个文件，或单个文件夹——不论文件夹里有多少内容）时解压到压缩包同目录；有多个顶层实体时解压到 `压缩包所在目录\压缩包名\`（自动处理 `.001` 与 `.tar.gz / .tar.bz2 / .tar.xz / .tar.zst / .tar.lzma` 派生命名）；`IsAnti`（删除标记）条目不计入实体。
- **压缩**：「新建」与右键「高级压缩」打开同一 7-Zip 风格双栏对话框（源清单、格式、等级滑块、方法+字典提示、分卷、密码与强度提示、显示密码、AES-256、加密文件名仅 7z、压缩完成后显示哈希值 + 算法下拉）；默认输出目录不落 C 盘（来源目录优先，否则 `D:\`）；输出路径不得与任何待压缩源文件重合，且先写随机唯一临时文件、成功后原子替换，失败/取消不破坏已有压缩包；部分条目失败（`JY_PARTIAL`）时保留已落盘的压缩包并落「完成但有错误」，不删源文件。分卷切分在后台执行并支持取消，切分后按拼接 SHA-256 与整包比对复验；压缩后置哈希针对磁盘上的最终文件计算（分卷逐卷），完成后弹 `HashResultDialog` 显示并支持一键复制（单卷复制原始哈希，多卷复制「文件名: 哈希」多行）。
- **状态机**：10 态（排队/准备/运行中/等待确认/已暂停/正在取消/已完成/完成但有错误/已取消/失败），终态不可变；安全点暂停；进度只在 Running 推进；取消竞态（进入 Running 前被取消）也会落 Cancelled 终态；「并删除」先过只读校验/分卷复验，回收源文件仅在任务 `Completed` 且无错误/跳过时执行；回收站不可用时保留源文件并提示。
- **进度模态框**：紧凑单进度条（24px 高，凹槽 + 渐变柱 + 上沿高光 + 底部阴影 + 内沿描边；填充柱和边框颜色随当前主题强调色变化，保持上亮下深的立体效果），窗口宽 440；条目精度并入左侧总进度标签（如「总进度（2000条/5000条）」，按已处理字节边界映射，抗 7z 提前回调与 zip 并行回跳），右侧显示已处理/总量容量；实时速度 / 已用时 / 剩余时间，完成后显示平均速度与摘要；当前文件同步推进；校验/切分/哈希计算阶段在状态栏显示阶段文案（如「正在校验压缩包…」「正在切分分卷…」「正在计算哈希值…」），不再用假 100% 进度使进度条倒退；暂停 + 取消；可在设置关闭完成提示。
- **右键命令无主界面**：资源管理器右键（`--cmd ...`）启动时不创建 / 不显示主窗口，只显示必要的模态进度框或选择框；逐项询问（Ask）策略在工作线程回调时经 `ConflictPromptService` 切回 UI 线程，以当前可见进度框为 owner 弹 `ConflictDialog`（无 owner 时居中显示）；完成后若开启完成提示则停在摘要框直至关闭，否则自动收尾，进程退出且无残留窗口。
- **诊断日志**：`AppLog` 写入 `SettingsStore.ConfigDirectory\logs\jianya.log`（便携版为程序目录 `config\logs\`，不可写时为 `%LOCALAPPDATA%\JianYa\config\logs\`），记录任务阶段/完成/失败/解压与压缩路径、回收站失败等；单文件 2 MB 轮转为 `.old`，不记录密码，写日志失败静默不影响主流程。
- **系统集成**：当前用户 HKCU 资源管理器右键菜单（10 项，可级联/平铺/逐项开关）与 22 种格式文件关联（各格式独立彩色图标 `icons\<格式Id>.ico`，主图标白底双块「简」；分卷压缩 `.001` 用 `001.ico`，PMFX 磁盘映像用 `pmfx.ico`；支持「全选并应用」，并自动清理旧版本遗留的已移除格式关联）；绿色版移动目录后首次启动自动重新指向新路径。
- **主题**：沿用简记的七套配色 + 跟随系统（浅色用纯净素白、深色用深邃暗黑）；可选纯净素白 / 深邃暗黑 / 护眼米黄 / 淡豆沙绿 / 淡中国红 / 沉敛暗紫 / 墨绿护眼；兼容旧设置值 `light`（→纯净素白）、`dark`（→深邃暗黑）；暗色主题（深邃暗黑 / 沉敛暗紫 / 墨绿护眼）标题栏同步变暗；选中底色、文本选区等高亮与进度条统一使用当前主题强调色。

## 构建与测试

**推荐直接使用源码包根目录的一键编译脚本**（完整说明见源码包根目录 `编译指南.md`）：

```powershell
# 在源码包根目录（本 README 的上两级）执行
pwsh -ExecutionPolicy Bypass -File .\build.ps1                 # 编译原生桥 + 应用 + 自包含绿色版 → dist\简压_v2027.1.2-rc2_绿色版
pwsh -ExecutionPolicy Bypass -File .\build.ps1 -RunSmoke       # 另跑冒烟测试（81 项）
pwsh -ExecutionPolicy Bypass -File .\build.ps1 -RunSmoke -RunStress -WithInstaller   # 完整验证 + 安装包
```

脚本会把 `TEMP/TMP/DOTNET_CLI_HOME/NUGET_PACKAGES` 指向源码目录内 `_build\`，不写 C 盘，并按以下顺序找工具：命令行参数（`-DotnetExe` / `-GppExe` / `-IsccExe` / `-SevenZipExe`）→ 环境变量（`DOTNET_EXE` / `GPP_EXE` / `ISCC_EXE` / `JIANYA_7Z_EXE`）→ 仓库内 `_work\` 目录 → 系统 PATH。

手动命令与环境变量（`JIANYA_ROOT`、`JIANYA_7Z_EXE`）见 `编译指南.md`；测试也可单独运行：

```powershell
# 冒烟（81 项；会清空 <源码根>\testdata，不要与压力测试并发）
$env:JIANYA_ROOT = (Get-Location).Path
& $env:DOTNET_EXE run --project .\tests\JianYa.Smoke\JianYa.Smoke.csproj -c Release

# 压力（20 项，约 4 分钟；先由 build.ps1 编好 Core 与 Native）
& $env:DOTNET_EXE run --project .\tests\JianYa.Stress\JianYa.Stress.csproj -c Release
```

原生桥（仅在修改 `src\native\` 后需要重编）：使用 w64devkit 的 `g++` 编译 `src\native\src\bridge.cpp` 输出 `src\artifacts\JianYa.Native.dll`（或 VS 2022 x64 Native Tools 下运行 `native\build.cmd`）；`JY_ABI_VERSION=2`。修改 `jianya_bridge.h`、`NativeMethods.cs`、`bridge.cpp` 任一处，三处必须同步核对；不兼容改动递增 ABI 版本。

## 约定

- 构建与产物全部在 D 盘；默认安装目录与默认压缩输出目录不落 C 盘。
- 测试纪律：冒烟与压力测试串行执行；每轮改动必须编译通过、冒烟全过，并按要求补跑压力测试。
- 界面交互修改后用桌面自动化实际截图验收（不用模拟图代替）。
- 最终交付形态：**纯净源码 + 绿色包 + 安装包「三合一」**；当前版本 v2027.1.2-rc2。
- 详细契约与取舍见 [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)；需求与决定见 `docs/界面会议记录.md`；测试结果见 `docs/测试记录.md` 与 `docs/压力测试记录.md`。