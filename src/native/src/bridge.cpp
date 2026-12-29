// 简压 7z.dll 桥接层（JianYa.Native.dll）实现
//
// 设计要点：
//   1. 只对外暴露纯 C ABI（见 include/jianya_bridge.h），C# 侧用 P/Invoke 调用；
//   2. 所有 7-Zip COM 风格接口、PROPVARIANT、BSTR 都封闭在本文件内；
//   3. 导出函数内不允许 C++ 异常穿越 C ABI（每个入口都有 try/catch）；
//   4. 7-Zip 允许 IProgress::SetCompleted 与 IArchiveExtractCallback 的方法并发，
//      因此进度相关的共享状态全部由 ExtractCallback::mutex_ 保护；
//      条目级状态（current_*）只在 7-Zip 保证串行的 GetStream / PrepareOperation /
//      SetOperationResult 之间使用，不需要锁。
//   5. 解压采用「同目录随机唯一 .jytmp 临时文件 → 成功后 MoveFileEx 原子替换」，
//      不会覆盖目标目录里用户已有的 .jytmp 文件；失败/取消只删本次创建的临时文件。
//      压缩输出同样先写唯一临时文件，成功后再原子替换，失败不会破坏已有压缩包。

#define JIANYA_NATIVE_EXPORTS
#include "jianya_bridge.h"
#include "sevenzip_iface.h"

#include <oleauto.h>

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <exception>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "oleaut32.lib")
#pragma comment(lib, "advapi32.lib")

