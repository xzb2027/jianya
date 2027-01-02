# 简压 · 架构说明（B 方案：C# WPF + C++ 原生桥 + 7z.dll）

> 状态：v2027.1.2-rc1 已实现并通过编译与自动化测试。本文是初版架构说明，部分细节（如原生桥 ABI 已升级到 2、新增压缩/分卷/右键/主题/设置等模块）以当前源码与 `src\README.md` 为准。

## 1. 目标与原则

- **自用、单机、绿色**：Windows x64，单目录放 `简压.exe` + `JianYa.Core.dll` + `JianYa.Native.dll` + `7z.dll` 即可运行；不写注册表、不注册 COM。
- **内核只用官方 7z.dll**：`LoadLibraryExW` + `CreateObject` + `GetHandlerProperty2`，格式处理器在运行时枚举，不写死 CLSID，也不手写各格式头解析。
- **竖切优先、可验证优先**：先做通「打开 → 列表 → 解压 / 测试」一条完整链路，再谈压缩、改档、分卷。
- **吸收失败项目（简压 v2.1，Rust + egui）的教训**：
  - 原生桥只用官方接口/属性定义，不再手写 `SplitInStream`、不再单独去拼 `.001` 分卷（留给 `IArchiveOpenVolumeCallback`）；
  - 进度回调跨线程共享状态全部加锁或原子化（v2.1 的 `ExtractCallback::Emit` 存在数据竞争）；
  - 错误模型是「总体错误码 + 条目级结构化结果」，不是截断 500 字的错误串；
  - 界面不手绘整套控件：用 WPF 原生控件 + 一个单色主题字典，代码量集中在业务，不在画按钮。

## 2. 分层

```
┌──────────────────────────────────────────────────────────────┐
│ JianYa.App（WPF，net8.0-windows）                             │
│   MainWindow / ExtractDialog / PasswordDialog / Monochrome   │
│   只依赖 IArchiveEngine；不出现 P/Invoke、GUID、PROPVARIANT    │
└───────────────────────────┬──────────────────────────────────┘
                            │ IArchiveEngine（Engine/）
┌───────────────────────────▼──────────────────────────────────┐
│ JianYa.Core（net8.0 类库）                                    │
│   Engine/   IArchiveEngine、ArchiveModels、OperationModels、   │
│             JianYaError                                       │
│   Interop/  Native（P/Invoke 声明）                            │
│             NativeArchiveEngine : IArchiveEngine              │
└───────────────────────────┬──────────────────────────────────┘
                            │ P/Invoke（C ABI，UTF-16，__cdecl）
┌───────────────────────────▼──────────────────────────────────┐
│ JianYa.Native.dll（native/src/bridge.cpp，C++17，仅 x64）      │
│   引擎状态（handler 表）｜ OpenArchive ｜ WinInStream /        │
│   OutFileStream ｜ OpenCallback ｜ ExtractCallback ｜ 路径净化  │
└───────────────────────────┬──────────────────────────────────┘
                            │ LoadLibraryExW + CreateObject
┌───────────────────────────▼──────────────────────────────────┐
│ 7z.dll（7-Zip 官方 26.06 x64）                                │
└──────────────────────────────────────────────────────────────┘
```

为什么选 B 方案（C# WPF + C++ 桥），而不是纯 C# 手写 COM interop 或全套 Rust/Qt：

1. 7-Zip 只有 C++ 头文件，接口靠 vtable 布局匹配。把这部分留在一个 800 行以内、逐行对照过头文件的 C++ 文件里，比在 C# 里手摆 `[ComImport]` 接口、`Marshal` 结构体、手算 vtable 更可控。
2. WPF 自带完整原生控件、虚拟化列表、无障碍与高 DPI 支持；主题只需一个 ResourceDictionary。v2.1 花 1 万行 Rust/egui 手绘 UI 仍不稳定的问题从根上消失。
3. 界面与内核之间是纯 POCO 模型，将来换 UI 框架或换内核（例如 libarchive）都不动另一侧。

## 3. 一次操作的时序

**打开 / 列表** `MainWindow.OpenArchiveAsync` → `IArchiveEngine.ListAsync` → `Task.Run` → `jy_list`：
1. 按扩展名把 `.zip/.7z/...` 匹配的 handler 排前，其余按 7z.dll 枚举顺序兜底；
2. 对每个候选：`CreateObject(clsid, IInArchive)` → `WinInStream`（共享读 + `FILE_FLAG_SEQUENTIAL_SCAN`）→ `Open(stream, &(1<<23), OpenCallback)`；
3. 成功的 handler 留下来；失败时若 `OpenCallback` 记录到「要过密码但没给」→ 汇总为 `JY_ERR_PASSWORD_REQUIRED`；「给了密码仍失败且要过密码」→ `JY_ERR_WRONG_PASSWORD`；否则 `JY_ERR_OPEN`；
4. 逐条读属性，回调给 C# 组装成 `ArchiveEntry`；压缩包级信息读 `kpidPhySize(44)`、`kpidHeadersSize(45)`、`kpidSolid(13)`、`kpidEncrypted(15)`，总解压大小由非目录条目 `kpidSize(7)` 求和。

**解压 / 测试** `MainWindow.ExtractAsync / TestAsync` → `ExecuteOperationWithPasswordRetryAsync` → `IArchiveEngine.ExtractAsync/TestAsync` → `jy_extract / jy_test`：
1. 打开取 `OpenedArchive`（`stream` 与 `archive` 一起持有到结束：handler 内部可能还握着流）；
2. `ComputeTotalHint` 按条目大小求和（解压时同时预创建目标根目录）；
3. `archive->Extract(indices 或 NULL, count 或 0xFFFFFFFF, test_mode, &ExtractCallback)`；
4. 每个条目：`GetStream`（决定写盘 / 测试 / 跳过）→ `PrepareOperation` → `SetOperationResult`（回填时间属性、汇报结果码、清理残片）；
5. `Extract` 返回后，按 `canceled / wrong_password / password_missing / problem_count / hr` 顺序映射返回码。

