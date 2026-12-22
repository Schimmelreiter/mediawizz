// Shows the tags of a file in Explorer as System.Keywords. They come from the
// NTFS stream "xdg.tags" and from nowhere else: this runs inside Explorer and
// the search indexer, so it has to be quick and must not wait for anything.
// All other properties come from the handler that was there before.
// Read-only on purpose. Tags belong to the vocabulary, and a media file is
// never written to.
#include "Shell.h"

#include <propvarutil.h>
#include <shlobj.h>
#include <shlwapi.h>

#include <new>
#include <string>
#include <vector>

namespace {

constexpr DWORD kLongestStream = 8 * 1024;
const wchar_t* const kChained = L"SOFTWARE\\MediaWizz\\Explorer\\Chained";

std::wstring StreamPath(const std::wstring& file) {
    std::wstring path = file;
    if (path.size() >= MAX_PATH - 12 && path.compare(0, 4, L"\\\\?\\") != 0)
        path = path.compare(0, 2, L"\\\\") == 0 ? L"\\\\?\\UNC\\" + path.substr(2) : L"\\\\?\\" + path;
    return path + L":xdg.tags";
}

std::vector<std::wstring> ReadTags(const std::wstring& file) {
    std::vector<std::wstring> tags;
    const HANDLE stream = CreateFileW(StreamPath(file).c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                      nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_NO_RECALL, nullptr);
    if (stream == INVALID_HANDLE_VALUE) return tags;
    char raw[kLongestStream];  // on the stack: this runs for every file of a folder
    DWORD read = 0;
    const BOOL ok = ReadFile(stream, raw, kLongestStream, &read, nullptr);
    CloseHandle(stream);
    if (!ok || read == 0) return tags;
    const int length = MultiByteToWideChar(CP_UTF8, 0, raw, static_cast<int>(read), nullptr, 0);
    if (length <= 0) return tags;
    std::wstring text(length, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, raw, static_cast<int>(read), &text[0], length);

    size_t start = 0;
    while (start <= text.size()) {
        size_t end = text.find_first_of(L",;\r\n", start);
        if (end == std::wstring::npos) end = text.size();
        std::wstring tag = text.substr(start, end - start);
        const wchar_t* const blank = L" \t\xFEFF";
        const size_t first = tag.find_first_not_of(blank);
        if (first != std::wstring::npos) {
            tag = tag.substr(first, tag.find_last_not_of(blank) - first + 1);
            tags.push_back(tag.c_str());  // up to a stray zero, if there is one
        }
        start = end + 1;
    }
    return tags;
}

class Lock {
public:
    explicit Lock(CRITICAL_SECTION& section) : m_section(section) { EnterCriticalSection(&m_section); }
    ~Lock() { LeaveCriticalSection(&m_section); }
    Lock(const Lock&) = delete;
    Lock& operator=(const Lock&) = delete;

private:
    CRITICAL_SECTION& m_section;
};

class TagProperties final : public IPropertyStore, public IInitializeWithFile, public IInitializeWithItem {
public:
    TagProperties() {
        InterlockedIncrement(&g_references);
        InitializeCriticalSection(&m_section);
    }

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** object) override {
        if (!object) return E_POINTER;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IPropertyStore))
            *object = static_cast<IPropertyStore*>(this);
        else if (IsEqualIID(riid, IID_IInitializeWithFile))
            *object = static_cast<IInitializeWithFile*>(this);
        else if (IsEqualIID(riid, IID_IInitializeWithItem))
            *object = static_cast<IInitializeWithItem*>(this);
        else {
            *object = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&m_references); }
    IFACEMETHODIMP_(ULONG) Release() override {
        const LONG left = InterlockedDecrement(&m_references);
        if (!left) delete this;
        return left;
    }

    // IInitializeWithFile
    IFACEMETHODIMP Initialize(LPCWSTR path, DWORD mode) override {
        if (!path) return E_INVALIDARG;
        if (mode & (STGM_WRITE | STGM_READWRITE)) return STG_E_ACCESSDENIED;
        try {
            Lock lock(m_section);
            if (!m_path.empty()) return HRESULT_FROM_WIN32(ERROR_ALREADY_INITIALIZED);
            m_path = path;
            m_tags = ReadTags(m_path);
            return S_OK;
        } catch (const std::bad_alloc&) {
            return E_OUTOFMEMORY;
        }
    }

    // IInitializeWithItem
    IFACEMETHODIMP Initialize(IShellItem* item, DWORD mode) override {
        if (!item) return E_INVALIDARG;
        LPWSTR path = nullptr;
        HRESULT hr = item->GetDisplayName(SIGDN_FILESYSPATH, &path);
        if (FAILED(hr)) return hr;
        hr = Initialize(static_cast<LPCWSTR>(path), mode);
        CoTaskMemFree(path);
        return hr;
    }

    // IPropertyStore
    IFACEMETHODIMP GetCount(DWORD* count) override {
        if (!count) return E_POINTER;
        IPropertyStore* const other = Other();
        *count = m_otherCount + (m_otherHasTags ? 0 : 1);
        (void)other;
        return S_OK;
    }
    IFACEMETHODIMP GetAt(DWORD index, PROPERTYKEY* key) override {
        if (!key) return E_POINTER;
        IPropertyStore* const other = Other();
        const DWORD count = m_otherCount;
        if (index < count) return other->GetAt(index, key);
        if (index > count || m_otherHasTags) return E_INVALIDARG;
        *key = PKEY_Tags;
        return S_OK;
    }
    IFACEMETHODIMP GetValue(REFPROPERTYKEY key, PROPVARIANT* value) override {
        if (!value) return E_POINTER;
        PropVariantInit(value);
        if (SameKey(key, PKEY_Tags) && !m_tags.empty()) {
            try {
                std::vector<PCWSTR> tags;
                for (const auto& tag : m_tags) tags.push_back(tag.c_str());
                return InitPropVariantFromStringVector(tags.data(), static_cast<ULONG>(tags.size()), value);
            } catch (const std::bad_alloc&) {
                return E_OUTOFMEMORY;
            }
        }
        IPropertyStore* const other = Other();
        return other ? other->GetValue(key, value) : S_OK;
    }
    IFACEMETHODIMP SetValue(REFPROPERTYKEY, REFPROPVARIANT) override { return STG_E_ACCESSDENIED; }
    IFACEMETHODIMP Commit() override { return STG_E_ACCESSDENIED; }