namespace {

// ============================================================================
// 基础工具
// ============================================================================

constexpr UInt32 kNoIndex = 0xFFFFFFFFu;
constexpr DWORD kProgressIntervalMs = 45;

void SetError(wchar_t* buffer, int capacity, const wchar_t* message) {
    if (!buffer || capacity <= 0) return;
    if (!message) message = L"";
    int len = static_cast<int>(std::wcslen(message));
    if (len > capacity - 1) len = capacity - 1;
    std::wmemcpy(buffer, message, static_cast<size_t>(len));
    buffer[len] = L'\0';
}

void ClearError(wchar_t* buffer, int capacity) {
    if (buffer && capacity > 0) buffer[0] = L'\0';
}

std::wstring SysErrorText(DWORD code) {
    wchar_t* msg = nullptr;
    DWORD n = FormatMessageW(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM |
                                 FORMAT_MESSAGE_IGNORE_INSERTS,
                             nullptr, code, 0, reinterpret_cast<LPWSTR>(&msg), 0, nullptr);
    std::wstring text;
    if (n && msg) {
        text.assign(msg, n);
        while (!text.empty() && (text.back() == L'\r' || text.back() == L'\n' || text.back() == L' '))
            text.pop_back();
    }
    if (msg) LocalFree(msg);
    if (text.empty()) text = L"错误码 " + std::to_wstring(code);
    return text;
}

std::wstring HrText(HRESULT hr) {
    wchar_t buf[32];
    std::swprintf(buf, 32, L"0x%08X", static_cast<unsigned int>(hr));
    return std::wstring(buf);
}

std::wstring ToLowerAscii(std::wstring s) {
    for (auto& c : s) {
        if (c >= L'A' && c <= L'Z') c = static_cast<wchar_t>(c - L'A' + L'a');
    }
    return s;
}

// ============================================================================
// 路径工具
// ============================================================================

std::wstring DirName(const std::wstring& path) {
    size_t pos = path.find_last_of(L"\\/");
    if (pos == std::wstring::npos) return std::wstring();
    if (pos == 2 && path.size() >= 3 && path[1] == L':') return path.substr(0, 3);  // "C:\"
    return path.substr(0, pos);
}

std::wstring BaseName(const std::wstring& path) {
    size_t pos = path.find_last_of(L"\\/");
    return pos == std::wstring::npos ? path : path.substr(pos + 1);
}

std::wstring JoinPath(const std::wstring& a, const std::wstring& b) {
    if (a.empty()) return b;
    if (b.empty()) return a;
    wchar_t last = a.back();
    if (last == L'\\' || last == L'/') return a + b;
    return a + L'\\' + b;
}

// 超过传统 MAX_PATH 的路径加 \\?\ 前缀，让 Win32 API 支持到 32767 个字符。
std::wstring LongPath(const std::wstring& path) {
    if (path.size() < 240) return path;
    if (path.compare(0, 4, L"\\\\?\\") == 0) return path;
    if (path.size() >= 2 && path[0] == L'\\' && path[1] == L'\\') {
        return L"\\\\?\\UNC\\" + path.substr(2);
    }
    return L"\\\\?\\" + path;
}

bool FileExistsW(const std::wstring& path, UInt64* size_out = nullptr) {
    WIN32_FILE_ATTRIBUTE_DATA data;
    if (!GetFileAttributesExW(LongPath(path).c_str(), GetFileExInfoStandard, &data)) return false;
    if (size_out) *size_out = (static_cast<UInt64>(data.nFileSizeHigh) << 32) | data.nFileSizeLow;
    return true;
}

bool EnsureDirectoryTree(const std::wstring& path) {
    if (path.empty()) return true;
    DWORD attr = GetFileAttributesW(LongPath(path).c_str());
    if (attr != INVALID_FILE_ATTRIBUTES) return (attr & FILE_ATTRIBUTE_DIRECTORY) != 0;
    std::wstring parent = DirName(path);
    if (!parent.empty() && parent != path) {
        if (!EnsureDirectoryTree(parent)) return false;
    }
    if (CreateDirectoryW(LongPath(path).c_str(), nullptr)) return true;
    return GetLastError() == ERROR_ALREADY_EXISTS;
}

// 在 base_path 同目录创建一个唯一临时文件（CREATE_NEW，绝不覆盖已有文件）。
// 成功返回已打开的写句柄和临时路径；失败返回 INVALID_HANDLE_VALUE。
HANDLE CreateUniqueTempFile(const std::wstring& base_path, std::wstring& out_path) {
    static std::atomic<UInt64> sequence{0};
    const DWORD pid = GetCurrentProcessId();
    const UInt64 tick = GetTickCount64();
    for (int attempt = 0; attempt < 200; ++attempt) {
        UInt64 seq = sequence.fetch_add(1);
        std::wstring candidate = base_path + L"." + std::to_wstring(pid) + L"-" +
                                 std::to_wstring(tick) + L"-" + std::to_wstring(seq) + L"-" +
                                 std::to_wstring(attempt) + L".jytmp";
        HANDLE h = CreateFileW(LongPath(candidate).c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW,
                               FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h != INVALID_HANDLE_VALUE) {
            out_path = std::move(candidate);
            return h;
        }
        DWORD err = GetLastError();
        if (err != ERROR_FILE_EXISTS && err != ERROR_ALREADY_EXISTS) return INVALID_HANDLE_VALUE;
    }
    return INVALID_HANDLE_VALUE;
}

// 用于比较输出路径与源路径的规范化键：绝对路径、统一分隔符、小写（Windows 不区分大小写）。
std::wstring FullPathKey(const std::wstring& path) {
    DWORD need = GetFullPathNameW(path.c_str(), 0, nullptr, nullptr);
    std::wstring full;
    if (need > 0) {
        full.resize(need);
        DWORD n = GetFullPathNameW(path.c_str(), need, full.data(), nullptr);
        if (n > 0 && n < need) full.resize(n);
        else full = path;
    } else {
        full = path;
    }
    while (full.size() > 3 && (full.back() == L'\\' || full.back() == L'/')) full.pop_back();
    for (auto& c : full) {
        if (c == L'/') c = L'\\';
        if (c >= L'A' && c <= L'Z') c = static_cast<wchar_t>(c - L'A' + L'a');
    }
    return full;
}

// 生成 "名字 (1).ext"、"名字 (2).ext" …… 直到找到未占用的路径。
std::wstring AutoRename(const std::wstring& full_path) {
    std::wstring dir = DirName(full_path);
    std::wstring base = BaseName(full_path);
    std::wstring stem = base;
    std::wstring ext;
    size_t dot = base.rfind(L'.');
    if (dot != std::wstring::npos && dot > 0) {
        stem = base.substr(0, dot);
        ext = base.substr(dot);
    }
    for (int i = 1; i < 100000; ++i) {
        std::wstring candidate = JoinPath(dir, stem + L" (" + std::to_wstring(i) + L")" + ext);
        if (!FileExistsW(candidate)) return candidate;
    }
    return full_path;  // 理论上到不了这里
}

bool IsReservedDeviceName(const std::wstring& segment) {
    std::wstring stem = segment;
    size_t dot = stem.find(L'.');
    if (dot != std::wstring::npos) stem = stem.substr(0, dot);
    for (auto& c : stem) {
        if (c >= L'a' && c <= L'z') c = static_cast<wchar_t>(c - L'a' + L'A');
    }
    if (stem == L"CON" || stem == L"PRN" || stem == L"AUX" || stem == L"NUL") return true;
    if (stem.size() == 4 && (stem.compare(0, 3, L"COM") == 0 || stem.compare(0, 3, L"LPT") == 0) &&
        stem[3] >= L'1' && stem[3] <= L'9') {
        return true;
    }
    return false;
}

// 把压缩包内的路径净化为安全的相对路径：
//   - 空段、"." 丢弃；".." 丢弃；同时去掉非法字符；
//   - 保留根目录的盘符/分隔符一律不出现（输出永远是相对路径）；
//   - keep_structure 为 false 时只保留文件名部分（扁平解压）；
//   - 结果以 '\' 分隔，没有前导/尾随分隔符；空字符串表示该条目被拒绝。
std::wstring SanitizeRelativePath(const std::wstring& raw, bool keep_structure) {
    std::wstring out;
    std::wstring seg;
    auto flush = [&]() {
        if (seg.empty()) return;
        // Windows 文件名非法字符与控制字符替换为 '_'
        for (auto& c : seg) {
            if (c < 0x20 || c == L'<' || c == L'>' || c == L':' || c == L'"' ||
                c == L'|' || c == L'?' || c == L'*') {
                c = L'_';
            }
        }
        while (!seg.empty() && (seg.back() == L' ' || seg.back() == L'.')) seg.pop_back();
        if (seg == L"." || seg == L"..") {
            seg.clear();
            return;
        }
        if (seg.empty() || IsReservedDeviceName(seg)) {
            seg.clear();
            return;
        }
        out += seg;
        out += L'\\';
        seg.clear();
    };
    for (wchar_t c : raw) {
        if (c == L'/' || c == L'\\') flush();
        else seg += c;
    }
    flush();
    while (!out.empty() && out.back() == L'\\') out.pop_back();
    if (out.empty()) return out;
    if (!keep_structure) return BaseName(out);
    return out;
}

// ============================================================================
// PROPVARIANT 小工具
// ============================================================================

struct PropVar {
    PROPVARIANT v;
    PropVar() { std::memset(&v, 0, sizeof(v)); }  // 全 0 == VT_EMPTY
    ~PropVar() { PropVariantClear(&v); }
    PropVar(const PropVar&) = delete;
    PropVar& operator=(const PropVar&) = delete;
};

std::wstring PropStr(const PROPVARIANT& v) {
    if (v.vt == VT_BSTR && v.bstrVal) return std::wstring(v.bstrVal, SysStringLen(v.bstrVal));
    return std::wstring();
}

bool PropBool(const PROPVARIANT& v) {
    if (v.vt == VT_BOOL) return v.boolVal != VARIANT_FALSE;
    if (v.vt == VT_UI4) return v.ulVal != 0;
    if (v.vt == VT_I4) return v.lVal != 0;
    return false;
}

UInt64 PropU64(const PROPVARIANT& v) {
    switch (v.vt) {
        case VT_UI8: return static_cast<UInt64>(v.uhVal.QuadPart);
        case VT_I8: return v.hVal.QuadPart < 0 ? 0 : static_cast<UInt64>(v.hVal.QuadPart);
        case VT_UI4: return v.ulVal;
        case VT_I4: return v.lVal < 0 ? 0 : static_cast<UInt64>(v.lVal);
        case VT_UI2: return v.uiVal;
        case VT_UI1: return v.bVal;
        default: return 0;
    }
}

UInt64 PropFileTime(const PROPVARIANT& v) {
    if (v.vt != VT_FILETIME) return 0;
    return (static_cast<UInt64>(v.filetime.dwHighDateTime) << 32) | v.filetime.dwLowDateTime;
}

std::wstring ItemStr(JY_IInArchive* arc, UInt32 index, PROPID prop_id) {
    PropVar v;
    if (arc->GetProperty(index, prop_id, &v.v) != S_OK) return std::wstring();
    return PropStr(v.v);
}

UInt64 ItemU64(JY_IInArchive* arc, UInt32 index, PROPID prop_id) {
    PropVar v;
    if (arc->GetProperty(index, prop_id, &v.v) != S_OK) return 0;
    return PropU64(v.v);
}

bool ItemBool(JY_IInArchive* arc, UInt32 index, PROPID prop_id) {
    PropVar v;
    if (arc->GetProperty(index, prop_id, &v.v) != S_OK) return false;
    return PropBool(v.v);
}

UInt32 ItemU32(JY_IInArchive* arc, UInt32 index, PROPID prop_id, bool* has_value) {
    PropVar v;
    if (has_value) *has_value = false;
    if (arc->GetProperty(index, prop_id, &v.v) != S_OK) return 0;
    if (has_value) *has_value = (v.v.vt != VT_EMPTY && v.v.vt != VT_NULL);
    return static_cast<UInt32>(PropU64(v.v));
}

UInt64 ItemFileTime(JY_IInArchive* arc, UInt32 index, PROPID prop_id) {
    PropVar v;
    if (arc->GetProperty(index, prop_id, &v.v) != S_OK) return 0;
    return PropFileTime(v.v);
}

// ============================================================================
// 引擎全局状态（仅在 jy_init 中写入一次，之后只读）
// ============================================================================

typedef HRESULT(WINAPI* FnCreateObject)(const GUID* clsid, const GUID* iid, void** out);
typedef HRESULT(WINAPI* FnGetHandlerProperty2)(UInt32 index, PROPID prop_id, PROPVARIANT* value);

struct HandlerInfo {
    GUID clsid{};
    std::wstring name;
    std::vector<std::wstring> extensions;
    bool can_update = false;
};

std::mutex g_init_mutex;
bool g_initialized = false;
HMODULE g_module = nullptr;
FnCreateObject g_create_object = nullptr;
FnGetHandlerProperty2 g_get_handler_property2 = nullptr;
std::vector<HandlerInfo> g_handlers;

std::vector<std::wstring> SplitExtensions(const std::wstring& raw) {
    std::vector<std::wstring> out;
    std::wstring cur;
    auto flush = [&]() {
        if (cur.empty()) return;
        for (auto& c : cur) {
            if (c >= L'A' && c <= L'Z') c = static_cast<wchar_t>(c - L'A' + L'a');
        }
        if (!cur.empty() && cur.front() == L'.') cur.erase(cur.begin());
        if (!cur.empty()) out.push_back(cur);
        cur.clear();
    };
    for (wchar_t c : raw) {
        if (c == L' ' || c == L'\t' || c == L'\r' || c == L'\n' || c == L',' || c == L';') flush();
        else cur += c;
    }
    flush();
    return out;
}

int InitEngine(const wchar_t* dll_path, std::wstring& error) {
    HMODULE mod = LoadLibraryExW(dll_path, nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!mod) {
        error = L"无法加载 7z.dll（" + std::wstring(dll_path) + L"）：" + SysErrorText(GetLastError());
        return JY_ERR_LOAD_LIBRARY;
    }

    auto create_object = reinterpret_cast<FnCreateObject>(
        reinterpret_cast<void*>(GetProcAddress(mod, "CreateObject")));
    auto get_prop = reinterpret_cast<FnGetHandlerProperty2>(
        reinterpret_cast<void*>(GetProcAddress(mod, "GetHandlerProperty2")));
    if (!create_object || !get_prop) {
        FreeLibrary(mod);
        error = L"7z.dll 缺少 CreateObject 或 GetHandlerProperty2 导出函数（需要 7-Zip 官方 7z.dll）";
        return JY_ERR_LOAD_LIBRARY;
    }

    std::vector<HandlerInfo> handlers;
    for (UInt32 i = 0; i < 256; ++i) {
        PropVar name_var;
        HRESULT hr = get_prop(i, JY_HPID_NAME, &name_var.v);
        if (hr != S_OK) break;
        if (name_var.v.vt != VT_BSTR || !name_var.v.bstrVal) continue;

        PropVar clsid_var;
        if (get_prop(i, JY_HPID_CLASS_ID, &clsid_var.v) != S_OK ||
            clsid_var.v.vt != VT_BSTR || !clsid_var.v.bstrVal ||
            SysStringByteLen(clsid_var.v.bstrVal) < sizeof(GUID)) {
            continue;
        }

        HandlerInfo h;
        std::memcpy(&h.clsid, clsid_var.v.bstrVal, sizeof(GUID));
        h.name.assign(name_var.v.bstrVal, SysStringLen(name_var.v.bstrVal));

        PropVar ext_var;
        if (get_prop(i, JY_HPID_EXTENSION, &ext_var.v) == S_OK &&
            ext_var.v.vt == VT_BSTR && ext_var.v.bstrVal) {
            h.extensions = SplitExtensions(
                std::wstring(ext_var.v.bstrVal, SysStringLen(ext_var.v.bstrVal)));
        }

        PropVar update_var;
        if (get_prop(i, JY_HPID_UPDATE, &update_var.v) == S_OK && update_var.v.vt == VT_BOOL) {
            h.can_update = update_var.v.boolVal != VARIANT_FALSE;
        }

        if (!h.name.empty()) handlers.push_back(std::move(h));
    }

    if (handlers.empty()) {
        FreeLibrary(mod);
        error = L"7z.dll 没有返回任何格式处理器";
        return JY_ERR_LOAD_LIBRARY;
    }

    g_module = mod;
    g_create_object = create_object;
    g_get_handler_property2 = get_prop;
    g_handlers = std::move(handlers);
    g_initialized = true;
    return JY_OK;
}

// ============================================================================
// 流实现
// ============================================================================

class WinInStream final : public JY_IInStream {
public:
    WinInStream() = default;
    ~WinInStream() {
        if (handle_ != INVALID_HANDLE_VALUE) CloseHandle(handle_);
    }

    bool Open(const std::wstring& path) {
        handle_ = CreateFileW(LongPath(path).c_str(), GENERIC_READ,
                              FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                              nullptr, OPEN_EXISTING,
                              FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
        return handle_ != INVALID_HANDLE_VALUE;
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        if (IsEqualIID(iid, JY_IID_IUnknown) || IsEqualIID(iid, JY_IID_IInStream) ||
            IsEqualIID(iid, JY_IID_ISequentialInStream)) {
            *out = static_cast<JY_IInStream*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&ref_count_));
    }