## 4. Native C ABI 契约

权威定义是 `native/include/jianya_bridge.h`，C# 侧镜像在 `src/JianYa.Core/Interop/NativeMethods.cs`，两处必须同步；不兼容改动同时递增 `JY_ABI_VERSION` 与 `Native.AbiVersion`（`jy_abi_version()` 启动时校验）。

### 4.1 导出函数

| 函数 | 说明 |
|---|---|
| `jy_abi_version()` | 返回 ABI 版本号（当前 2） |
| `jy_init(dll_path, error, cap)` | 加载 7z.dll、解析 `CreateObject` / `GetHandlerProperty2`、枚举 handler；可重复调用 |
| `jy_list(path, password, &info, on_entry, user, error, cap)` | 列表；逐条回调 `JYEntry` |
| `jy_extract(path, indices, count, out_dir, password, overwrite, keep_structure, on_progress, on_item_result, user, error, cap)` | 解压 |
| `jy_test(path, indices, count, password, on_progress, on_item_result, user, error, cap)` | 只读测试 |

所有导出函数：`__cdecl`、UTF-16 字符串、入口全部 `try/catch`（C++ 异常不过 C ABI）。`indices == NULL` 或 `count == 0` 表示全部条目；非空时要求升序不重复（托管层已排序去重，原生层再校验）。

### 4.2 结构体布局（x64，两边逐字节一致）

`JYEntry`（72 字节）：

| 偏移 | 类型 | 字段 |
|---|---|---|
| 0 | uint32 | index |
| 4 | int32 | is_dir |
| 8 | int32 | encrypted |
| 12 | int32 | is_anti |
| 16 | int32 | has_crc |
| 20 | uint32 | crc |
| 24 | uint64 | size |
| 32 | uint64 | packed_size |
| 40 | uint64 | mtime（FILETIME UTC，0 = 未知） |
| 48 | uint32 | attrib |
| 52 | — | 对齐填充 4 字节 |
| 56 | ptr | path（回调期间有效） |
| 64 | ptr | method（回调期间有效） |

`JYArchiveInfo`（168 字节）：

| 偏移 | 类型 | 字段 |
|---|---|---|
| 0 | wchar_t[64] | format（最多 63 字符 + NUL，128 字节） |
| 128 | uint64 | physical_size |
| 136 | uint64 | headers_size |
| 144 | uint64 | total_size |
| 152 | uint32 | item_count |
| 156 | int32 | is_solid |
| 160 | int32 | is_encrypted（含加密头或任一加密条目） |
| 164 | int32 | reserved |

### 4.3 回调与线程模型

| 回调 | 线程/并发 | 约定 |
|---|---|---|
| `JYEntryFn`（list） | 在 `jy_list` 的调用线程内串行回调 | 指针只在回调期间有效 |
| `JYProgressFn`（extract/test） | 7-Zip 的 `IProgress::SetCompleted` 可能与其它回调**并发** | 返回 0 请求取消；桥在 `ExtractCallback::mutex_` 内调用它，C# 侧 `Progress<T>` 只投递到 UI 线程 |
| `JYItemResultFn`（extract/test） | 由 7-Zip 在 `GetStream/PrepareOperation/SetOperationResult` 串行段内或桥本地判定时调用，**不并发** | 每个被处理/被拒绝/被跳过的条目恰好一次；`result` 取 `JY_ITEM_*` |

回调内**不允许抛异常跨越原生栈**：C# 的 lambda 都包了 `try/catch`（异常记到 `callbackError`/忽略），原生侧 `extern "C"` 入口另有兜底。

### 4.4 取消

- C#：`CancellationToken.IsCancellationRequested` 在 `ProgressCallback` 里检查，返回 0；
- 原生：`ExtractCallback::EmitProgress` 收到 0 → `canceled_ = true`，之后 `SetTotal/SetCompleted/GetStream/PrepareOperation/SetOperationResult` 均返回 `E_ABORT`，`7z` 的 `Extract` 中止；
- `Extract` 返回后桥返回 `JY_CANCELLED`，托管层抛 `OperationCanceledException`，界面显示「已取消」。
- 取消是协作式的：若 `7z.dll` 长时间不回调进度（例如超大固实解码段的个别算法），要等下一个回调点才停。

### 4.5 返回码与错误模型

导出函数返回码：`JY_OK(0)`、`JY_CANCELLED(1)`、`JY_PARTIAL(2)`、`JY_ERR_INVALID_ARG(-1)`、`JY_ERR_NOT_INITIALIZED(-2)`、`JY_ERR_LOAD_LIBRARY(-3)`、`JY_ERR_IO(-4)`、`JY_ERR_OPEN(-5)`、`JY_ERR_PASSWORD_REQUIRED(-6)`、`JY_ERR_WRONG_PASSWORD(-7)`、`JY_ERR_OPERATION(-8)`、`JY_ERR_INTERNAL(-9)`。

托管映射：`JianYaException.Code`（`PasswordRequired` / `WrongPassword` 会被界面识别为「弹出密码框重试」），`JY_PARTIAL` 不抛异常——`ExtractAsync/TestAsync` 正常返回 `OperationSummary`，由 `FailedCount / Issues` 表达逐条结果。

条目结果码（`ItemIssue.ResultCode`）：
`0..9` 与 7-Zip `NExtract::NOperationResult` 一一对应（`kOK=0, kUnsupportedMethod=1, kDataError=2, kCRCError=3, kUnavailable=4, kUnexpectedEnd=5, kDataAfterEnd=6, kIsNotArc=7, kHeadersError=8, kWrongPassword=9`）；`100` 跳过（目标已存在）、`101` 路径无效、`102` 创建目标失败（桥自定）。`ItemResultCodes.Describe` 转中文。

## 5. 7-Zip 接口定义的依据

`native/src/sevenzip_iface.h` 为手写最小子集，全部对照过官方头文件（26.06 / main）：

