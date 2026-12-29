/*
 * 简压 7z.dll 桥接层 —— C ABI 头文件（ABI 2）
 *
 * 约定：
 *   - 所有导出函数使用 __cdecl 调用约定，字符集为 UTF-16（wchar_t）。
 *   - 字符串参数中的 NULL 与空串含义不同，逐函数说明。
 *   - error 缓冲区由调用方提供，失败时写入以 NUL 结尾的 UTF-16 说明文字。
 *   - 回调里的指针（JYEntry.path / method、current_path）只在回调执行期间有效，
 *     回调方如需保留必须自行拷贝。
 *   - 本 DLL 与调用方必须同为 x64。
 */
#ifndef JIANYA_BRIDGE_H
#define JIANYA_BRIDGE_H

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
#  ifdef JIANYA_NATIVE_EXPORTS
#    define JY_API __declspec(dllexport)
#  else
#    define JY_API __declspec(dllimport)
#  endif
#  define JY_CALL __cdecl
#else
#  define JY_API
#  define JY_CALL
#endif

/* 接口版本：任何不兼容改动都要 +1，托管侧 Native.AbiVersion 同步修改 */
#define JY_ABI_VERSION 2

/* 导出函数返回码 */
#define JY_OK                     0   /* 成功 */
#define JY_CANCELLED              1   /* 用户取消（进度回调返回 0） */
#define JY_PARTIAL                2   /* 流程跑完，但有条目失败；详情经 JYItemResultFn 汇报 */
#define JY_ERR_INVALID_ARG       (-1)
#define JY_ERR_NOT_INITIALIZED   (-2)
#define JY_ERR_LOAD_LIBRARY      (-3) /* 加载 7z.dll 或解析其导出失败 */
#define JY_ERR_IO                (-4) /* 读写文件失败 */
#define JY_ERR_OPEN              (-5) /* 无法识别/打开压缩包 */
#define JY_ERR_PASSWORD_REQUIRED (-6)
#define JY_ERR_WRONG_PASSWORD    (-7)
#define JY_ERR_OPERATION         (-8)
#define JY_ERR_INTERNAL          (-9)

/* 覆盖策略（对应 C# OverwritePolicy） */
#define JY_OVERWRITE_OVERWRITE   0
#define JY_OVERWRITE_SKIP        1
#define JY_OVERWRITE_RENAME      2
#define JY_OVERWRITE_NEWER       3  /* 仅当压缩包内条目的修改时间比目标文件新时才覆盖，否则跳过 */
#define JY_OVERWRITE_ASK         4  /* 逐项询问：通过 JYConflictFn 回调让调用方决定（未提供回调时按跳过处理） */

/*
 * 条目结果码（传给 JYItemResultFn）：
 *   0..9 与 7-Zip NExtract::NOperationResult 对齐，桥只做透传；
 *   100+ 为桥在写盘阶段自行判定的结果。
 */
#define JY_ITEM_OK               0
#define JY_ITEM_UNSUPPORTED      1
#define JY_ITEM_DATA_ERROR       2
#define JY_ITEM_CRC_ERROR        3
#define JY_ITEM_UNAVAILABLE      4
#define JY_ITEM_UNEXPECTED_END   5
#define JY_ITEM_DATA_AFTER_END   6
#define JY_ITEM_IS_NOT_ARC       7
#define JY_ITEM_HEADERS_ERROR    8
#define JY_ITEM_WRONG_PASSWORD   9
#define JY_ITEM_SKIPPED          100  /* 目标已存在，按「跳过」策略处理 */
#define JY_ITEM_INVALID_PATH     101  /* 条目路径净化后为空等，拒绝写入 */
#define JY_ITEM_CREATE_FAILED    102  /* 无法创建目标文件或文件夹 */

/* 单个条目。字段布局需与 C# Native.Entry 完全一致。 */
typedef struct JYEntry {
    unsigned int index;              /* 压缩包内的条目序号 */
    int is_dir;
    int encrypted;
    int is_anti;
    int has_crc;
    unsigned int crc;
    unsigned long long size;         /* 解压后大小 */
    unsigned long long packed_size;  /* 压缩后大小，未知为 0 */
    unsigned long long mtime;        /* FILETIME（UTC），0 表示未知 */
    unsigned int attrib;             /* Windows 文件属性位 */
    const wchar_t* path;             /* 条目路径（\ 分隔） */
    const wchar_t* method;           /* 压缩方法名，可能为空串 */
} JYEntry;

/* 压缩包级信息。字段布局需与 C# Native.ArchiveInfo 完全一致。 */
typedef struct JYArchiveInfo {
    wchar_t format[64];              /* 命中的格式处理器名，如 "7z"、"Zip" */
    unsigned long long physical_size;/* 压缩包文件大小（字节） */
    unsigned long long headers_size; /* 头部/索引大小，未知为 0 */
    unsigned long long total_size;   /* 所有非目录条目解压后大小之和 */
    unsigned int item_count;
    int is_solid;
    int is_encrypted;                /* 含加密头部或任一加密条目 */
    int reserved;
} JYArchiveInfo;

/*
 * 条目回调（jy_list）：逐个条目回调，仅在 jy_list 调用期间触发。
 * 不要从回调里再次调用本 DLL 的导出函数。
 */
typedef void (JY_CALL *JYEntryFn)(void* user, const JYEntry* entry);

/*
 * 进度回调（解压 / 测试 / 压缩）：
 *   completed / total 均为字节数；total 可能为 0（未知）。
 *   current_path 为当前处理的相对路径，可能为 NULL。
 *   返回非 0 表示继续，返回 0 表示取消。
 *   7-Zip 允许 IProgress 回调与其他回调并发，本桥已做串行化保护。
 */