    ULONG STDMETHODCALLTYPE Release() override {
        LONG remaining = InterlockedDecrement(&ref_count_);
        if (remaining == 0) {
            delete this;
            return 0;
        }
        return static_cast<ULONG>(remaining);
    }

    HRESULT STDMETHODCALLTYPE Read(void* data, UInt32 size, UInt32* processed_size) override {
        if (processed_size) *processed_size = 0;
        if (!data) return E_POINTER;
        if (size == 0) return S_OK;
        DWORD got = 0;
        if (!ReadFile(handle_, data, size, &got, nullptr)) {
            return HRESULT_FROM_WIN32(GetLastError());
        }
        if (processed_size) *processed_size = got;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE Seek(Int64 offset, UInt32 seek_origin, UInt64* new_position) override {
        DWORD move_method;
        switch (seek_origin) {
            case STREAM_SEEK_SET: move_method = FILE_BEGIN; break;
            case STREAM_SEEK_CUR: move_method = FILE_CURRENT; break;
            case STREAM_SEEK_END: move_method = FILE_END; break;
            default: return STG_E_INVALIDFUNCTION;
        }
        LARGE_INTEGER distance;
        distance.QuadPart = offset;
        LARGE_INTEGER result;
        if (!SetFilePointerEx(handle_, distance, &result, move_method)) {
            return HRESULT_FROM_WIN32(GetLastError());
        }
        if (new_position) *new_position = static_cast<UInt64>(result.QuadPart);
        return S_OK;
    }

private:
    LONG ref_count_ = 1;
    HANDLE handle_ = INVALID_HANDLE_VALUE;
};

class OutFileStream final : public JY_IOutStream {
public:
    explicit OutFileStream(HANDLE handle) : handle_(handle) {}

    ~OutFileStream() {
        if (handle_ != INVALID_HANDLE_VALUE) CloseHandle(handle_);
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        if (IsEqualIID(iid, JY_IID_IUnknown) || IsEqualIID(iid, JY_IID_ISequentialOutStream) ||
            IsEqualIID(iid, JY_IID_IOutStream)) {
            *out = static_cast<JY_IOutStream*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&ref_count_));
    }

    ULONG STDMETHODCALLTYPE Release() override {
        LONG remaining = InterlockedDecrement(&ref_count_);
        if (remaining == 0) {
            delete this;
            return 0;
        }
        return static_cast<ULONG>(remaining);
    }

    HRESULT STDMETHODCALLTYPE Write(const void* data, UInt32 size, UInt32* processed_size) override {
        if (processed_size) *processed_size = 0;
        if (size == 0) return S_OK;
        if (!data) return E_POINTER;
        DWORD written = 0;
        if (!WriteFile(handle_, data, size, &written, nullptr)) {
            return HRESULT_FROM_WIN32(GetLastError());
        }
        if (processed_size) *processed_size = written;
        return written == size ? S_OK : E_FAIL;
    }

    HRESULT STDMETHODCALLTYPE Seek(Int64 offset, UInt32 seek_origin, UInt64* new_position) override {
        DWORD move_method;
        switch (seek_origin) {
            case STREAM_SEEK_SET: move_method = FILE_BEGIN; break;
            case STREAM_SEEK_CUR: move_method = FILE_CURRENT; break;
            case STREAM_SEEK_END: move_method = FILE_END; break;
            default: return STG_E_INVALIDFUNCTION;
        }
        LARGE_INTEGER distance;
        distance.QuadPart = offset;
        LARGE_INTEGER result;
        if (!SetFilePointerEx(handle_, distance, &result, move_method)) {
            return HRESULT_FROM_WIN32(GetLastError());
        }
        if (new_position) *new_position = static_cast<UInt64>(result.QuadPart);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE SetSize(UInt64 new_size) override {
        LARGE_INTEGER position;
        position.QuadPart = static_cast<LONGLONG>(new_size);
        if (!SetFilePointerEx(handle_, position, nullptr, FILE_BEGIN)) {
            return HRESULT_FROM_WIN32(GetLastError());
        }
        if (!SetEndOfFile(handle_)) {
            return HRESULT_FROM_WIN32(GetLastError());
        }
        return S_OK;
    }

private:
    LONG ref_count_ = 1;
    HANDLE handle_;
};

// ============================================================================
// 打开回调（open 阶段）：带密码应答
// ============================================================================

class OpenCallback final : public JY_IArchiveOpenCallback, public JY_ICryptoGetTextPassword {
public:
    explicit OpenCallback(const std::wstring& password)
        : has_password_(!password.empty()), password_(password) {}

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        if (IsEqualIID(iid, JY_IID_IUnknown) || IsEqualIID(iid, JY_IID_IArchiveOpenCallback)) {
            *out = static_cast<JY_IArchiveOpenCallback*>(this);
        } else if (IsEqualIID(iid, JY_IID_ICryptoGetTextPassword)) {
            *out = static_cast<JY_ICryptoGetTextPassword*>(this);
        } else {
            *out = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&ref_count_));
    }

    ULONG STDMETHODCALLTYPE Release() override {
        return static_cast<ULONG>(InterlockedDecrement(&ref_count_));
    }

    HRESULT STDMETHODCALLTYPE SetTotal(const UInt64*, const UInt64*) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE SetCompleted(const UInt64*, const UInt64*) override { return S_OK; }

    HRESULT STDMETHODCALLTYPE CryptoGetTextPassword(BSTR* password) override {
        if (!password) return E_POINTER;
        password_requested_.store(true);
        if (!has_password_) {
            password_missing_.store(true);
            return E_ABORT;
        }
        *password = SysAllocString(password_.c_str());
        return *password ? S_OK : E_OUTOFMEMORY;
    }

    bool password_requested() const { return password_requested_.load(); }
    bool password_missing() const { return password_missing_.load(); }

private:
    LONG ref_count_ = 1;
    bool has_password_;
    std::wstring password_;
    std::atomic<bool> password_requested_{false};
    std::atomic<bool> password_missing_{false};
};

// ============================================================================
// 打开压缩包：按扩展名优先、其余处理器兜底的顺序逐个尝试
// ============================================================================

enum class OpenStatus { Ok, PasswordRequired, WrongPassword, Failed };

struct OpenedArchive {
    JY_IInStream* stream = nullptr;   // 必须比 archive 活得久（handler 内部可能还持有引用）
    JY_IInArchive* archive = nullptr;
    std::wstring format_name;

    OpenedArchive() = default;
    ~OpenedArchive() { Reset(); }
    OpenedArchive(const OpenedArchive&) = delete;
    OpenedArchive& operator=(const OpenedArchive&) = delete;

    void Reset() {
        if (archive) {
            archive->Release();
            archive = nullptr;
        }
        if (stream) {
            stream->Release();
            stream = nullptr;   // 解除引用时 WinInStream 析构并关闭文件句柄
        }
    }
};

int OpenArchive(const std::wstring& path,
                const std::wstring& password,
                OpenedArchive& out,
                std::wstring& error,
                OpenStatus& status) {
    status = OpenStatus::Failed;

    DWORD attr = GetFileAttributesW(LongPath(path).c_str());
    if (attr == INVALID_FILE_ATTRIBUTES) {
        error = L"找不到文件：" + path + L"（" + SysErrorText(GetLastError()) + L"）";
        return JY_ERR_IO;
    }
    if (attr & FILE_ATTRIBUTE_DIRECTORY) {
        error = L"目标是文件夹，不是压缩包：" + path;
        return JY_ERR_IO;
    }

    std::wstring ext;
    {
        std::wstring base = BaseName(path);
        size_t dot = base.rfind(L'.');
        if (dot != std::wstring::npos && dot + 1 < base.size()) {
            ext = ToLowerAscii(base.substr(dot + 1));
        }
    }

    // 扩展名匹配的处理器优先，其余按 7z.dll 枚举顺序兜底。
    std::vector<const HandlerInfo*> ordered;
    ordered.reserve(g_handlers.size());
    auto matches_ext = [&](const HandlerInfo& h) {
        return !ext.empty() &&
               std::find(h.extensions.begin(), h.extensions.end(), ext) != h.extensions.end();
    };
    for (const auto& h : g_handlers) {
        if (matches_ext(h)) ordered.push_back(&h);
    }
    for (const auto& h : g_handlers) {
        if (!matches_ext(h)) ordered.push_back(&h);
    }

    bool saw_password_required = false;
    bool saw_wrong_password = false;

    for (const HandlerInfo* h : ordered) {
        JY_IInArchive* arc = nullptr;
        HRESULT hr = g_create_object(&h->clsid, &JY_IID_IInArchive, reinterpret_cast<void**>(&arc));
        if (hr != S_OK || !arc) continue;

        WinInStream* stream = new WinInStream();
        if (!stream->Open(path)) {
            DWORD open_error = GetLastError();
            stream->Release();
            arc->Release();
            error = L"无法读取文件：" + path + L"（" + SysErrorText(open_error) + L"）";
            return JY_ERR_IO;
        }

        OpenCallback callback(password);
        UInt64 max_check = 1ULL << 23;  // 与 7zMain.c 示例一致
        hr = arc->Open(stream, &max_check, static_cast<JY_IArchiveOpenCallback*>(&callback));

        if (hr == S_OK) {
            out.Reset();
            out.stream = stream;  // 接管引用（引用计数 1），handler 若自己 AddRef 也由它自己 Release
            out.archive = arc;    // 接管 CreateObject 返回的引用
            out.format_name = h->name;
            status = OpenStatus::Ok;
            return JY_OK;
        }

        stream->Release();
        arc->Release();

        if (callback.password_missing()) {
            saw_password_required = true;
        } else if (callback.password_requested()) {
            saw_wrong_password = true;  // 给了密码但 handler 打开失败，且期间要过密码
        }
    }

    if (saw_wrong_password) {
        status = OpenStatus::WrongPassword;
        error = L"密码错误，无法打开压缩包";
        return JY_ERR_WRONG_PASSWORD;
    }
    if (saw_password_required) {
        status = OpenStatus::PasswordRequired;
        error = L"此压缩包需要密码";
        return JY_ERR_PASSWORD_REQUIRED;
    }
    error = L"无法打开：不是受支持的压缩包，或文件已损坏";
    return JY_ERR_OPEN;
}