- **IID 公式**（`CPP/7zip/IDecl.h`）：`{23170F69-40C1-278A-0000-00<group>00<sub>0000}`；格式 CLSID 为 `...-1000-0001<id>...`。
- 已用到的 IID：`IProgress(0,05)`、`ISequentialInStream(3,01)`、`ISequentialOutStream(3,02)`、`IInStream(3,03)`、`ICryptoGetTextPassword(5,10)`、`IArchiveOpenCallback(6,10)`、`IArchiveExtractCallback(6,20)`、`IInArchive(6,60)`。
- 接口方法顺序（vtable 顺序）逐条抄自 `IStream.h`、`IProgress.h`、`IPassword.h`、`Archive/IArchive.h`：例如 `IInArchive` = Open / Close / GetNumberOfItems / GetProperty / Extract / GetArchiveProperty / GetNumberOfProperties / GetPropertyInfo / GetNumberOfArchiveProperties / GetArchivePropertyInfo；`IArchiveExtractCallback : IProgress` = SetTotal / SetCompleted / GetStream / PrepareOperation / SetOperationResult。
- 属性编号来自 `CPP/7zip/PropID.h`：`kpidPath=3, kpidName=4, kpidIsDir=6, kpidSize=7, kpidPackSize=8, kpidAttrib=9, kpidMTime=12, kpidSolid=13, kpidEncrypted=15, kpidCRC=19, kpidIsAnti=21, kpidMethod=22, kpidPhySize=44, kpidHeadersSize=45, kpidTotalSize=56`；handler 属性 `kName=0, kClassID=1(VT_BSTR 内 16 字节二进制 GUID), kExtension=2, kUpdate=4`。
- `kClassID` 是 BSTR 里的裸 GUID 字节，直接 `memcpy` 成 `GUID`；这是 7z.dll 的既定返回方式。
- `IProgress::SetCompleted` 的并发警告写在 `IArchive.h` 注释里，`ExtractCallback` 按此加锁。

## 6. 关键设计决策与取舍

### 6.1 原生桥的「一个操作一个会话」
每次 `jy_list / jy_extract / jy_test` 都重新 `Open` + 用完释放，不缓存 handler 对象跨操作（`IInArchive` 不是线程安全的，7-Zip 明确禁止同一对象并发/跨线程调用）。handler 表（CLSID/名字/扩展名/可更新）只初始化一次、之后只读。

### 6.2 写盘策略：同目录随机唯一临时文件 + 原子替换
解压（`safe_write != 0`，默认）与压缩输出都不再直接写最终路径：

- **解压**：`GetStream` 在目标目录用 `CreateUniqueTempFile` 以 `CREATE_NEW` 创建随机唯一临时文件（`<目标>.<pid>-<tick>-<seq>-<attempt>.jytmp`），绝不覆盖已有文件（包括用户本来就叫 `.jytmp` 的文件，或压缩包内同时存在 `foo` / `foo.jytmp` 的条目）；成功后 `SetOperationResult` 用 `MoveFileExW(REPLACE_EXISTING | WRITE_THROUGH)` 原子替换目标，失败/取消只删本次临时文件。覆盖只读目标时仅在提交瞬间临时去掉只读，移动失败会恢复原属性；失败清理前先清临时文件属性，避免只读临时文件删不掉。
- **压缩**：`CreateArchive` 在输出目录创建随机唯一 `.jytmp` 临时文件写入；`UpdateItems` 成功（`JY_OK` 或部分条目失败的 `JY_PARTIAL`）时用 `MoveFileExW(REPLACE_EXISTING | WRITE_THROUGH)` 原子替换最终路径；**部分成功（`JY_PARTIAL`）会保留已写成的压缩包**，由 Core 汇总为 `CompletedWithErrors`，上层不删源文件；失败/取消只删临时文件，已存在的同名压缩包保持原样。并拒绝输出路径与任何待压缩源文件/文件夹重合（规范化绝对路径、不区分大小写），避免捕获源文件后删除它。
- **界面层**：`AdvancedCompressDialog` 在覆盖确认前校验输出路径不能等于源文件，或（输出在源文件夹内且该文件已存在时）与扫描清单重合；提示文案说明「成功后才替换原文件」。

历史备注：v1 曾直接 `CREATE_ALWAYS` 写目标文件并在失败时删除；第 17 轮已改为上述原子策略，旧假设已废弃。覆盖/跳过/重命名的判定仍基于目标路径（临时文件名带时长随机后缀且以 `.jytmp` 结尾，不会被误判为 `名字 (1).ext` 序号）。

### 6.3 进度总量取「条目大小之和」兜底
`total_hint` = 所有被选非目录条目 `kpidSize` 之和；`handler SetTotal` 取大者。`SetCompleted` 的 `completed_value_` 与 `finished_bytes_`（已完结条目大小之和）取大。不同 handler 的 `SetCompleted` 语义并不完全统一（有的按包大小），所以显示值可能在个别格式上有偏差，但 `EmitProgress` 里保证 `total >= done`、并且只增不减，不会出现倒退。后续可按格式验证再精调。

### 6.4 路径净化（`SanitizeRelativePath`）
- 输入是压缩包内的原始路径，输出永远是相对路径：
  - 空段、`.`、`..` 丢弃；盘符、根分隔符天然不会进入输出（按段重建）；
  - 控制字符与 `< > : " | ? *` 替换为 `_`；段尾的空格与 `.` 去掉；
  - Windows 保留设备名（`CON / PRN / AUX / NUL / COM1-9 / LPT1-9`）整段丢弃；
  - `keep_structure = false` 时只保留最后一段（扁平解压）；
  - 最终为空 → 返回空串，`GetStream` 拒绝该条目并报 `JY_ITEM_INVALID_PATH`。
