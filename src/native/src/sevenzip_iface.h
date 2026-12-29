// 简压内部使用的最小 7-Zip 接口子集。
//
// 内容对应 7-Zip 源码（已对照 24.09 / main 的官方头文件核对）：
//   CPP/7zip/IDecl.h             —— IID 生成规则 {23170F69-40C1-278A-0000-00GG00SS0000}
//   CPP/7zip/IStream.h           —— ISequentialInStream(3,0x01) / ISequentialOutStream(3,0x02) / IInStream(3,0x03)
//   CPP/7zip/IProgress.h         —— IProgress(0,0x05)
//   CPP/7zip/IPassword.h         —— ICryptoGetTextPassword(5,0x10)
//   CPP/7zip/Archive/IArchive.h  —— IArchiveOpenCallback(6,0x10)、IArchiveExtractCallback(6,0x20)、
//                                   IInArchive(6,0x60) 等
//   CPP/7zip/PropID.h            —— kpid* 属性编号
//
// 只有 vtable 顺序、方法签名、IID 与 7z.dll 完全一致时才是安全的。
// 改本文件前请打开上面列出的 7-Zip 源码头文件逐项核对；不要「顺手」增删虚函数。
//
// 调用约定：x64 下 STDMETHODCALLTYPE 为空，与 7-Zip 发布版二进制兼容。
// 本项目只产出 x64。

#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <objbase.h>
#include <propidl.h>
#include <cstdint>

typedef uint32_t UInt32;
typedef int32_t  Int32;
typedef uint64_t UInt64;
typedef int64_t  Int64;
// PROPID 由 Windows SDK 的 wtypes.h 定义（typedef ULONG PROPID），这里不再重复定义。

// ---- 接口 IID ---------------------------------------------------------------
// 命名规则：{23170F69-40C1-278A-0000-00<group>00<sub>0000}（组、子编号均为两位十六进制）
// 另附本文件自带的 IUnknown IID，免得依赖 uuid.lib 里的 IID_IUnknown 符号。

static const GUID JY_IID_IUnknown = {
    0x00000000, 0x0000, 0x0000, { 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46 } };
static const GUID JY_IID_IProgress = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x00, 0, 0x05, 0, 0 } };
static const GUID JY_IID_ISequentialInStream = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x03, 0, 0x01, 0, 0 } };
static const GUID JY_IID_ISequentialOutStream = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x03, 0, 0x02, 0, 0 } };
static const GUID JY_IID_IInStream = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x03, 0, 0x03, 0, 0 } };
static const GUID JY_IID_ICryptoGetTextPassword = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x05, 0, 0x10, 0, 0 } };
static const GUID JY_IID_IArchiveOpenCallback = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x06, 0, 0x10, 0, 0 } };
static const GUID JY_IID_IArchiveExtractCallback = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x06, 0, 0x20, 0, 0 } };
static const GUID JY_IID_IInArchive = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x06, 0, 0x60, 0, 0 } };
static const GUID JY_IID_IOutStream = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x03, 0, 0x04, 0, 0 } };
static const GUID JY_IID_ICryptoGetTextPassword2 = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x05, 0, 0x11, 0, 0 } };
static const GUID JY_IID_IArchiveUpdateCallback = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x06, 0, 0x80, 0, 0 } };
static const GUID JY_IID_IOutArchive = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x06, 0, 0xA0, 0, 0 } };
static const GUID JY_IID_ISetProperties = {
    0x23170F69, 0x40C1, 0x278A, { 0, 0, 0, 0x06, 0, 0x03, 0, 0 } };

// ---- 流接口 ----------------------------------------------------------------

struct JY_ISequentialInStream : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE Read(void* data, UInt32 size, UInt32* processed_size) = 0;
};

struct JY_IInStream : public JY_ISequentialInStream {
    virtual HRESULT STDMETHODCALLTYPE Seek(Int64 offset, UInt32 seek_origin, UInt64* new_position) = 0;
};

struct JY_ISequentialOutStream : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE Write(const void* data, UInt32 size, UInt32* processed_size) = 0;
};

// IOutStream（IID 组 3 子 0x04）：压缩写盘必需，7-Zip 的 Update 要求查询到它。
struct JY_IOutStream : public JY_ISequentialOutStream {
    virtual HRESULT STDMETHODCALLTYPE Seek(Int64 offset, UInt32 seek_origin, UInt64* new_position) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetSize(UInt64 new_size) = 0;
};

// ---- 回调接口 --------------------------------------------------------------
// 注意：7-Zip 明确说明 IProgress::SetCompleted 可能与 IArchiveExtractCallback 的
// GetStream / PrepareOperation / SetOperationResult 在不同线程并发调用；
// 后三者之间互不并发。

struct JY_IProgress : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE SetTotal(UInt64 total) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetCompleted(const UInt64* complete_value) = 0;
};

struct JY_IArchiveOpenCallback : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE SetTotal(const UInt64* files, const UInt64* bytes) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetCompleted(const UInt64* files, const UInt64* bytes) = 0;
};

struct JY_ICryptoGetTextPassword : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE CryptoGetTextPassword(BSTR* password) = 0;
};