// ============================================================================
// 写文件时间的辅助
// ============================================================================

void ApplyFileMetadata(const std::wstring& path, UInt64 mtime, bool has_attrib, UInt32 attrib) {
    HANDLE h = CreateFileW(LongPath(path).c_str(), FILE_WRITE_ATTRIBUTES,
                           FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    if (h != INVALID_HANDLE_VALUE) {
        if (mtime != 0) {
            FILETIME ft;
            ft.dwLowDateTime = static_cast<DWORD>(mtime & 0xFFFFFFFFu);
            ft.dwHighDateTime = static_cast<DWORD>(mtime >> 32);
            SetFileTime(h, nullptr, nullptr, &ft);
        }
        CloseHandle(h);
    }
    if (has_attrib) {
        const DWORD keep_mask = FILE_ATTRIBUTE_READONLY | FILE_ATTRIBUTE_HIDDEN |
                                FILE_ATTRIBUTE_SYSTEM | FILE_ATTRIBUTE_ARCHIVE;
        DWORD a = attrib & keep_mask;
        if (a == 0) a = FILE_ATTRIBUTE_NORMAL;
        SetFileAttributesW(LongPath(path).c_str(), a);
    }
}

// ============================================================================
// 解压 / 测试 回调
// ============================================================================

class ExtractCallback final : public JY_IArchiveExtractCallback, public JY_ICryptoGetTextPassword {
public:
    ExtractCallback(JY_IInArchive* archive,
                    std::wstring out_dir,
                    int overwrite_mode,
                    bool keep_path,
                    bool safe_write,
                    const std::wstring& password,
                    JYProgressFn on_progress,
                    JYItemResultFn on_item_result,
                    JYConflictFn on_conflict,
                    void* user)
        : archive_(archive),
          out_dir_(std::move(out_dir)),
          overwrite_mode_(overwrite_mode),
          keep_path_(keep_path),
          safe_write_(safe_write),
          has_password_(!password.empty()),
          password_(password),
          on_progress_(on_progress),
          on_item_result_(on_item_result),
          on_conflict_(on_conflict),
          user_(user) {}

    ~ExtractCallback() { CleanupPendingTemp(); }

    void SetTotalHint(UInt64 hint) { total_hint_ = hint; }

    bool canceled() const { return canceled_.load(); }
    bool wrong_password() const { return wrong_password_.load(); }
    bool password_missing() const { return password_missing_.load(); }
    unsigned problem_count() const { return item_problem_count_.load(); }

    // ---- IUnknown ----
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        if (IsEqualIID(iid, JY_IID_IUnknown) || IsEqualIID(iid, JY_IID_IProgress) ||
            IsEqualIID(iid, JY_IID_IArchiveExtractCallback)) {
            *out = static_cast<JY_IArchiveExtractCallback*>(this);
        } else if (IsEqualIID(iid, JY_IID_ICryptoGetTextPassword)) {
            *out = static_cast<JY_ICryptoGetTextPassword*>(this);
        } else {
            *out = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&ref_count_));
    }

    ULONG STDMETHODCALLTYPE Release() override {
        return static_cast<ULONG>(InterlockedDecrement(&ref_count_));
    }

    // ---- IProgress（7-Zip 允许这两个方法与下面三个方法并发调用）----
    HRESULT STDMETHODCALLTYPE SetTotal(UInt64 total) override {
        if (canceled_.load()) return E_ABORT;
        {
            std::lock_guard<std::mutex> lock(mutex_);
            if (total > handler_total_) handler_total_ = total;
        }
        EmitProgress(true);
        return canceled_.load() ? E_ABORT : S_OK;
    }

    HRESULT STDMETHODCALLTYPE SetCompleted(const UInt64* complete_value) override {
        if (canceled_.load()) return E_ABORT;
        if (complete_value) {
            std::lock_guard<std::mutex> lock(mutex_);
            if (*complete_value > completed_value_) completed_value_ = *complete_value;
        }
        if (!EmitProgress(false)) return E_ABORT;
        return S_OK;
    }

    // ---- IArchiveExtractCallback（这三个方法由 7-Zip 保证彼此串行）----
    HRESULT STDMETHODCALLTYPE GetStream(UInt32 index,
                                        JY_ISequentialOutStream** out_stream,
                                        Int32 ask_extract_mode) override {
        if (!out_stream) return E_POINTER;
        *out_stream = nullptr;
        ResetItem();

        current_index_ = index;
        current_raw_path_ = ItemStr(archive_, index, JY_PID_PATH);
        if (current_raw_path_.empty()) current_raw_path_ = ItemStr(archive_, index, JY_PID_NAME);
        current_is_dir_ = ItemBool(archive_, index, JY_PID_IS_DIR);
        current_size_ = ItemU64(archive_, index, JY_PID_SIZE);
        current_mtime_ = ItemFileTime(archive_, index, JY_PID_MTIME);
        {
            PropVar v;
            current_has_attrib_ =
                archive_->GetProperty(index, JY_PID_ATTR, &v.v) == S_OK && v.v.vt == VT_UI4;
            current_attrib_ = current_has_attrib_ ? v.v.ulVal : 0;
        }

        std::wstring safe = SanitizeRelativePath(current_raw_path_, keep_path_);
        SetDisplayPath(safe.empty() ? current_raw_path_ : safe);

        if (IsCanceled()) return E_ABORT;

        if (ask_extract_mode == JY_ASK_TEST) {
            current_action_ = Action::Test;
            EmitProgress(true);
            return IsCanceled() ? E_ABORT : S_OK;
        }
        if (ask_extract_mode != JY_ASK_EXTRACT) {
            // kSkip 等：不写盘、不计入结果
            current_action_ = Action::None;
            return S_OK;
        }

        if (current_is_dir_) {
            if (!safe.empty() && !EnsureDirectoryTree(JoinPath(out_dir_, safe))) {
                ReportLocal(index, JY_ITEM_CREATE_FAILED);
                EmitProgress(true);
                return IsCanceled() ? E_ABORT : S_OK;
            }
            current_action_ = Action::Directory;
            EmitProgress(true);
            return IsCanceled() ? E_ABORT : S_OK;
        }

        if (safe.empty()) {
            ReportLocal(index, JY_ITEM_INVALID_PATH);
            EmitProgress(true);
            return IsCanceled() ? E_ABORT : S_OK;
        }

        std::wstring full = JoinPath(out_dir_, safe);
        DWORD exist_attr = GetFileAttributesW(LongPath(full).c_str());
        if (exist_attr != INVALID_FILE_ATTRIBUTES) {
            if (exist_attr & FILE_ATTRIBUTE_DIRECTORY) {
                ReportLocal(index, JY_ITEM_CREATE_FAILED);  // 目标处是文件夹，无法当文件写
                EmitProgress(true);
                return IsCanceled() ? E_ABORT : S_OK;
            }
            int action = overwrite_mode_;
            if (overwrite_mode_ == JY_OVERWRITE_NEWER) {
                WIN32_FILE_ATTRIBUTE_DATA existing{};
                bool got = GetFileAttributesExW(LongPath(full).c_str(), GetFileExInfoStandard, &existing) != 0;
                unsigned long long existing_mtime = got
                    ? ((unsigned long long)existing.ftLastWriteTime.dwHighDateTime << 32) |
                      existing.ftLastWriteTime.dwLowDateTime
                    : 0;
                // 压缩包条目时间未知（0）时保守跳过，不盲目覆盖用户文件
                action = (got && current_mtime_ != 0 && current_mtime_ > existing_mtime)
                             ? JY_OVERWRITE_OVERWRITE
                             : JY_OVERWRITE_SKIP;
            } else if (overwrite_mode_ == JY_OVERWRITE_ASK) {
                if (on_conflict_) {
                    WIN32_FILE_ATTRIBUTE_DATA existing{};
                    bool got = GetFileAttributesExW(LongPath(full).c_str(), GetFileExInfoStandard, &existing) != 0;
                    unsigned long long existing_size = got
                        ? ((unsigned long long)existing.nFileSizeHigh << 32) | existing.nFileSizeLow
                        : 0;
                    unsigned long long existing_mtime = got
                        ? ((unsigned long long)existing.ftLastWriteTime.dwHighDateTime << 32) |
                          existing.ftLastWriteTime.dwLowDateTime
                        : 0;
                    int choice = on_conflict_(user_, full.c_str(), existing_size, existing_mtime,
                                              current_size_, current_mtime_);
                    if (choice == 3) {
                        canceled_.store(true);  // 用户选择取消整个解压
                        return E_ABORT;
                    }
                    action = (choice == 1 || choice == 2) ? choice : JY_OVERWRITE_OVERWRITE;
                } else {
                    action = JY_OVERWRITE_SKIP;
                }
            }
            if (action == JY_OVERWRITE_SKIP) {
                ReportLocal(index, JY_ITEM_SKIPPED);
                EmitProgress(true);
                return IsCanceled() ? E_ABORT : S_OK;
            }
            if (action == JY_OVERWRITE_RENAME) {
                full = AutoRename(full);
                DWORD renamed_attr = GetFileAttributesW(LongPath(full).c_str());
                if (renamed_attr != INVALID_FILE_ATTRIBUTES &&
                    !(renamed_attr & FILE_ATTRIBUTE_DIRECTORY)) {
                    current_target_existed_ = true;
                    current_target_attr_ = renamed_attr;
                }
            } else {
                current_target_existed_ = true;
                current_target_attr_ = exist_attr;
                // 安全写入（默认）下先不动已有目标文件；只在不走临时文件的旧路径里预先清属性
                if (!safe_write_) {
                    SetFileAttributesW(LongPath(full).c_str(), FILE_ATTRIBUTE_NORMAL);
                }
            }
        }

        if (!EnsureDirectoryTree(DirName(full))) {
            ReportLocal(index, JY_ITEM_CREATE_FAILED);
            EmitProgress(true);
            return IsCanceled() ? E_ABORT : S_OK;
        }

        std::wstring write_path;
        HANDLE file = INVALID_HANDLE_VALUE;
        if (safe_write_) {
            // 随机唯一临时文件名，绝不覆盖目标目录里已有的 .jytmp 文件。
            file = CreateUniqueTempFile(full, write_path);
        } else {
            write_path = full;
            file = CreateFileW(LongPath(write_path).c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr,
                               CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        }
        if (file == INVALID_HANDLE_VALUE) {
            ReportLocal(index, JY_ITEM_CREATE_FAILED);
            EmitProgress(true);
            return IsCanceled() ? E_ABORT : S_OK;
        }

        current_disk_path_ = full;
        current_write_path_ = write_path;
        current_committed_ = false;
        current_action_ = Action::Writing;
        *out_stream = new OutFileStream(file);
        EmitProgress(true);
        return IsCanceled() ? E_ABORT : S_OK;
    }

    HRESULT STDMETHODCALLTYPE PrepareOperation(Int32) override {
        return IsCanceled() ? E_ABORT : S_OK;
    }

    HRESULT STDMETHODCALLTYPE SetOperationResult(Int32 op_res) override {
        if (current_action_ != Action::None) {
            if (!current_reported_) {
                if (current_action_ == Action::Writing && op_res == JY_ITEM_OK) {
                    std::wstring src = current_write_path_.empty() ? current_disk_path_ : current_write_path_;
                    ApplyFileMetadata(src, current_mtime_, current_has_attrib_, current_attrib_);
                    if (!current_write_path_.empty() && current_write_path_ != current_disk_path_) {
                        bool cleared_readonly = false;
                        if (current_target_existed_ &&
                            (current_target_attr_ & FILE_ATTRIBUTE_READONLY)) {
                            // 只读目标无法被 MoveFileEx 替换；只临时去掉只读，失败时恢复原属性
                            SetFileAttributesW(LongPath(current_disk_path_).c_str(), FILE_ATTRIBUTE_NORMAL);
                            cleared_readonly = true;
                        }
                        if (!MoveFileExW(LongPath(current_write_path_).c_str(),
                                         LongPath(current_disk_path_).c_str(),
                                         MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
                            if (cleared_readonly) {
                                SetFileAttributesW(LongPath(current_disk_path_).c_str(), current_target_attr_);
                            }
                            op_res = JY_ITEM_CREATE_FAILED;
                        } else {
                            current_committed_ = true;
                        }
                    } else {
                        current_committed_ = true;
                    }
                }
                if (on_item_result_ && current_index_ != kNoIndex) {
                    on_item_result_(user_, current_index_, current_raw_path_.c_str(), op_res);
                }
                if (op_res != JY_ITEM_OK) {
                    item_problem_count_.fetch_add(1);
                    if (op_res == JY_ITEM_WRONG_PASSWORD) {
                        wrong_password_.store(true);
                    }
                    // 解压失败：只删本次创建的临时文件（或旧直接写入路径下的残片）
                    if (current_action_ == Action::Writing) {
                        if (!current_write_path_.empty()) {
                            // 归档元数据可能把临时文件设成只读，先清属性确保能删掉
                            SetFileAttributesW(LongPath(current_write_path_).c_str(), FILE_ATTRIBUTE_NORMAL);
                            DeleteFileW(LongPath(current_write_path_).c_str());
                        } else if (!current_disk_path_.empty()) {
                            DeleteFileW(LongPath(current_disk_path_).c_str());
                        }
                    }
                }
            }
            if (!current_is_dir_ && !current_raw_path_.empty()) {
                std::lock_guard<std::mutex> lock(mutex_);
                finished_bytes_ += current_size_;
            }
        }
        ResetItem();
        EmitProgress(true);
        return IsCanceled() ? E_ABORT : S_OK;
    }

    // ---- ICryptoGetTextPassword ----
    HRESULT STDMETHODCALLTYPE CryptoGetTextPassword(BSTR* password) override {
        if (!password) return E_POINTER;
        password_requested_.store(true);
        if (!has_password_) {
            password_missing_.store(true);
            return E_ABORT;
        }
        *password = SysAllocString(password_.c_str());
        return *password ? S_OK : E_OUTOFMEMORY;
    }

private:
    enum class Action { None, Directory, Test, Writing, Reported };

    bool IsCanceled() const { return canceled_.load(); }

    void SetDisplayPath(const std::wstring& path) {
        std::lock_guard<std::mutex> lock(mutex_);
        display_path_ = path;
    }

    // 在本地处理阶段直接给出条目结果（跳过 / 路径无效 / 创建失败）。
    // 这样 SetOperationResult 里看到 current_reported_ 为 true 就不会再报一次。
    void ReportLocal(UInt32 index, int result_code) {
        if (on_item_result_) on_item_result_(user_, index, current_raw_path_.c_str(), result_code);
        current_reported_ = true;
        current_action_ = Action::Reported;
        if (result_code != JY_ITEM_SKIPPED) {
            item_problem_count_.fetch_add(1);
        }
    }

    void CleanupPendingTemp() {
        if (!current_committed_ && !current_write_path_.empty() && !current_disk_path_.empty() &&
            current_write_path_ != current_disk_path_) {
            SetFileAttributesW(LongPath(current_write_path_).c_str(), FILE_ATTRIBUTE_NORMAL);
            DeleteFileW(LongPath(current_write_path_).c_str());
        }
    }

    void ResetItem() {
        CleanupPendingTemp();
        current_index_ = kNoIndex;
        current_raw_path_.clear();
        current_disk_path_.clear();
        current_write_path_.clear();
        current_committed_ = false;
        current_target_existed_ = false;
        current_target_attr_ = 0;
        current_is_dir_ = false;
        current_size_ = 0;
        current_mtime_ = 0;
        current_attrib_ = 0;
        current_has_attrib_ = false;
        current_reported_ = false;
        current_action_ = Action::None;
    }

    bool EmitProgress(bool force) {
        if (!on_progress_) return !canceled_.load();
        std::lock_guard<std::mutex> lock(mutex_);
        if (canceled_.load()) return false;
        DWORD now = GetTickCount();
        if (!force && now - last_tick_ < kProgressIntervalMs) return true;
        last_tick_ = now;

        UInt64 total = total_hint_ > 0 ? total_hint_ : handler_total_;
        UInt64 done = finished_bytes_;
        if (completed_value_ > done) done = completed_value_;
        if (total < done) total = done;

        int r = on_progress_(user_, done, total, display_path_.c_str());
        if (r == 0) {
            canceled_.store(true);
            return false;
        }
        return true;
    }

    LONG ref_count_ = 1;
    JY_IInArchive* archive_;
    std::wstring out_dir_;
    int overwrite_mode_;
    bool keep_path_;
    bool safe_write_;
    bool has_password_;
    std::wstring password_;
    JYProgressFn on_progress_;
    JYItemResultFn on_item_result_;
    JYConflictFn on_conflict_;
    void* user_;

    // 进度相关：可能被 IProgress 与条目回调并发访问，全部由 mutex_ 保护
    std::mutex mutex_;
    DWORD last_tick_ = 0;
    UInt64 handler_total_ = 0;
    UInt64 total_hint_ = 0;
    UInt64 completed_value_ = 0;
    UInt64 finished_bytes_ = 0;
    std::wstring display_path_;

    std::atomic<bool> canceled_{false};
    std::atomic<bool> wrong_password_{false};
    std::atomic<bool> password_missing_{false};
    std::atomic<bool> password_requested_{false};
    std::atomic<unsigned> item_problem_count_{0};

    // 条目级状态：仅在 7-Zip 保证串行的 GetStream / PrepareOperation / SetOperationResult 中使用
    UInt32 current_index_ = kNoIndex;
    std::wstring current_raw_path_;
    std::wstring current_disk_path_;
    std::wstring current_write_path_;
    bool current_committed_ = false;
    bool current_target_existed_ = false;
    DWORD current_target_attr_ = 0;
    bool current_is_dir_ = false;
    UInt64 current_size_ = 0;
    UInt64 current_mtime_ = 0;
    UInt32 current_attrib_ = 0;
    bool current_has_attrib_ = false;
    bool current_reported_ = false;
    Action current_action_ = Action::None;
};

// 7-Zip 大多数格式会在 SetTotal 里给出总量；这里再按条目大小算一份兜底值，
// 保证 SetTotal 不被调用时进度条也能按已完成条目推进。
UInt64 ComputeTotalHint(JY_IInArchive* arc, const UInt32* indices, UInt32 count) {
    UInt32 n = 0;
    if (arc->GetNumberOfItems(&n) != S_OK) return 0;
    UInt64 total = 0;
    if (!indices) {
        for (UInt32 i = 0; i < n; ++i) {
            if (!ItemBool(arc, i, JY_PID_IS_DIR)) total += ItemU64(arc, i, JY_PID_SIZE);
        }
    } else {
        for (UInt32 k = 0; k < count; ++k) {
            UInt32 i = indices[k];
            if (i < n && !ItemBool(arc, i, JY_PID_IS_DIR)) total += ItemU64(arc, i, JY_PID_SIZE);
        }
    }
    return total;
}

// ============================================================================
// jy_extract / jy_test 的共同实现
// ============================================================================

int RunExtract(bool test_mode,
               const wchar_t* archive_path,
               const UInt32* indices,
               UInt32 count,
               const wchar_t* out_dir,
               const wchar_t* password,
               int overwrite_mode,
               int keep_directory_structure,
               bool safe_write,
               JYProgressFn on_progress,
               JYItemResultFn on_item_result,
               JYConflictFn on_conflict,
               void* user,
               wchar_t* error,
               int error_cap) {
    ClearError(error, error_cap);

    if (!archive_path || !archive_path[0]) {
        SetError(error, error_cap, L"压缩包路径为空");
        return JY_ERR_INVALID_ARG;
    }
    if (!g_initialized) {
        SetError(error, error_cap, L"内核尚未初始化，请先调用 jy_init");
        return JY_ERR_NOT_INITIALIZED;
    }
    if (count == 0) indices = nullptr;  // 空数组等价于「全部条目」
    if (indices && count > 0) {
        for (UInt32 k = 1; k < count; ++k) {
            if (indices[k] <= indices[k - 1]) {
                SetError(error, error_cap, L"条目序号必须按升序排列且不重复");
                return JY_ERR_INVALID_ARG;
            }
        }
    }
    if (!test_mode) {
        if (!out_dir || !out_dir[0]) {
            SetError(error, error_cap, L"解压目标文件夹为空");
            return JY_ERR_INVALID_ARG;
        }
        if (overwrite_mode != JY_OVERWRITE_OVERWRITE && overwrite_mode != JY_OVERWRITE_SKIP &&
            overwrite_mode != JY_OVERWRITE_RENAME && overwrite_mode != JY_OVERWRITE_NEWER &&
            overwrite_mode != JY_OVERWRITE_ASK) {
            SetError(error, error_cap, L"未知的覆盖策略");
            return JY_ERR_INVALID_ARG;
        }
    }

    std::wstring err;
    OpenStatus open_status = OpenStatus::Failed;
    OpenedArchive arc;
    int rc = OpenArchive(archive_path, password ? password : L"", arc, err, open_status);
    if (rc != JY_OK) {
        SetError(error, error_cap, err.c_str());
        return rc;
    }

    std::wstring out;
    if (!test_mode) {
        out = out_dir;
        while (out.size() > 3 && (out.back() == L'\\' || out.back() == L'/')) out.pop_back();
        if (!EnsureDirectoryTree(out)) {
            SetError(error, error_cap, L"无法创建解压目标文件夹");
            return JY_ERR_IO;
        }
    }

    UInt64 total_hint = ComputeTotalHint(arc.archive, indices, count);

    ExtractCallback callback(arc.archive, out, overwrite_mode, keep_directory_structure != 0,
                             safe_write, password ? password : L"", on_progress, on_item_result,
                             on_conflict, user);
    callback.SetTotalHint(total_hint);

    UInt32 num_items = indices ? count : 0xFFFFFFFFu;  // 0xFFFFFFFF == 全部
    Int32 test_flag = test_mode ? 1 : 0;
    HRESULT hr = arc.archive->Extract(indices, num_items, test_flag,
                                      static_cast<JY_IArchiveExtractCallback*>(&callback));

    if (callback.canceled()) {
        SetError(error, error_cap, L"已取消");
        return JY_CANCELLED;
    }
    if (callback.wrong_password()) {
        SetError(error, error_cap, L"密码错误，请重新输入");
        return JY_ERR_WRONG_PASSWORD;
    }
    if (callback.password_missing()) {
        SetError(error, error_cap, L"此压缩包需要密码");
        return JY_ERR_PASSWORD_REQUIRED;
    }
    if (callback.problem_count() > 0) {
        std::wstring msg = L"有 " + std::to_wstring(callback.problem_count()) + L" 个项目未能成功处理";
        SetError(error, error_cap, msg.c_str());
        return JY_PARTIAL;
    }
    if (hr != S_OK) {
        std::wstring msg = L"操作失败（" + HrText(hr) + L"）";
        SetError(error, error_cap, msg.c_str());
        return JY_ERR_OPERATION;
    }
    return JY_OK;
}

// ============================================================================
// jy_list 的实现
// ============================================================================

int ListArchive(const wchar_t* archive_path,
                const wchar_t* password,
                JYArchiveInfo* info_out,
                JYEntryFn on_entry,
                void* user,
                wchar_t* error,
                int error_cap) {
    ClearError(error, error_cap);

    if (!archive_path || !archive_path[0]) {
        SetError(error, error_cap, L"压缩包路径为空");
        return JY_ERR_INVALID_ARG;
    }
    if (!info_out) {
        SetError(error, error_cap, L"info_out 不能为空");
        return JY_ERR_INVALID_ARG;
    }
    if (!g_initialized) {
        SetError(error, error_cap, L"内核尚未初始化，请先调用 jy_init");
        return JY_ERR_NOT_INITIALIZED;
    }

    std::wstring err;
    OpenStatus open_status = OpenStatus::Failed;
    OpenedArchive arc;
    int rc = OpenArchive(archive_path, password ? password : L"", arc, err, open_status);
    if (rc != JY_OK) {
        SetError(error, error_cap, err.c_str());
        return rc;
    }

    JYArchiveInfo info{};
    size_t name_len = std::min<size_t>(arc.format_name.size(), 63);
    std::wmemcpy(info.format, arc.format_name.c_str(), name_len);
    info.format[name_len] = L'\0';

    UInt64 file_size = 0;
    if (FileExistsW(archive_path, &file_size)) info.physical_size = file_size;

    {
        PropVar v;
        if (arc.archive->GetArchiveProperty(JY_PID_PHY_SIZE, &v.v) == S_OK) {
            UInt64 size = PropU64(v.v);
            if (size > 0) info.physical_size = size;
        }
    }
    {
        PropVar v;
        if (arc.archive->GetArchiveProperty(JY_PID_HEADERS_SIZE, &v.v) == S_OK) {
            info.headers_size = PropU64(v.v);
        }
    }
    {
        PropVar v;
        if (arc.archive->GetArchiveProperty(JY_PID_SOLID, &v.v) == S_OK) {
            info.is_solid = PropBool(v.v) ? 1 : 0;
        }
    }
    {
        PropVar v;
        if (arc.archive->GetArchiveProperty(JY_PID_ENCRYPTED, &v.v) == S_OK && PropBool(v.v)) {
            info.is_encrypted = 1;
        }
    }

    UInt32 count = 0;
    if (arc.archive->GetNumberOfItems(&count) != S_OK) count = 0;
    info.item_count = count;

    for (UInt32 i = 0; i < count; ++i) {
        JYEntry e{};
        e.index = i;

        std::wstring path = ItemStr(arc.archive, i, JY_PID_PATH);
        if (path.empty()) path = ItemStr(arc.archive, i, JY_PID_NAME);
        std::wstring method = ItemStr(arc.archive, i, JY_PID_METHOD);

        e.path = path.c_str();
        e.method = method.c_str();
        e.size = ItemU64(arc.archive, i, JY_PID_SIZE);
        e.packed_size = ItemU64(arc.archive, i, JY_PID_PACK_SIZE);
        e.is_dir = ItemBool(arc.archive, i, JY_PID_IS_DIR) ? 1 : 0;
        e.encrypted = ItemBool(arc.archive, i, JY_PID_ENCRYPTED) ? 1 : 0;
        e.is_anti = ItemBool(arc.archive, i, JY_PID_IS_ANTI) ? 1 : 0;
        e.mtime = ItemFileTime(arc.archive, i, JY_PID_MTIME);
        e.attrib = ItemU32(arc.archive, i, JY_PID_ATTR, nullptr);

        bool has_crc = false;
        e.crc = ItemU32(arc.archive, i, JY_PID_CRC, &has_crc);
        e.has_crc = has_crc ? 1 : 0;

        if (e.encrypted) info.is_encrypted = 1;
        if (!e.is_dir) info.total_size += e.size;

        if (on_entry) on_entry(user, &e);
    }

    *info_out = info;
    return JY_OK;
}

}  // namespace