typedef int (JY_CALL *JYProgressFn)(void* user,
                                    unsigned long long completed,
                                    unsigned long long total,
                                    const wchar_t* current_path);

/*
 * 条目结果回调（解压 / 测试 / 压缩）：
 *   每个实际处理（或本地被拒绝/跳过）的条目恰好回调一次，result 取 JY_ITEM_*。
 */
typedef void (JY_CALL *JYItemResultFn)(void* user,
                                       unsigned int index,
                                       const wchar_t* path,
                                       int result);

/*
 * 冲突询问回调（JY_OVERWRITE_ASK）：
 *   target_path 为目标磁盘文件完整路径；existing_* 是目标文件的大小与修改时间（FILETIME）；
 *   entry_* 是压缩包里该条目的大小与修改时间（FILETIME，0 表示未知）。
 *   返回：0 覆盖 / 1 跳过 / 2 重命名 / 3 取消整个解压。
 *   注意：回调在解压工作线程上触发，调用方需自行切回界面线程，不要在该回调里再次调用本 DLL。
 */
typedef int (JY_CALL *JYConflictFn)(void* user,
                                    const wchar_t* target_path,
                                    unsigned long long existing_size,
                                    unsigned long long existing_mtime,
                                    unsigned long long entry_size,
                                    unsigned long long entry_mtime);

JY_API int JY_CALL jy_abi_version(void);

/* 初始化：加载 7z.dll 并枚举其格式处理器。可重复调用。 */
JY_API int JY_CALL jy_init(const wchar_t* seven_zip_dll_path,
                           wchar_t* error,
                           int error_capacity);

/* 列出压缩包内容。 */
JY_API int JY_CALL jy_list(const wchar_t* archive_path,
                           const wchar_t* password,
                           JYArchiveInfo* info_out,
                           JYEntryFn on_entry,
                           void* user,
                           wchar_t* error,
                           int error_capacity);

/*
 * 解压（ABI 2 扩展版）。
 *   safe_write 非 0 时：在同目录创建随机唯一 "<目标>.<pid>-<tick>-<seq>.jytmp" 临时文件（CREATE_NEW，
 *   绝不覆盖已有文件），成功后原子替换目标；失败/取消只删除本次创建的临时文件。
 *   其余参数同 jy_extract。
 */
JY_API int JY_CALL jy_extract2(const wchar_t* archive_path,
                               const unsigned int* indices,
                               unsigned int count,
                               const wchar_t* out_dir,
                               const wchar_t* password,
                               int overwrite_mode,
                               int keep_directory_structure,
                               int safe_write,
                               JYProgressFn on_progress,
                               JYItemResultFn on_item_result,
                               void* user,
                               wchar_t* error,
                               int error_capacity);

/*
 * 解压（扩展版：支持 JY_OVERWRITE_NEWER / JY_OVERWRITE_ASK）。
 *   overwrite_mode 取 JY_OVERWRITE_*（3/4 见上）；其余参数同 jy_extract2。
 *   on_conflict 仅在 overwrite_mode == JY_OVERWRITE_ASK 时使用，可为 NULL（等同于跳过）。
 */
JY_API int JY_CALL jy_extract3(const wchar_t* archive_path,
                               const unsigned int* indices,
                               unsigned int count,
                               const wchar_t* out_dir,
                               const wchar_t* password,
                               int overwrite_mode,
                               int keep_directory_structure,
                               int safe_write,
                               JYProgressFn on_progress,
                               JYItemResultFn on_item_result,
                               JYConflictFn on_conflict,
                               void* user,
                               wchar_t* error,
                               int error_capacity);

/* 解压（ABI 1 兼容入口，等价于 jy_extract2 且 safe_write = 0）。 */
JY_API int JY_CALL jy_extract(const wchar_t* archive_path,
                              const unsigned int* indices,
                              unsigned int count,
                              const wchar_t* out_dir,
                              const wchar_t* password,
                              int overwrite_mode,
                              int keep_directory_structure,
                              JYProgressFn on_progress,
                              JYItemResultFn on_item_result,
                              void* user,
                              wchar_t* error,
                              int error_capacity);

/* 测试（只读校验，不写盘）。 */
JY_API int JY_CALL jy_test(const wchar_t* archive_path,
                           const unsigned int* indices,
                           unsigned int count,
                           const wchar_t* password,
                           JYProgressFn on_progress,
                           JYItemResultFn on_item_result,
                           void* user,
                           wchar_t* error,
                           int error_capacity);

/* 压缩（新建压缩包）的条目描述。 */
typedef struct JYCreateItem {
    const wchar_t* disk_path;        /* 磁盘上的源路径 */
    const wchar_t* arc_path;         /* 写进压缩包内的相对路径（\ 分隔） */
    int is_dir;
} JYCreateItem;

/*
 * 新建压缩包。
 *   format："7z" 或 "zip"（不区分大小写）。
 *   level：0..9；其它值表示不设置（由 7z.dll 用默认等级）。
 *   password：NULL/空串表示不加密；encrypt_names 仅 7z 生效（同时加密文件名/头部）。
 *   分卷（volume）由托管侧在成功后切分文件实现，本函数不处理分卷。
 *   返回码：JY_OK / JY_CANCELLED / JY_PARTIAL / JY_ERR_*。
 */
JY_API int JY_CALL jy_create(const wchar_t* out_path,
                             const wchar_t* format,
                             int level,
                             const wchar_t* password,
                             int encrypt_names,
                             const JYCreateItem* items,
                             unsigned int item_count,
                             JYProgressFn on_progress,
                             JYItemResultFn on_item_result,
                             void* user,
                             wchar_t* error,
                             int error_capacity);

#ifdef __cplusplus
}
#endif

#endif /* JIANYA_BRIDGE_H */