- 长路径统一经 `LongPath()`：≥240 字符时加 `\\?\`（UNC 转 `\\?\UNC\`）。
- 目标位置若是同名文件夹 → 报 `JY_ITEM_CREATE_FAILED`；「覆盖」只读文件：安全写入下先写临时文件，提交时临时清只读位并在 `MoveFileExW` 失败时恢复原属性。

### 6.5 覆盖策略
- `Overwrite(0)`：目标已存在时写随机唯一临时文件，提交时若目标只读则临时清只读位并 `MoveFileExW(REPLACE_EXISTING)`；失败恢复原属性并只删临时文件；
- `Skip(1)`：不写盘，条目结果 `JY_ITEM_SKIPPED(100)`，不计入失败；
- `Rename(2)`：`名字 (1).ext`、`名字 (2).ext`…… 直到未占用（上限 99999）。

### 6.6 密码流程
- Open 阶段：`OpenCallback` 暴露 `ICryptoGetTextPassword`。没给密码而被要密码 → `E_ABORT` + 记 `password_missing_`；给了密码仍打不开且期间要过密码 → 记「密码错误」。`kStatus` 汇总时优先报 `WrongPassword`。
- Extract/Test 阶段：`ExtractCallback::CryptoGetTextPassword` 同理；`SetOperationResult` 若收到 `kWrongPassword(9)` 也置 `wrong_password_`。`Extract` 返回后优先于 `hr` 检查这些标记。
- 界面：`PasswordRequired` / `WrongPassword` 弹 `PasswordDialog` 重试，最多 3 次。若在「解压」时才发现需要密码，此前已写出的未加密条目会保留，重试时按所选覆盖策略处理——属已知边界，后续可在检测到加密条目时提前询问。

### 6.7 冲突/边缘情况
- 空压缩包：列表正常打开，提示「这个压缩包是空的」。
- `jy_list` 需要 `info_out` 非空（必填）。
- `Tar`（无压缩）、`GZip`/`BZip2`/`XZ` 单文件流：都能直接 Open；`.tar.gz` 两级展开（gunzip 后再列 tar）本轮未做，按「外层单文件」展示；这是 M1 的候选功能（递归检测 `kpidMainSubfile` 或单条目为 tar 时二次打开临时文件）。
- 分卷（`.001`、`.7z.001`）早期版本不支持；现由托管层 `VolumeService` 处理：读取前把连续分卷合并到同目录临时 `.jyvol-*.tmp` 文件（结束后清理），压缩后按字节切分成 `.001/.002…` 并在后台阶段执行、切分后按拼接 SHA-256 复验，取消/失败清理已切分卷并恢复让位改名前的整包；原生桥仍只处理单个普通文件。
- `IInArchive::GetProperty` 的字符串是 `VT_BSTR` 时用 `SysStringLen` 取长度（不在中途遇 NUL 截断）；BSTR 由 `PropVariantClear` 释放。

## 7. 主题规范（七套配色 + 跟随系统）

唯一来源：`src/JianYa.App/Themes/Monochrome.xaml` 定义资源键与默认值（纯净素白），运行时由 `Services/ThemeManager.cs` 按当前主题替换同名画刷。所有 XAML 只用下列画刷，不写死颜色：

| 资源键 | 用途（纯净素白默认值） |
|---|---|
| `Brush.Surface` | 窗口 / 列表底色（`#FFFBFaf6`） |
| `Brush.Chrome` | 工具栏、状态栏、表头（`#FFF4F1E9`） |
| `Brush.Text` | 主文字（`#FF26241F`） |
| `Brush.TextMuted` / `Brush.TextFaint` | 次要 / 弱化文字（由主文字与底色混合推导） |
| `Brush.Line` / `Brush.ControlLine` | 分隔线 / 控件描边 |
| `Brush.Hover` / `Brush.Pressed` | 悬停 / 按下 |
| `Brush.Selected` / `Brush.SelectedText` | 选中底色 = 当前主题强调色 / 选中文字对比色 |
| `Brush.Disabled` | 禁用文字 |
| `Brush.ProgressFill` / `Brush.ProgressFillGradient` / `Brush.ProgressBorder` / `Brush.ProgressFillBorder` / `Brush.ProgressTrackGradient` / `Brush.ProgressBevelLight` / `Brush.ProgressBevelDark` / `Brush.ProgressGlossGradient` / `Brush.ProgressShadeGradient` | 主题强调色生成的实体感进度条（凹槽、上亮下深填充柱、上高光、下阴影、边框） |

七套主题（沿用简记 `src/styles.css` 色板）：

| 设置 key | 名称 | 明暗 | 强调色 |
|---|---|---|---|
| `system` | 跟随系统 | 按系统（浅色→white，深色→black） | 随解析结果 |
| `white` | 纯净素白 | 浅色 | `#3f6b57` 竹青 |
| `black` | 深邃暗黑 | 深色 | `#c9a55e` 鎏金 |
| `yellow` | 护眼米黄 | 浅色 | `#8a4a2b` 赭石 |
| `green` | 淡豆沙绿 | 浅色 | `#9c3d2b` 朱砂 |
| `chinared` | 淡中国红 | 浅色 | `#a63a2e` 朱砂 |
| `purple` | 沉敛暗紫 | 深色 | `#c7a8df` 藕荷 |
| `inkgreen` | 墨绿护眼 | 深色 | `#96c7a4` 青玉 |

兼容旧设置值：`light` → 纯净素白，`dark` → 深邃暗黑；未知值回退 `system`。`IsDark` 对 black / purple / inkgreen 为真，暗色主题会同步 DWM 暗色标题栏（对话框同样生效）。另覆盖 `SystemColors.HighlightBrushKey / HighlightTextBrushKey / InactiveSelectionHighlight*` 为当前强调色与对比色，压掉文本框选区等系统默认蓝色。