// ============================================================================
// 压缩（新建压缩包）：IOutArchive + IArchiveUpdateCallback
// ============================================================================

struct PreparedCreateItem {
    std::wstring disk_path;
    std::wstring arc_path;
    bool is_dir = false;
    UInt64 size = 0;
    FILETIME mtime{};
    DWORD attrib = 0;
};

class UpdateCallback final : public JY_IArchiveUpdateCallback, public JY_ICryptoGetTextPassword2 {
public:
    UpdateCallback(const std::vector<PreparedCreateItem>& items,
                   const std::wstring& password,
                   JYProgressFn on_progress,
                   JYItemResultFn on_item_result,
                   void* user)
        : items_(items),
          has_password_(!password.empty()),
          password_(password),
          on_progress_(on_progress),
          on_item_result_(on_item_result),
          user_(user),
          reported_(items.size(), 0) {
        UInt64 sum = 0;
        for (const auto& it : items_) {
            if (!it.is_dir) sum += it.size;
        }
        total_ = sum;
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        if (IsEqualIID(iid, JY_IID_IUnknown) || IsEqualIID(iid, JY_IID_IArchiveUpdateCallback) ||
            IsEqualIID(iid, JY_IID_IProgress)) {
            *out = static_cast<JY_IArchiveUpdateCallback*>(this);
        } else if (IsEqualIID(iid, JY_IID_ICryptoGetTextPassword2)) {
            *out = static_cast<JY_ICryptoGetTextPassword2*>(this);
        } else {
            *out = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&ref_count_));
    }

    ULONG STDMETHODCALLTYPE Release() override {
        return static_cast<ULONG>(InterlockedDecrement(&ref_count_));
    }

    HRESULT STDMETHODCALLTYPE SetTotal(UInt64 total) override {
        std::lock_guard<std::mutex> lock(mutex_);
        total_ = total;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE SetCompleted(const UInt64* complete_value) override {
        if (canceled_.load()) return E_ABORT;
        if (!on_progress_) return S_OK;
        UInt64 completed = complete_value ? *complete_value : 0;
        UInt64 total = 0;
        std::wstring path;
        bool emit = false;
        {
            DWORD now = GetTickCount();
            std::lock_guard<std::mutex> lock(mutex_);
            total = total_;
            path = current_path_;
            if (now - last_tick_ >= kProgressIntervalMs || completed >= total_) {
                last_tick_ = now;
                emit = true;
            }
        }
        if (emit && on_progress_(user_, completed, total, path.c_str()) == 0) {
            canceled_.store(true);
            return E_ABORT;
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetUpdateItemInfo(UInt32 index,
                                                Int32* new_data,
                                                Int32* new_props,
                                                UInt32* index_in_archive) override {
        if (index >= items_.size()) return E_INVALIDARG;
        if (new_data) *new_data = 1;
        if (new_props) *new_props = 1;
        if (index_in_archive) *index_in_archive = 0xFFFFFFFFu;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetProperty(UInt32 index,
                                          PROPID prop_id,
                                          PROPVARIANT* value) override {
        if (!value) return E_POINTER;
        PropVariantInit(value);
        if (index >= items_.size()) return E_INVALIDARG;
        const PreparedCreateItem& it = items_[index];
        switch (prop_id) {
            case JY_PID_PATH:
                value->vt = VT_BSTR;
                value->bstrVal = SysAllocString(it.arc_path.c_str());
                return value->bstrVal ? S_OK : E_OUTOFMEMORY;
            case JY_PID_IS_DIR:
                value->vt = VT_BOOL;
                value->boolVal = it.is_dir ? VARIANT_TRUE : VARIANT_FALSE;
                return S_OK;
            case JY_PID_SIZE:
                value->vt = VT_UI8;
                value->uhVal.QuadPart = it.is_dir ? 0 : it.size;
                return S_OK;
            case JY_PID_MTIME:
                if (it.mtime.dwLowDateTime != 0 || it.mtime.dwHighDateTime != 0) {
                    value->vt = VT_FILETIME;
                    value->filetime = it.mtime;
                }
                return S_OK;
            case JY_PID_ATTR:
                value->vt = VT_UI4;
                value->ulVal = it.attrib;
                return S_OK;
            case JY_PID_IS_ANTI:
                value->vt = VT_BOOL;
                value->boolVal = VARIANT_FALSE;
                return S_OK;
            default:
                return S_OK;  // VT_EMPTY：交给 7-Zip 用默认值
        }
    }

    HRESULT STDMETHODCALLTYPE GetStream(UInt32 index,
                                        JY_ISequentialInStream** in_stream) override {
        if (!in_stream) return E_POINTER;
        *in_stream = nullptr;
        if (index >= items_.size()) return E_INVALIDARG;
        const PreparedCreateItem& it = items_[index];
        {
            std::lock_guard<std::mutex> lock(mutex_);
            current_path_ = it.arc_path;
            current_index_ = index;
        }
        if (it.is_dir) return S_OK;
        if (canceled_.load()) return E_ABORT;
        auto* stream = new WinInStream();
        if (!stream->Open(it.disk_path)) {
            DWORD err = GetLastError();
            delete stream;
            return HRESULT_FROM_WIN32(err);
        }
        *in_stream = stream;  // 初始引用计数为 1，由 7-Zip 负责 Release
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE SetOperationResult(Int32 operation_result) override {
        if (operation_result != 0) item_problem_count_.fetch_add(1);
        // 每个条目处理完立即上报条目结果，托管侧据此推进「条目进度」。
        // 7-Zip 保证 GetStream / SetOperationResult 串行，这里只对共享的当前索引与
        // 已上报标记加锁；回调本身在锁外执行，避免与 SetCompleted 互相阻塞。
        JYItemResultFn callback = on_item_result_;
        if (!callback) return S_OK;
        UInt32 index = kNoIndex;
        std::wstring path;
        {
            std::lock_guard<std::mutex> lock(mutex_);
            index = current_index_;
            if (index < items_.size() && !reported_[index]) {
                reported_[index] = 1;
                path = items_[index].arc_path;
            } else {
                index = kNoIndex;
            }
        }
        if (index != kNoIndex) {
            callback(user_, index, path.c_str(), operation_result == 0 ? JY_ITEM_OK : JY_ITEM_DATA_ERROR);
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE CryptoGetTextPassword2(Int32* password_is_defined,
                                                      BSTR* password) override {
        if (!password_is_defined || !password) return E_POINTER;
        if (!has_password_) {
            *password_is_defined = 0;
            *password = nullptr;
            return S_OK;
        }
        *password_is_defined = 1;
        *password = SysAllocString(password_.c_str());
        return *password ? S_OK : E_OUTOFMEMORY;
    }

    bool canceled() const { return canceled_.load(); }
    int problem_count() const { return item_problem_count_.load(); }

    /// 兜底：少数未经过 SetOperationResult 的条目（如 7-Zip 跳过的项）按成功补齐，
    /// 保证每个条目恰好回调一次、总数与 item_count 一致。
    void ReportAllOk() {
        if (!on_item_result_) return;
        for (UInt32 i = 0; i < items_.size(); ++i) {
            {
                std::lock_guard<std::mutex> lock(mutex_);
                if (reported_[i]) continue;
                reported_[i] = 1;
            }
            on_item_result_(user_, i, items_[i].arc_path.c_str(), JY_ITEM_OK);
        }
    }

private:
    const std::vector<PreparedCreateItem>& items_;
    bool has_password_;
    std::wstring password_;
    JYProgressFn on_progress_;
    JYItemResultFn on_item_result_;
    void* user_;
    LONG ref_count_ = 1;
    std::mutex mutex_;
    UInt64 total_ = 0;
    DWORD last_tick_ = 0;
    std::wstring current_path_;
    UInt32 current_index_ = kNoIndex;
    std::vector<unsigned char> reported_;
    std::atomic<bool> canceled_{false};
    std::atomic<int> item_problem_count_{0};
};

const HandlerInfo* FindUpdateHandler(const std::wstring& format_lower) {
    for (const auto& h : g_handlers) {
        if (h.can_update && ToLowerAscii(h.name) == format_lower) return &h;
    }
    return nullptr;
}

int CreateArchive(const wchar_t* out_path,
                  const wchar_t* format,
                  int level,
                  const wchar_t* password,
                  int encrypt_names,
                  const JYCreateItem* items,
                  UInt32 item_count,
                  JYProgressFn on_progress,
                  JYItemResultFn on_item_result,
                  void* user,
                  wchar_t* error,
                  int error_cap) {
    ClearError(error, error_cap);
    if (!g_initialized) {
        SetError(error, error_cap, L"引擎尚未初始化（请先调用 jy_init）");
        return JY_ERR_NOT_INITIALIZED;
    }
    if (!out_path || !out_path[0] || !format || !format[0] || !items || item_count == 0) {
        SetError(error, error_cap, L"压缩参数无效");
        return JY_ERR_INVALID_ARG;
    }
    const std::wstring fmt = ToLowerAscii(format);
    if (fmt != L"7z" && fmt != L"zip") {
        SetError(error, error_cap, L"当前只支持压缩为 7z 或 zip");
        return JY_ERR_INVALID_ARG;
    }
    const HandlerInfo* handler = FindUpdateHandler(fmt);
    if (!handler) {
        SetError(error, error_cap, (L"7z.dll 中找不到可用的 " + fmt + L" 压缩处理器").c_str());
        return JY_ERR_OPERATION;
    }

    std::vector<PreparedCreateItem> prepared;
    prepared.reserve(item_count);
    for (UInt32 i = 0; i < item_count; ++i) {
        const JYCreateItem& src = items[i];
        if (!src.disk_path || !src.disk_path[0]) {
            SetError(error, error_cap, (L"第 " + std::to_wstring(i + 1) + L" 个待压缩项缺少源路径").c_str());
            return JY_ERR_INVALID_ARG;
        }
        WIN32_FILE_ATTRIBUTE_DATA data;
        if (!GetFileAttributesExW(LongPath(src.disk_path).c_str(), GetFileExInfoStandard, &data)) {
            SetError(error, error_cap,
                     (L"找不到要压缩的源文件：" + std::wstring(src.disk_path)).c_str());
            return JY_ERR_IO;
        }
        PreparedCreateItem it;
        it.disk_path = src.disk_path;
        it.arc_path = (src.arc_path && src.arc_path[0]) ? src.arc_path : BaseName(src.disk_path);
        it.is_dir = (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
        it.size = (static_cast<UInt64>(data.nFileSizeHigh) << 32) | data.nFileSizeLow;
        it.mtime = data.ftLastWriteTime;
        it.attrib = data.dwFileAttributes;
        prepared.push_back(std::move(it));
    }

    // 输出路径不能是任何待压缩源项（否则会先截断、再读源，最终把源文件删掉）
    const std::wstring out_key = FullPathKey(out_path);
    for (const auto& it : prepared) {
        if (FullPathKey(it.disk_path) == out_key) {
            SetError(error, error_cap, L"压缩包输出路径不能与要压缩的源文件或文件夹相同，请修改文件名或保存位置。");
            return JY_ERR_INVALID_ARG;
        }
    }

    JY_IOutArchive* out_arc = nullptr;
    HRESULT hr = g_create_object(&handler->clsid, &JY_IID_IOutArchive,
                                 reinterpret_cast<void**>(&out_arc));
    if (hr != S_OK || !out_arc) {
        SetError(error, error_cap, (L"无法创建压缩对象：" + HrText(hr)).c_str());
        return JY_ERR_OPERATION;
    }

    // 设置压缩属性：等级 x；7z 加密头部 he；zip 加密算法 em=AES256
    const std::wstring pwd = password ? password : L"";
    const bool has_password = !pwd.empty();
    JY_ISetProperties* set_props = nullptr;
    hr = out_arc->QueryInterface(JY_IID_ISetProperties, reinterpret_cast<void**>(&set_props));
    if (hr == S_OK && set_props) {
        const wchar_t* names[3];
        PROPVARIANT values[3];
        for (int k = 0; k < 3; ++k) PropVariantInit(&values[k]);
        UInt32 n = 0;
        if (level >= 0 && level <= 9) {
            names[n] = L"x";
            values[n].vt = VT_UI4;
            values[n].ulVal = static_cast<ULONG>(level);
            ++n;
        }
        if (has_password && fmt == L"7z") {
            names[n] = L"he";
            values[n].vt = VT_BOOL;
            values[n].boolVal = encrypt_names ? VARIANT_TRUE : VARIANT_FALSE;
            ++n;
        }
        if (has_password && fmt == L"zip") {
            names[n] = L"em";
            values[n].vt = VT_BSTR;
            values[n].bstrVal = SysAllocString(L"AES256");
            ++n;
        }
        hr = n > 0 ? set_props->SetProperties(names, values, n) : S_OK;
        for (UInt32 k = 0; k < n; ++k) PropVariantClear(&values[k]);
        set_props->Release();
        set_props = nullptr;
        if (hr != S_OK) {
            out_arc->Release();
            SetError(error, error_cap, (L"设置压缩参数失败：" + HrText(hr)).c_str());
            return JY_ERR_INVALID_ARG;
        }
    }

    // 先写同目录唯一临时文件，成功后再原子替换到最终路径：
    // 失败/取消只删临时文件，绝不破坏已存在的同名压缩包。
    std::wstring temp_path;
    HANDLE out_file = CreateUniqueTempFile(out_path, temp_path);
    if (out_file == INVALID_HANDLE_VALUE) {
        DWORD e = GetLastError();
        out_arc->Release();
        SetError(error, error_cap, (L"无法创建压缩包：" + SysErrorText(e)).c_str());
        return JY_ERR_IO;
    }

    int rc = JY_OK;
    {
        auto* out_stream = new OutFileStream(out_file);
        UpdateCallback callback(prepared, pwd, on_progress, on_item_result, user);
        hr = out_arc->UpdateItems(out_stream, item_count, &callback);
        out_stream->Release();  // 关闭临时输出文件句柄

        if (hr == S_OK && !callback.canceled()) {
            callback.ReportAllOk();
            if (callback.problem_count() > 0) rc = JY_PARTIAL;
        } else if (callback.canceled() || hr == E_ABORT) {
            rc = JY_CANCELLED;
        } else {
            SetError(error, error_cap, (L"压缩失败：" + HrText(hr)).c_str());
            rc = JY_ERR_OPERATION;
        }
    }
    out_arc->Release();

    if (rc != JY_OK && rc != JY_PARTIAL) {
        // 真失败/取消：不留下半成品临时文件；已有同名压缩包保持原样
        DeleteFileW(LongPath(temp_path).c_str());
        return rc;
    }
    if (!MoveFileExW(LongPath(temp_path).c_str(), LongPath(out_path).c_str(),
                     MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
        DWORD e = GetLastError();
        DeleteFileW(LongPath(temp_path).c_str());
        SetError(error, error_cap, (L"无法写入压缩包：" + SysErrorText(e)).c_str());
        return JY_ERR_IO;
    }
    // JY_OK / JY_PARTIAL 都保留已落盘的压缩包：
    // 部分条目失败时上层需要这个包（可用的部分内容），也要靠它的存在做出「不删源」的判断。
    return rc;
}

// ============================================================================
// 导出函数（C ABI）
// ============================================================================

extern "C" JY_API int JY_CALL jy_abi_version(void) {
    return JY_ABI_VERSION;
}

extern "C" JY_API int JY_CALL jy_init(const wchar_t* seven_zip_dll_path,
                                      wchar_t* error,
                                      int error_capacity) {
    try {
        ClearError(error, error_capacity);
        if (!seven_zip_dll_path || !seven_zip_dll_path[0]) {
            SetError(error, error_capacity, L"7z.dll 路径为空");
            return JY_ERR_INVALID_ARG;
        }
        std::lock_guard<std::mutex> lock(g_init_mutex);
        if (g_initialized) return JY_OK;
        std::wstring err;
        int rc = InitEngine(seven_zip_dll_path, err);
        if (rc != JY_OK) {
            SetError(error, error_capacity, err.c_str());
            return rc;
        }
        return JY_OK;
    } catch (const std::exception&) {
        SetError(error, error_capacity, L"初始化时发生内部错误");
        return JY_ERR_INTERNAL;
    } catch (...) {
        SetError(error, error_capacity, L"初始化时发生未知内部错误");
        return JY_ERR_INTERNAL;
    }
}

extern "C" JY_API int JY_CALL jy_list(const wchar_t* archive_path,
                                      const wchar_t* password,
                                      JYArchiveInfo* info_out,
                                      JYEntryFn on_entry,
                                      void* user,
                                      wchar_t* error,
                                      int error_capacity) {
    try {
        return ListArchive(archive_path, password, info_out, on_entry, user, error, error_capacity);
    } catch (const std::exception&) {
        SetError(error, error_capacity, L"读取压缩包时发生内部错误");
        return JY_ERR_INTERNAL;
    } catch (...) {
        SetError(error, error_capacity, L"读取压缩包时发生未知内部错误");
        return JY_ERR_INTERNAL;
    }
}

extern "C" JY_API int JY_CALL jy_extract2(const wchar_t* archive_path,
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
                                          int error_capacity) {
    try {
        return RunExtract(false, archive_path, indices, count, out_dir, password,
                          overwrite_mode, keep_directory_structure, safe_write != 0,
                          on_progress, on_item_result, nullptr, user, error, error_capacity);
    } catch (const std::exception&) {
        SetError(error, error_capacity, L"解压时发生内部错误");
        return JY_ERR_INTERNAL;
    } catch (...) {
        SetError(error, error_capacity, L"解压时发生未知内部错误");
        return JY_ERR_INTERNAL;
    }
}

extern "C" JY_API int JY_CALL jy_extract3(const wchar_t* archive_path,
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
                                          int error_capacity) {
    try {
        return RunExtract(false, archive_path, indices, count, out_dir, password,
                          overwrite_mode, keep_directory_structure, safe_write != 0,
                          on_progress, on_item_result, on_conflict, user, error, error_capacity);
    } catch (const std::exception&) {
        SetError(error, error_capacity, L"解压时发生内部错误");
        return JY_ERR_INTERNAL;
    } catch (...) {
        SetError(error, error_capacity, L"解压时发生未知内部错误");
        return JY_ERR_INTERNAL;
    }
}

extern "C" JY_API int JY_CALL jy_extract(const wchar_t* archive_path,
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
                                         int error_capacity) {
    return jy_extract2(archive_path, indices, count, out_dir, password, overwrite_mode,
                       keep_directory_structure, 0, on_progress, on_item_result, user, error,
                       error_capacity);
}

extern "C" JY_API int JY_CALL jy_test(const wchar_t* archive_path,
                                      const unsigned int* indices,
                                      unsigned int count,
                                      const wchar_t* password,
                                      JYProgressFn on_progress,
                                      JYItemResultFn on_item_result,
                                      void* user,
                                      wchar_t* error,
                                      int error_capacity) {
    try {
        return RunExtract(true, archive_path, indices, count, nullptr, password,
                          JY_OVERWRITE_OVERWRITE, 1, false, on_progress, on_item_result, nullptr,
                          user, error, error_capacity);
    } catch (const std::exception&) {
        SetError(error, error_capacity, L"测试压缩包时发生内部错误");
        return JY_ERR_INTERNAL;
    } catch (...) {
        SetError(error, error_capacity, L"测试压缩包时发生未知内部错误");
        return JY_ERR_INTERNAL;
    }
}

extern "C" JY_API int JY_CALL jy_create(const wchar_t* out_path,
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
                                        int error_capacity) {
    try {
        return CreateArchive(out_path, format, level, password, encrypt_names, items, item_count,
                             on_progress, on_item_result, user, error, error_capacity);
    } catch (const std::exception&) {
        SetError(error, error_capacity, L"压缩时发生内部错误");
        return JY_ERR_INTERNAL;
    } catch (...) {
        SetError(error, error_capacity, L"压缩时发生未知内部错误");
        return JY_ERR_INTERNAL;
    }
}