struct JY_ICryptoGetTextPassword2 : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE CryptoGetTextPassword2(Int32* password_is_defined,
                                                             BSTR* password) = 0;
};

/* 更新/压缩回调：派生自 IProgress，vtable 顺序必须与官方 IArchive.h 一致：
 * IUnknown -> IProgress(SetTotal, SetCompleted) -> GetUpdateItemInfo -> GetProperty
 * -> GetStream -> SetOperationResult。 */
struct JY_IArchiveUpdateCallback : public JY_IProgress {
    virtual HRESULT STDMETHODCALLTYPE GetUpdateItemInfo(UInt32 index,
                                                        Int32* new_data,
                                                        Int32* new_props,
                                                        UInt32* index_in_archive) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetProperty(UInt32 index,
                                                  PROPID prop_id,
                                                  PROPVARIANT* value) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetStream(UInt32 index,
                                                JY_ISequentialInStream** in_stream) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetOperationResult(Int32 operation_result) = 0;
};

struct JY_ISetProperties : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE SetProperties(const wchar_t* const* names,
                                                    const PROPVARIANT* values,
                                                    UInt32 num_props) = 0;
};

struct JY_IOutArchive : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE UpdateItems(JY_ISequentialOutStream* out_stream,
                                                  UInt32 num_items,
                                                  JY_IArchiveUpdateCallback* update_callback) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetFileTimeType(UInt32* type) = 0;
};

struct JY_IArchiveExtractCallback : public JY_IProgress {
    virtual HRESULT STDMETHODCALLTYPE GetStream(UInt32 index,
                                                JY_ISequentialOutStream** out_stream,
                                                Int32 ask_extract_mode) = 0;
    virtual HRESULT STDMETHODCALLTYPE PrepareOperation(Int32 ask_extract_mode) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetOperationResult(Int32 operation_result) = 0;
};

// ---- 归档接口 --------------------------------------------------------------

struct JY_IInArchive : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE Open(JY_IInStream* stream,
                                           const UInt64* max_check_start_position,
                                           JY_IArchiveOpenCallback* open_callback) = 0;
    virtual HRESULT STDMETHODCALLTYPE Close() = 0;
    virtual HRESULT STDMETHODCALLTYPE GetNumberOfItems(UInt32* num_items) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetProperty(UInt32 index, PROPID prop_id, PROPVARIANT* value) = 0;
    virtual HRESULT STDMETHODCALLTYPE Extract(const UInt32* indices,
                                              UInt32 num_items,
                                              Int32 test_mode,
                                              JY_IArchiveExtractCallback* extract_callback) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetArchiveProperty(PROPID prop_id, PROPVARIANT* value) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetNumberOfProperties(UInt32* num_props) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetPropertyInfo(UInt32 index,
                                                      BSTR* name,
                                                      PROPID* prop_id,
                                                      VARTYPE* var_type) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetNumberOfArchiveProperties(UInt32* num_props) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetArchivePropertyInfo(UInt32 index,
                                                             BSTR* name,
                                                             PROPID* prop_id,
                                                             VARTYPE* var_type) = 0;
};

// ---- 属性编号（PropID.h 的枚举顺序，只列用到 / 备查的项）-------------------

enum : PROPID {
    JY_PID_PATH          = 3,   // kpidPath
    JY_PID_NAME          = 4,   // kpidName
    JY_PID_IS_DIR        = 6,   // kpidIsDir
    JY_PID_SIZE          = 7,   // kpidSize
    JY_PID_PACK_SIZE     = 8,   // kpidPackSize
    JY_PID_ATTR          = 9,   // kpidAttrib
    JY_PID_MTIME         = 12,  // kpidMTime
    JY_PID_SOLID         = 13,  // kpidSolid
    JY_PID_ENCRYPTED     = 15,  // kpidEncrypted
    JY_PID_CRC           = 19,  // kpidCRC
    JY_PID_IS_ANTI       = 21,  // kpidIsAnti
    JY_PID_METHOD        = 22,  // kpidMethod
    JY_PID_IS_VOLUME     = 35,  // kpidIsVolume
    JY_PID_PHY_SIZE      = 44,  // kpidPhySize
    JY_PID_HEADERS_SIZE  = 45,  // kpidHeadersSize
    JY_PID_TOTAL_SIZE    = 56,  // kpidTotalSize
};

// 格式处理器属性编号（NHandlerPropID）
enum : PROPID {
    JY_HPID_NAME       = 0,
    JY_HPID_CLASS_ID   = 1,   // VT_BSTR，内容是 16 字节二进制 GUID
    JY_HPID_EXTENSION  = 2,
    JY_HPID_ADD_EXT    = 3,
    JY_HPID_UPDATE     = 4,   // VT_BOOL：该格式是否可被 IOutArchive 更新/压缩
    JY_HPID_KEEP_NAME  = 5,
    JY_HPID_SIGNATURE  = 6,
};

// 7-Zip NAskMode（IArchiveExtractCallback::GetStream / PrepareOperation 的 ask_extract_mode）
enum : Int32 {
    JY_ASK_EXTRACT = 0,
    JY_ASK_TEST    = 1,
    JY_ASK_SKIP    = 2,
};