控件策略：
- **按钮**（ToolButtonStyle / DialogButtonStyle）：自绘模板，主题底色/文字/边框，悬停与按下取主题色；禁用变灰。
- **列表**（EntryListViewStyle / EntryItemStyle / EntryHeaderStyle）：行模板用 `GridViewRowPresenter`（列来自 `ListView.View.Columns`）；悬停主题色，**选中主题强调色底 + 对比色文字**；开启虚拟化 + 回收模式。表头只改颜色不换模板，保留列宽拖拽手柄。
- **进度条**（StatusProgressStyle）：主题凹槽 + 强调色渐变指示柱（`PART_Track` / `PART_Indicator`），带高光与立体描边。
- 输入框 / 密码框：主题底色、文字、描边。
- 其余仍走系统模板的控件（RadioButton、CheckBox、ScrollBar、MessageBox 等）保持原生外观并跟随系统高亮色。
- 列表列：名称（400）｜大小（92，右对齐）｜压缩后（92，右对齐）｜修改时间（140）｜方法（120）｜加密（56）。
- 包内目录导航（第 18 轮）：`ArchiveFolderTree` 把 listing 还原为目录树，`MainWindow` 只显示当前文件夹的直接子项；顶部 `NavBar` 提供「← 返回」「↑ 上一级」与可点击面包屑（按钮 Content 用 `TextBlock` 避免 WPF AccessText 把下划线当快捷键吞掉）。

## 8. 已知限制与人工审查清单（编译前）

未编译前最需要人眼核对的地方（按风险排序）：

1. **`sevenzip_iface.h` 的 vtable 顺序与 IID** —— 与 7-Zip 头文件逐行对照；错一个方法，程序会在 `Open` 处直接崩。
2. **`JYEntry` / `JYArchiveInfo` 布局** —— 对照本文 4.2 的偏移表与 C# `Native.Entry` / `Native.ArchiveInfo`。
3. **C#↔C 函数签名** —— 参数个数、顺序、`uint` / `int` / `ulong` 宽度、`CharSet.Unicode` + `LPWStr`。
4. **`GridViewRowPresenter` 绑定列**（`{Binding View.Columns, RelativeSource=AncestorType=ListView}`）在 `.NET 8` 运行时是否按预期给每行出列（若列表空白但行高在，先查这里）。
5. **WPF 资源查找**：`App.xaml` 合并 `Themes/Monochrome.xaml`；窗口用 `StaticResource` 取画刷/样式，需要确认 `Monochrome.xaml` 内 `StaticResource` 的前后顺序（已按「先定义后引用」排）。
6. **`OpenFolderDialog`（.NET 8）**：用到 `Title / InitialDirectory / Multiselect / FolderName / ShowDialog(Window)`，已对照 .NET 8 文档确认存在。
7. **`ExtractCallback` 里 `EmitProgress` 在持锁时回调 C#** —— C# 回调只做 `Progress<T>.Report`（非阻塞投递），不会回调到原生侧，因此无死锁；若将来改成同步回调 UI 需重新评估。
8. `Process` 退出时 7z.dll 不卸载（`g_module` 常驻），是有意为之。

## 9. 下一步（按顺序）