private:
    ~TagProperties() {
        if (m_other) m_other->Release();
        DeleteCriticalSection(&m_section);
        InterlockedDecrement(&g_references);
    }

    static bool OtherHasTags(IPropertyStore* other, DWORD count) {
        for (DWORD i = 0; i < count; ++i) {
            PROPERTYKEY key;
            if (SUCCEEDED(other->GetAt(i, &key)) && SameKey(key, PKEY_Tags)) return true;
        }
        return false;
    }

    // The handler of the file type. It opens and parses the file, so it is only
    // made when something other than the tags is asked for.
    IPropertyStore* Other() {
        Lock lock(m_section);
        if (!m_asked) {
            m_asked = true;
            m_other = CreateOther();
            // Counted once: Explorer walks the list, and each question would cost a walk of its own.
            if (m_other && FAILED(m_other->GetCount(&m_otherCount))) m_otherCount = 0;
            m_otherHasTags = OtherHasTags(m_other, m_otherCount);
        }
        return m_other;
    }

    IPropertyStore* CreateOther() const {
        const wchar_t* const extension = PathFindExtensionW(m_path.c_str());
        wchar_t text[64] = {};
        DWORD size = sizeof(text);
        CLSID clsid;
        if (!*extension ||
            RegGetValueW(HKEY_LOCAL_MACHINE, kChained, extension, RRF_RT_REG_SZ, nullptr, text, &size) != ERROR_SUCCESS ||
            text[0] != L'{' || FAILED(CLSIDFromString(text, &clsid)) || IsEqualCLSID(clsid, CLSID_MediaWizzProperties))
            return nullptr;
        IPropertyStore* store = nullptr;
        if (FAILED(CoCreateInstance(clsid, nullptr, CLSCTX_INPROC_SERVER, IID_IPropertyStore, reinterpret_cast<void**>(&store))))
            return nullptr;

        HRESULT hr = E_NOINTERFACE;
        IInitializeWithStream* withStream = nullptr;
        IInitializeWithFile* withFile = nullptr;
        IInitializeWithItem* withItem = nullptr;
        if (SUCCEEDED(store->QueryInterface(IID_IInitializeWithStream, reinterpret_cast<void**>(&withStream)))) {
            IStream* stream = nullptr;
            hr = SHCreateStreamOnFileEx(m_path.c_str(), STGM_READ | STGM_SHARE_DENY_NONE, FILE_ATTRIBUTE_NORMAL, FALSE, nullptr, &stream);
            if (SUCCEEDED(hr)) {
                hr = withStream->Initialize(stream, STGM_READ);
                stream->Release();
            }
            withStream->Release();
        } else if (SUCCEEDED(store->QueryInterface(IID_IInitializeWithFile, reinterpret_cast<void**>(&withFile)))) {
            hr = withFile->Initialize(m_path.c_str(), STGM_READ);
            withFile->Release();
        } else if (SUCCEEDED(store->QueryInterface(IID_IInitializeWithItem, reinterpret_cast<void**>(&withItem)))) {
            IShellItem* item = nullptr;
            hr = SHCreateItemFromParsingName(m_path.c_str(), nullptr, IID_IShellItem, reinterpret_cast<void**>(&item));
            if (SUCCEEDED(hr)) {
                hr = withItem->Initialize(item, STGM_READ);
                item->Release();
            }
            withItem->Release();
        }
        if (SUCCEEDED(hr)) return store;
        store->Release();
        return nullptr;
    }

    LONG m_references = 1;
    CRITICAL_SECTION m_section;
    std::wstring m_path;
    std::vector<std::wstring> m_tags;
    bool m_asked = false;
    IPropertyStore* m_other = nullptr;
    DWORD m_otherCount = 0;
    bool m_otherHasTags = false;
};

}  // namespace

HRESULT CreatePropertyHandler(REFIID riid, void** object) {
    if (!object) return E_POINTER;
    *object = nullptr;
    auto* properties = new (std::nothrow) TagProperties();
    if (!properties) return E_OUTOFMEMORY;
    const HRESULT hr = properties->QueryInterface(riid, object);
    properties->Release();
    return hr;
}