1. 本机装齐工具链：VS 2022「使用 C++ 的桌面开发」+ .NET 8 SDK；先只编 `JianYa.Native.dll` 与 `JianYa.Core`，过编译再编 UI。
2. 冒烟脚本化：准备 7z / zip / tar / gz / 加密 7z / 无密码 7z / 带 `..\` 路径的恶意包 / 同名覆盖三策略 / 中途取消，共 10 个用例；把结果贴进 README。
3. M1 候选（等用户拍板）：`.tar.gz` 两级展开；原子替换开关；排序/搜索；右键菜单与文件关联；`IArchiveOpenVolumeCallback` 分卷；最近记录。
4. M2：压缩 7z / zip（`IOutArchive` + `IArchiveUpdateCallback`，`SetProperties` 的 `x/m/d/s/mt/fb/mf/he/em` 属性集），压缩包内增删改。

## 10. 第 11 轮实现补充（2026-12-22，安装后三问题修复）

- **设置存储回退（`SettingsStore`）**：优先使用便携路径 `程序目录\config\settings.json`；通过只读探测判断 `config` 目录是否可写，不可写（如安装到 `C:\Program Files\简压`）时改存 `%LOCALAPPDATA%\JianYa\config\settings.json`。`Load()` 在用户配置不存在时回退读取程序目录的 `config\settings.json`（安装包自带默认配置）；`ResolveConfigDirectory(baseDirectory)` 为测试入口；设置页 `SettingsPathText` 显示实际路径。
- **视图系统（`MainWindow.xaml` / `.xaml.cs`、`EntryRow.cs`、`ShellIconService.cs`）**：`ViewMode` 取值固定为 `xlarge / large / medium / small / list / details / tiles / content`，顺序对齐 Windows 资源管理器「查看」菜单。`EntryIcons`（WrapPanel + 五种模板）承载 xlarge/large/medium/small/tiles，`EntryListMode`（竖向 WrapPanel + 虚拟化/横向滚动）承载 list，`EntryContent`（WrapPanel + 48px 图标 + 名称/大小·类型·修改时间）承载 content，`EntryList`（GridView）承载 details；`ApplyViewMode()` 同时设置模板与可见性，`SetViewMode()` 保存 `ViewMode`。`ShellIconService` 支持 16/32（`SHGetFileInfo`）、48（`SHIL_EXTRALARGE`）、256（`SHIL_JUMBO`）多尺寸 Shell 图标并按扩展名+尺寸缓存。
- **右键菜单旧项清理（`ContextMenuService`）**：`Apply()` 在写入新版三处菜单前调用 `RemoveLegacyPerExtensionKeys()`，遍历 `FormatCatalog.Formats` 删除 `HKCU\Software\Classes\SystemFileAssociations\.<ext>\shell` 下所有 `JianYa*` 子键；仍使用 HKCU 与 `SHChangeNotify`，无需管理员权限。
- **测试**：`tests\JianYa.Smoke` 增至 51 项（含 8 视图/回退路径校验、旧版 `SystemFileAssociations` 残留清理断言、压缩条目进度 `HasItemProgress` 与 37 格式图标资产完整性）；冒烟 51/51、压力 20/20。

## 11. 第 13 轮实现补充（2026-12-22，右键无主界面 + 压缩条目进度）

- **无主界面右键命令**：`App.xaml.cs` 在参数以 `--cmd` 开头时设置 `ShutdownMode=OnExplicitShutdown`，不实例化 `MainWindow`，通过 `Dispatcher.BeginInvoke` 调用 `Services\HeadlessCommandRunner`；后者覆盖全部右键命令（解压 / 压缩 / 删除后回收 / 高级压缩 / 新建），执行完 `Shutdown(exitCode)`。`Services\DialogHost` 统一为无 owner 的模态框设置 `CenterScreen + ShowInTaskbar`，`OperationCoordinator` 与 `PasswordDialog` 的 owner 参数均改为可空。
- **压缩条目进度映射**：`NativeArchiveEngine.CreateCore` 不再用 `SetOperationResult` 回调次数作为界面条目进度，而是预计算各输入项（按 7-Zip 传入顺序）的累计原始字节边界；`onProgress` 与 `onItemResult` 将 `SetCompleted` 的已处理字节数按 `<delta>` 单调原子最大值钳制后二分映射为已完成条目数和当前文件名；最终成功后强制上报 N/N。这样 7z 提前回调、zip 多线程并行及字节数回跳都不会造成条目进度停滞或倒退，且「当前文件」随实际压缩进度切换。
- **原生侧**：`UpdateCallback` 保留 `GetStream` 记录当前索引、`SetOperationResult` 逐条上报结果（早期发现错误 + 防止 `ReportAllOk` 漏报），删除临时追踪代码；ABI 仍为 2。
- **验证**：`tests\JianYa.Smoke` 50/50（新增 7z/zip 同步压缩条目进度断言），压力 20/20；320 MB 真实目录无头压缩采样 zip 2/5→3/5→4/5→5/5、7z 1/5→2/5→3/5→4/5→5/5；完成后无主界面且进程退出。

## 12. 第 14 轮实现补充（2026-12-22，v4 图标包与 37 格式）

- **图标资产**：`assets\icons\` 换为用户 v4 图标包：`main.ico`（双白块「简」）+ 33 个用户格式 ico（`7z / ace / apk / arj / br / bz2 / cab / cbr / cbz / cpio / deb / dmg / epub / gz / iso / jar / lz4 / lzh / lzma / msi / pkg / pmfx / rar / rpm / split / tar / tgz / war / win / xz / z / zip / zst`）+ 4 个保留旧格式图标（`wim / esd / arc / vhd`），每个 Id 生成 16/24/32/48/64/128/256 七档 PNG（`<id>-<size>.png`）与 `<id>.ico`，共 304 文件。`JianYa.App.csproj` 继续通过通配符 `assets\icons\*.*` 复制到输出 `icons\`；`main.ico` 同时用于 exe 嵌入图标与 Inno Setup 安装包图标。
- **格式目录（37 种）**：`FormatCatalog.AllFormats` 新增 `pmfx`（PMFX 磁盘映像）、`split`（`Id="split"`、`Extension="001"`、显示名「分卷压缩包」，ProgID 仍为 `JianYa.001`）以及 `ace / apk / br / cbr / cbz / epub / jar / lz4 / lzma / msi / pkg / tgz / war / win / z`；保留 `wim / esd / arc / vhd`。`FormatInfo.Id` 与 `Extension` 分离（分卷压缩 Id 为 `split`、扩展名为 `001`），图标路径用 `Id`，ProgID / 关联 / 设置页用 `Extension`。
- **设置与默认值**：`SettingsDialog` 关联页展示全部 37 项，顶部提示数量动态取 `FormatCatalog.Formats.Count`；`src\installer\default-settings.json` 默认 `AssociatedExtensions` 同步为 37 项。
- **测试**：冒烟增至 51 项，新增 `FormatCatalog 37 formats + icon assets complete`（验证 37 格式、`.pmfx` 映射、`.001` -> `split`、主图标与每个格式的 ico + 7 档 PNG 齐全）；编译 0 警告 0 错误、冒烟 51/51、压力 20/20。

## 13. 第 18 轮实现补充（2026-12-22，目录层级浏览 / 智能解压 / 主题）

- **智能解压（`JianYa.Core.Services.SmartExtractPlanner`）**：按 listing 的非 `IsAnti` 条目，取规范化路径的第一段做 `HashSet<string>(StringComparer.Ordinal)` 去重计数；去重后顶层实体数 `== 1` 返回压缩包所在目录，否则返回 `压缩包所在目录\ExtractStem(压缩包)`。`ExtractStem` 去掉 `.001` 分卷后缀与 `.tar.gz / .tar.bz2 / .tar.xz / .tar.zst / .tar.lzma` 组合后缀，空名回退「解压结果」。`HeadlessCommandRunner.SmartExtractAsync` 与 `MainWindow.ExtractStem` 都调用该 planner，旧的 `fileCount == 1` 规则已删除。
- **包内目录树（`JianYa.Core.Services.ArchiveFolderTree`）**：把 listing 条目按原始包内路径还原为目录树；没有显式目录条目的压缩包自动补隐式文件夹（合成 `ArchiveEntry(index=-1, isDirectory=true, attributes=0x10)`）；跳过 `IsAnti`；子项排序「文件夹优先，再按名称不区分大小写，再按 Ordinal」；目录节点支持 `FindFolder(path)` 查找，路径统一为无首尾 `\` 的 `\` 分隔形式。
- **主窗口目录导航（`MainWindow.xaml/.xaml.cs`、`EntryRow.cs`）**：`EntryRow.DisplayName` 只显示当前层级的末段名称，`Name` 属性同值，`FullPath` 保留规范包内路径。`MainWindow` 新增 `_tree` / `_currentFolder` / `_backStack`，`ApplyListing` 建树并定位根，`ShowCurrentFolder` 只填充当前目录直接子项；顶部 `NavBar` 提供「← 返回」「↑ 上一级」和横向可滚动的面包屑（面包屑按钮 Content 使用 `TextBlock`，避免 WPF AccessText 吞掉文件名下划线）；4 个视图都挂 `MouseDoubleClick="OnEntryDoubleClick"`，窗口 `PreviewKeyDown` 支持 Alt+← / Backspace 返回或上一级、Alt+↑ 上一级、Enter 进入选中文件夹；状态栏显示当前路径、当前项数与总条目数；关闭压缩包时清空树、当前目录与回退栈；8 种视图共用同一 `_rows` 集合。
- **主题（`Services/ThemeManager.cs`、`Themes/Monochrome.xaml`、`SettingsDialog`、`SettingsStore`）**：主题改为简记七套 + 跟随系统；旧值 `light` / `dark` 兼容映射 white / black；未知值回退 system；`Apply` 替换全部画刷、系统高亮色，并为每个 Window（含对话框）设置暗色标题栏；进度条填充、边框、凹槽、高光、阴影均由当前主题强调色推导。设置页 `ThemeBox` 8 项（跟随系统 / 纯净素白 / 深邃暗黑 / 护眼米黄 / 淡豆沙绿 / 淡中国红 / 沉敛暗紫 / 墨绿护眼）。
- **测试**：`tests\JianYa.Smoke` 第 12 节新增 2 个 Check（智能解压单实体判定、目录树构建/隐式目录/排序/查找），总项数 57；压力测试路径未改动。

## 14. 第 21 轮实现补充（2026-12-24，22 格式精简 + v8 扁平文档页图标）

- **格式目录（37 → 22）**：`FormatCatalog.AllFormats` 移除 15 个冷门/外系统格式（`ace / arj / lzh / cpio / arc / z / br / lz4 / lzma / dmg / pkg / rpm / deb / war / win`），保留 `7z / zip / rar / tar / gz / bz2 / xz / zst / tgz / iso / pmfx / cab / wim / esd / vhd / 001 / apk / cbr / cbz / epub / jar / msi`；`default-settings.json` 的 `AssociatedExtensions` 同步为 22 项。7z 引擎解压能力不受影响。
- **关联清理**：`FileAssociationService.Apply` 在处理完当前格式后调用 `CleanupRemovedFormatProgIds`，遍历 `HKCU\Software\Classes\JianYa.*`，对不在当前格式目录里的 ProgId 还原扩展名默认值、从 `OpenWithProgids` 摘除并删除 ProgId 键，旧版本遗留的 15 个格式关联在下次应用/安装注册时自动消失。
- **界面文案**：`MainWindow.xaml` 空状态支持列表与 `MainWindow.xaml.cs` 打开对话框 Filter 改为 22 格式（去掉旧格式，补上 `*.tgz / *.apk / *.cbr / *.cbz / *.epub / *.jar / *.msi`，不再列 `*.pmf`）。
- **图标资产（v8）**：`assets\icons\` 重建为 184 文件 = 23 个 `.ico`（`main` + 22 格式）× 10 帧（16/20/24/32/40/48/64/96 为 32bpp DIB，128/256 为 PNG）+ 161 个 PNG（`main` 与 22 格式各 7 档 16/24/32/48/64/128/256）。22 个格式图标统一为扁平「彩色文档页 + 折角」：16/20/24px 像素手绘页形 + 白色点阵首字母；32px 及以上 8× 超采样矢量，文字族用 Arial Black 缩写（72% 宽）、符号族用同心环（iso）/分区盘（pmfx）/田字窗（msi）/实心三角（apk）/书页线（epub）。移除 `pmf.ico` 与所有被删格式的 ico/png。
- **测试**：冒烟 `FormatCatalog 22 formats + icon assets complete` 改为断言 22 格式、`ace / lz4 / dmg` 已不在目录、22 格式与主图标的 ico + 7 档 PNG 齐全。

## 15. 第 24 轮实现补充（2026-12-25，审计修复 + 压缩后置哈希 + 诊断日志）

- **解压「并删除」硬门槛（`OperationCoordinator.RunExtract`）**：预检阶段改用 `job.SetStage("正在校验压缩包…")`，完成后 `SetStage("正在解压…")`；不再用 `PinProgress` 把进度条写成 `(Total,Total)`，避免正式解压时进度条从 100% 倒退。任务 `Completed` 后仅在 `pre.Verdict == Clean && summary.SkippedCount == 0 && summary.FailedCount == 0` 时回收源包；结构残缺（`Damaged`）、预检被跳过（`Skipped`，如需要密码）或存在被跳过/失败条目时保留源包并用 `DialogHost.ShowMessage` 提示原因。源包回收使用 `VolumeService.GetVolumeParts`，`.001` 连同连续 `.002+` 一起送回收站；回收失败保留源文件并提示错误。
- **预检 fail-closed**：`ExtractSafetyGuard.EnsureSafeAsync` 与 `NativeArchiveEngine.ExtractAsync` 的列目录阶段只放行 `PasswordRequired/WrongPassword`，其他 `JianYaException` 直接向上抛，不再静默置 `plan=null` 关闭护栏与熔断。
- **逐项询问（Ask）冲突回调**：新增 `JianYa.App.Services.ConflictPromptService.Create(Window? fallbackOwner)`：工作线程回调经 `Application.Current.Dispatcher.Invoke` 在 UI 线程弹 `ConflictDialog`，owner 依次取可见 `ProgressDialog`、可见兜底窗口，否则 `DialogHost.Prepare(dlg, null)` 居中独立显示；支持「对后续所有冲突」缓存；取消/关闭返回 `ConflictDecision.Cancel`。`MainWindow` 与 `HeadlessCommandRunner.ExtractToAsync/ExtractHereAsync` 统一使用它；无回调时原生桥对 `Ask` 的处理仍按跳过（见 `bridge.cpp`），因此所有入口都必须传 resolver。
- **回收站硬闸（`RecycleBin`）**：`MoveToRecycleBin` 前校验全部源路径所在卷为本机固定盘、NTFS、HKCU/HKLM `NoRecycleFiles` 未启用、对应卷 `NukeOnDelete == 0`；任一无法确认或禁用直接拒绝并保留源文件。`MoveOnSta` 使用 `FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI`，`PerformOperations` 返回失败/被中止或仍有残留即返回 false。不再按 `MaxCapacity` 提前拦截大文件（由系统决定回收或拒绝）；新增 `TryGetRecycleBinInfo` 调 `SHQueryRecycleBinW` 供冒烟验证文件「真的进回收站」（项目数 +1）而不是只看源文件消失。
- **状态机取消竞态（`OperationJob` / `JobRunner`）**：`JobRunner.Start` 在 `Begin()` 失败（启动前已取消）及 `TryTransition(Running)` 失败时均落到终态：已请求取消/`Cancelling` → `Cancelled`，否则记错误落 `Failed`，不再停在 `Cancelling`；`OperationJob` 新增 `Stage`/`SetStage` 阶段字段供进度框状态栏显示。
- **分卷（`VolumeService`）**：新增 `GetVolumeParts`（返回普通文件自身或 `.001` 起连续分卷）；`Split` 增加 `CancellationToken`、读取提前结束抛 `EndOfStreamException`、取消/失败清理已切分卷并在因重名让位改过名时把整包移回原路径；新增 `VerifyVolumes(parts, expectedSha256Hex, ct)` 用 `FileHashService.ComputeHashHex` 按顺序拼接流式 SHA-256 与切分前整包对比，不一致抛 `InvalidDataException`。`OperationCoordinator.RunCompress` 将切分移入工作线程并显示「正在切分分卷…」「正在校验分卷…」，复验失败清理已切分卷并抛错；分卷压缩无论是否删源都复验。
- **压缩后置哈希（`FileHashService` + `Dialog\HashResultDialog` + `AdvancedCompressDialog`）**：`HashAlgorithmKind` 支持 `Sha256/Sha512/Sha1/Md5`；`FileHashService` 使用 `IncrementalHash` + 1 MB 缓冲流式计算、支持取消，提供 `Compute`、`ComputeMany`、`ComputeHashHex`（多文件顺序拼接单遍）、`ComputeSha256Hex`、`TryParse/NormalizeKey/Key/DisplayName/Hint`，哈希输出小写十六进制。`AppSettings` 新增 `ShowHashAfterCompress`（默认 false）与 `HashAlgorithm`（默认 `"SHA256"`，非法值归一化为 `SHA256`），`SettingsStore.Normalize` 与 `default-settings.json` 同步。`AdvancedCompressDialog` 增加一行「□ 压缩完成后显示哈希值 [算法下拉]」+ 提示文案（未勾选时下拉禁用）；确定时把两项写回设置并尝试保存。`OperationCoordinator.RunCompress` 新增可选 `HashAlgorithmKind? hashAlgorithm` 参数与 `CompressRunResult(State, OutputFiles, Hashes, Warning, ErrorMessage)` 返回值：先完成创建（及删源前校验、分卷与复验），再 `SetStage("正在计算哈希值…")` 对最终输出文件计算；取消除外时哈希失败只记警告不把任务改判失败。完成后 `MainWindow` 与 `HeadlessCommandRunner` 弹 `HashResultDialog`（SHA-256/SHA-512/SHA-1/MD5 标题与提示、卷名 + 只读可选文本框、`复制哈希值` 与 `关闭` 按钮；单卷复制原始哈希，多卷复制 `文件名: 哈希` 多行；剪贴板占用时重试 3 次，失败提示手动复制）。
- **诊断日志（`AppLog`）**：`LogDirectory = SettingsStore.ConfigDirectory\logs`、`LogPath = jianya.log`；`Info/Warn/Error(string)`、`Error(string, Exception)`；超过 2 MB 轮转为 `.old`（覆盖旧 `.old`）；写入失败静默。`JobRunner` 记录任务取消/完成/失败；`OperationCoordinator` 记录解压/压缩结束路径、状态、条目统计与请求删源标志，以及回收站失败；不记录密码。
- **测试与验证**：`tests\JianYa.Smoke` 新增 9 项（回收站小文件/超大文件按项目数核验、哈希设置持久化与非法值归一化、四种算法标准向量与空文件、拼接流式哈希与 `ComputeMany`、`AppLog` 落盘、分卷 `VerifyVolumes` 通过/篡改检测/`GetVolumeParts`、分卷取消现场清理、切分中途取消清理写到一半的当前分卷（云主机写满/取消场景发现并修复的回归点）、启动前取消竞态），总数 72 → 81；冒烟 `passed=81, failed=0`。云主机（Linux，隔离 `/dev/shm` 225 MB 与 `/tmp`）跨平台破坏性测试 7/7 通过：哈希向量、分卷合并临时文件清理、切分/合并/复验/篡改检测、重名让位遇取消恢复原名、只读目录失败无残卷、切分中途取消清理残卷、写满磁盘（ENOSPC）清理写到一半的当前分卷且原包哈希不变；首轮测试发现当前写到一半的分卷未清理，已为 `VolumeService.Split` 补 `currentPartPath` 清理并复测通过。Linux 云主机无法加载 Windows x64 `7z.dll`/WPF，解压写满磁盘、文件占用、杀进程、>4GB ZIP64 等原生引擎破坏性场景未在云端执行。实机 UIA 验证：高级压缩勾选哈希 → 完成弹结果框 → 点击「复制哈希值」剪贴板与 `Get-FileHash` 一致 → 关闭后退出码 0；右键 `extract_delete` 逐项询问弹 `ConflictDialog` 选「跳过」→ 完成提示「有 1 个同名文件按策略被跳过，源压缩包已保留」且源包/已有文件均保留；无冲突解压并删除后源包被回收、目标文件内容正确。实机压力测试 `passed=20, failed=0`。压力测试结果见 `docs\压力测试记录.md`。