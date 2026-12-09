#include <windows.h>
#include <shlobj.h>
#include <shlwapi.h>

#include <new>
#include <string>
#include <string_view>
#include <thread>
#include <utility>
#include <vector>

#include <winrt/base.h>
#include <winrt/Windows.ApplicationModel.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Management.Deployment.h>

#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "windowsapp.lib")

namespace
{
    constexpr wchar_t ExtractMenuText[] = L"Lhamielで展開";
    constexpr wchar_t CompressMenuText[] = L"Lhamielで圧縮";
    // 展開・圧縮を束ねる親コマンドの見出し。Shell が同じパッケージの複数 verb を自動でまとめると、
    // 見出しのアイコンをパッケージのロゴから解決しようとして白紙になることがあるため、
    // 親コマンドを自前で持ち、見出しのアイコンも GetIcon で返す。
    constexpr wchar_t GroupMenuText[] = L"Lhamiel";
    constexpr wchar_t ApplicationFileName[] = L"Lhamiel.exe";
    constexpr wchar_t ContextMenuStateKey[] = L"Software\\Classes\\Lhamiel.ContextMenu";
    constexpr wchar_t ExtractEnabledValueName[] = L"ExtractEnabled";
    constexpr wchar_t CompressEnabledValueName[] = L"CompressEnabled";
    constexpr CLSID ExtractCommandClsid =
    { 0xabb8423c, 0xa40b, 0x4259, { 0x9f, 0x8a, 0x6c, 0x62, 0x43, 0x5c, 0x29, 0xca } };
    constexpr CLSID CompressCommandClsid =
    { 0xe1856df5, 0x177c, 0x4a12, { 0xa9, 0xb5, 0xf3, 0xd1, 0xc6, 0x3c, 0x9d, 0x1b } };
    constexpr CLSID GroupCommandClsid =
    { 0x634f73ec, 0x3a0c, 0x4652, { 0x95, 0x7d, 0x65, 0x71, 0x05, 0xc8, 0xb8, 0x64 } };

    enum class OperationMode
    {
        Extract,
        Compress,
    };

    HMODULE moduleHandle = nullptr;
    long moduleReferenceCount = 0;

    void AddModuleReference() noexcept
    {
        InterlockedIncrement(&moduleReferenceCount);
    }

    void ReleaseModuleReference() noexcept
    {
        InterlockedDecrement(&moduleReferenceCount);
    }

    HRESULT GetApplicationPath(std::wstring& applicationPath)
    {
        std::wstring modulePath(32768, L'\0');
        const DWORD length = GetModuleFileNameW(moduleHandle, modulePath.data(), static_cast<DWORD>(modulePath.size()));
        if (length == 0)
            return HRESULT_FROM_WIN32(GetLastError());
        if (length >= modulePath.size())
            return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);

        modulePath.resize(length);
        const auto separator = modulePath.find_last_of(L"\\/");
        if (separator == std::wstring::npos)
            return E_UNEXPECTED;

        applicationPath.assign(modulePath, 0, separator + 1);
        applicationPath.append(ApplicationFileName);
        return S_OK;
    }

    std::wstring QuoteCommandLineArgument(std::wstring_view argument)
    {
        std::wstring quoted;
        quoted.reserve(argument.size() + 2);
        quoted.push_back(L'"');

        size_t backslashCount = 0;
        for (const wchar_t character : argument)
        {
            if (character == L'\\')
            {
                ++backslashCount;
                continue;
            }

            if (character == L'"')
            {
                quoted.append(backslashCount * 2 + 1, L'\\');
                quoted.push_back(L'"');
            }
            else
            {
                quoted.append(backslashCount, L'\\');
                quoted.push_back(character);
            }
            backslashCount = 0;
        }

        quoted.append(backslashCount * 2, L'\\');
        quoted.push_back(L'"');
        return quoted;
    }

    bool IsOperationEnabled(OperationMode mode) noexcept
    {
        DWORD enabled = 0;
        DWORD size = sizeof(enabled);
        const wchar_t* valueName = mode == OperationMode::Extract
            ? ExtractEnabledValueName
            : CompressEnabledValueName;
        return RegGetValueW(
            HKEY_CURRENT_USER,
            ContextMenuStateKey,
            valueName,
            RRF_RT_REG_DWORD,
            nullptr,
            &enabled,
            &size) == ERROR_SUCCESS
            && enabled != 0;
    }

    // 実行ファイルの先頭アイコン（"<exe>,0"）を返す。子コマンドと親コマンドで同じ解決経路を使う。
    HRESULT DuplicateApplicationIcon(LPWSTR* icon)
    {
        if (icon == nullptr)
            return E_POINTER;

        *icon = nullptr;
        try
        {
            std::wstring applicationPath;
            const HRESULT result = GetApplicationPath(applicationPath);
            if (FAILED(result))
                return result;

            applicationPath.append(L",0");
            return SHStrDupW(applicationPath.c_str(), icon);
        }
        catch (const std::bad_alloc&)
        {
            return E_OUTOFMEMORY;
        }
        catch (...)
        {
            return E_FAIL;
        }
    }

    // 選択にフォルダーが含まれるか。ZIP などの圧縮フォルダーは SFGAO_STREAM を持つため実フォルダーとして数えない。
    bool ContainsDirectory(IShellItemArray* selectedItems, DWORD itemCount) noexcept
    {
        // まず選択全体で一度だけ確かめ、フォルダー属性がどれにも無ければ 1 件ずつの確認を省く。
        SFGAOF combined = 0;
        const HRESULT combinedResult = selectedItems->GetAttributes(SIATTRIBFLAGS_OR, SFGAO_FOLDER, &combined);
        if (SUCCEEDED(combinedResult) && (combined & SFGAO_FOLDER) == 0)
            return false;

        for (DWORD index = 0; index < itemCount; ++index)
        {
            IShellItem* item = nullptr;
            if (FAILED(selectedItems->GetItemAt(index, &item)) || item == nullptr)
                continue;

            SFGAOF attributes = 0;
            const HRESULT result = item->GetAttributes(SFGAO_FOLDER | SFGAO_STREAM, &attributes);
            item->Release();
            if (SUCCEEDED(result) && (attributes & SFGAO_FOLDER) != 0 && (attributes & SFGAO_STREAM) == 0)
                return true;
        }
        return false;
    }

    // 展開はファイルだけ、圧縮はファイルとフォルダーを対象にする。
    EXPCMDSTATE GetOperationState(OperationMode mode, IShellItemArray* selectedItems) noexcept
    {
        DWORD itemCount = 0;
        if (!IsOperationEnabled(mode)
            || selectedItems == nullptr
            || FAILED(selectedItems->GetCount(&itemCount))
            || itemCount == 0)
            return ECS_HIDDEN;

        if (mode == OperationMode::Extract && ContainsDirectory(selectedItems, itemCount))
            return ECS_HIDDEN;
        return ECS_ENABLED;
    }

    // 起動失敗時は送信側が削除し、成功時は受信側が DeleteOnClose で回収する。
    struct SelectionFile
    {
        std::wstring path;
        bool transferred = false;
        ~SelectionFile()
        {
            if (!transferred && !path.empty())
                DeleteFileW(path.c_str());
        }
    };

    HRESULT BuildLaunchCommand(
        const std::wstring& applicationPath, OperationMode mode,
        const std::vector<std::wstring>& paths, std::wstring& commandLine, SelectionFile& selection)
    {
        const std::wstring prefix = QuoteCommandLineArgument(applicationPath)
            + (mode == OperationMode::Extract ? L" --extract" : L" --compress");
        commandLine = prefix;
        bool needsList = false;
        for (const auto& path : paths)
        {
            const auto quoted = QuoteCommandLineArgument(path);
            if (commandLine.size() + quoted.size() + 2 > 32767)
            {
                needsList = true;
                break;
            }
            commandLine.append(L" ").append(quoted);
        }
        if (!needsList)
            return S_OK;

        size_t bytes = 0;
        for (const auto& path : paths)
        {
            bytes += (path.size() + 1) * sizeof(wchar_t);
            if (bytes > 32 * 1024 * 1024)
                return HRESULT_FROM_WIN32(ERROR_BUFFER_OVERFLOW);
        }
        GUID id;
        HRESULT result = CoCreateGuid(&id);
        if (FAILED(result))
            return result;
        wchar_t guidText[39]{};
        StringFromGUID2(id, guidText, ARRAYSIZE(guidText));
        std::wstring token;
        for (const wchar_t ch : guidText)
            if (ch != L'{' && ch != L'}' && ch != L'-' && ch != L'\0')
                token.push_back(ch);

        std::wstring tempPath(32768, L'\0');
        const DWORD length = GetTempPathW(static_cast<DWORD>(tempPath.size()), tempPath.data());
        if (length == 0 || length >= tempPath.size())
            return HRESULT_FROM_WIN32(ERROR_BAD_PATHNAME);
        tempPath.resize(length);
        tempPath.append(L"Lhamiel-selection-").append(token).append(L".bin");
        winrt::file_handle file(CreateFileW(tempPath.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW,
            FILE_ATTRIBUTE_TEMPORARY, nullptr));
        if (!file)
            return HRESULT_FROM_WIN32(GetLastError());
        selection.path = std::move(tempPath);
        for (const auto& path : paths)
        {
            const auto count = static_cast<DWORD>((path.size() + 1) * sizeof(wchar_t));
            DWORD written = 0;
            if (!WriteFile(file.get(), path.c_str(), count, &written, nullptr))
                return HRESULT_FROM_WIN32(GetLastError());
            if (written != count)
                return HRESULT_FROM_WIN32(ERROR_WRITE_FAULT);
        }
        commandLine = prefix + L" --shell-selection " + token;
        return commandLine.size() + 1 <= 32767 ? S_OK : HRESULT_FROM_WIN32(ERROR_BUFFER_OVERFLOW);
    }

    HRESULT LaunchLhamiel(IShellItemArray* selectedItems, OperationMode mode)
    {
        if (selectedItems == nullptr)
            return E_INVALIDARG;

        DWORD itemCount = 0;
        HRESULT result = selectedItems->GetCount(&itemCount);
        if (FAILED(result) || itemCount == 0)
            return FAILED(result) ? result : E_INVALIDARG;

        std::wstring applicationPath;
        result = GetApplicationPath(applicationPath);
        if (FAILED(result))
            return result;

        std::vector<std::wstring> paths;
        for (DWORD index = 0; index < itemCount; ++index)
        {
            IShellItem* item = nullptr;
            result = selectedItems->GetItemAt(index, &item);
            if (FAILED(result))
                return result;

            PWSTR itemPath = nullptr;
            result = item->GetDisplayName(SIGDN_FILESYSPATH, &itemPath);
            item->Release();
            if (FAILED(result) || itemPath == nullptr)
            {
                CoTaskMemFree(itemPath);
                return FAILED(result) ? result : E_UNEXPECTED;
            }

            const std::wstring path(itemPath);
            CoTaskMemFree(itemPath);
            paths.push_back(path);
        }

        SelectionFile selection;
        std::wstring commandLine;
        result = BuildLaunchCommand(applicationPath, mode, paths, commandLine, selection);
        if (FAILED(result))
            return result;
        std::vector<wchar_t> mutableCommandLine(commandLine.begin(), commandLine.end());
        mutableCommandLine.push_back(L'\0');

        std::wstring workingDirectory = applicationPath;
        const auto separator = workingDirectory.find_last_of(L"\\/");
        workingDirectory.resize(separator);

        STARTUPINFOW startupInfo{ sizeof(startupInfo) };
        PROCESS_INFORMATION processInformation{};
        if (!CreateProcessW(
            applicationPath.c_str(),
            mutableCommandLine.data(),
            nullptr,
            nullptr,
            FALSE,
            CREATE_UNICODE_ENVIRONMENT,
            nullptr,
            workingDirectory.c_str(),
            &startupInfo,
            &processInformation))
        {
            return HRESULT_FROM_WIN32(GetLastError());
        }

        CloseHandle(processInformation.hThread);
        CloseHandle(processInformation.hProcess);
        selection.transferred = true;
        return S_OK;
    }

    class ExplorerCommand final : public IExplorerCommand, public IExecuteCommand, public IObjectWithSelection
    {
    public:
        explicit ExplorerCommand(OperationMode mode) noexcept : mode_(mode)
        {
            AddModuleReference();
        }

        IFACEMETHODIMP QueryInterface(REFIID interfaceId, void** object) override
        {
            if (object == nullptr)
                return E_POINTER;

            *object = nullptr;
            if (IsEqualIID(interfaceId, IID_IUnknown) || IsEqualIID(interfaceId, __uuidof(IExplorerCommand)))
                *object = static_cast<IExplorerCommand*>(this);
            else if (IsEqualIID(interfaceId, __uuidof(IExecuteCommand)))
                *object = static_cast<IExecuteCommand*>(this);
            else if (IsEqualIID(interfaceId, __uuidof(IObjectWithSelection)))
                *object = static_cast<IObjectWithSelection*>(this);
            else
                return E_NOINTERFACE;

            AddRef();
            return S_OK;
        }

        IFACEMETHODIMP_(ULONG) AddRef() override
        {
            return InterlockedIncrement(&referenceCount_);
        }

        IFACEMETHODIMP_(ULONG) Release() override
        {
            const long referenceCount = InterlockedDecrement(&referenceCount_);
            if (referenceCount == 0)
                delete this;
            return referenceCount;
        }

        IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* title) override
        {
            if (title == nullptr)
                return E_POINTER;
            return SHStrDupW(mode_ == OperationMode::Extract ? ExtractMenuText : CompressMenuText, title);
        }

        IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* icon) override
        {
            return DuplicateApplicationIcon(icon);
        }

        IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* toolTip) override
        {
            if (toolTip != nullptr)
                *toolTip = nullptr;
            return E_NOTIMPL;
        }

        IFACEMETHODIMP GetCanonicalName(GUID* commandName) override
        {
            if (commandName == nullptr)
                return E_POINTER;
            *commandName = mode_ == OperationMode::Extract ? ExtractCommandClsid : CompressCommandClsid;
            return S_OK;
        }

        IFACEMETHODIMP GetState(IShellItemArray* selectedItems, BOOL, EXPCMDSTATE* state) override
        {
            if (state == nullptr)
                return E_POINTER;

            *state = GetOperationState(mode_, selectedItems);
            return S_OK;
        }

        IFACEMETHODIMP Invoke(IShellItemArray* selectedItems, IBindCtx*) override
        {
            try
            {
                return LaunchLhamiel(selectedItems, mode_);
            }
            catch (const std::bad_alloc&)
            {
                return E_OUTOFMEMORY;
            }
            catch (...)
            {
                return E_FAIL;
            }
        }

        // 従来メニューでも Shell が渡す選択集合を一度の起動で処理する。
        IFACEMETHODIMP SetSelection(IShellItemArray* selectedItems) override
        {
            winrt::com_ptr<IShellItemArray> selection;
            selection.copy_from(selectedItems);
            selectedItems_ = std::move(selection);
            return S_OK;
        }

        IFACEMETHODIMP GetSelection(REFIID interfaceId, void** selection) override
        {
            if (selection == nullptr)
                return E_POINTER;
            *selection = nullptr;
            return selectedItems_ ? selectedItems_->QueryInterface(interfaceId, selection) : E_FAIL;
        }

        IFACEMETHODIMP SetKeyState(DWORD) override { return S_OK; }
        IFACEMETHODIMP SetParameters(LPCWSTR) override { return S_OK; }
        IFACEMETHODIMP SetPosition(POINT) override { return S_OK; }
        IFACEMETHODIMP SetShowWindow(int) override { return S_OK; }
        IFACEMETHODIMP SetNoShowUI(BOOL) override { return S_OK; }
        IFACEMETHODIMP SetDirectory(LPCWSTR) override { return S_OK; }

        IFACEMETHODIMP Execute() override
        {
            return Invoke(selectedItems_.get(), nullptr);
        }

        IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override
        {
            if (flags == nullptr)
                return E_POINTER;
            *flags = ECF_DEFAULT;
            return S_OK;
        }

        IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** commands) override
        {
            if (commands != nullptr)
                *commands = nullptr;
            return E_NOTIMPL;
        }

    private:
        ~ExplorerCommand()
        {
            ReleaseModuleReference();
        }

        long referenceCount_ = 1;
        OperationMode mode_;
        winrt::com_ptr<IShellItemArray> selectedItems_;
    };

    constexpr OperationMode GroupedOperations[] = { OperationMode::Extract, OperationMode::Compress };

    // 親コマンドの子（展開・圧縮）を順に返す。
    class SubCommandEnumerator final : public IEnumExplorerCommand
    {
    public:
        explicit SubCommandEnumerator(size_t position = 0) noexcept : position_(position)
        {
            AddModuleReference();
        }

        IFACEMETHODIMP QueryInterface(REFIID interfaceId, void** object) override
        {
            if (object == nullptr)
                return E_POINTER;

            *object = nullptr;
            if (IsEqualIID(interfaceId, IID_IUnknown) || IsEqualIID(interfaceId, __uuidof(IEnumExplorerCommand)))
                *object = static_cast<IEnumExplorerCommand*>(this);
            else
                return E_NOINTERFACE;

            AddRef();
            return S_OK;
        }

        IFACEMETHODIMP_(ULONG) AddRef() override
        {
            return InterlockedIncrement(&referenceCount_);
        }

        IFACEMETHODIMP_(ULONG) Release() override
        {
            const long referenceCount = InterlockedDecrement(&referenceCount_);
            if (referenceCount == 0)
                delete this;
            return referenceCount;
        }

        IFACEMETHODIMP Next(ULONG count, IExplorerCommand** commands, ULONG* fetched) override
        {
            if (fetched != nullptr)
                *fetched = 0;
            if (count != 0 && commands == nullptr)
                return E_POINTER;

            ULONG produced = 0;
            while (produced < count && position_ < ARRAYSIZE(GroupedOperations))
            {
                auto* command = new (std::nothrow) ExplorerCommand(GroupedOperations[position_]);
                if (command == nullptr)
                {
                    for (ULONG index = 0; index < produced; ++index)
                    {
                        commands[index]->Release();
                        commands[index] = nullptr;
                    }
                    position_ -= produced;
                    return E_OUTOFMEMORY;
                }
                commands[produced++] = command;
                ++position_;
            }

            if (fetched != nullptr)
                *fetched = produced;
            return produced == count ? S_OK : S_FALSE;
        }

        IFACEMETHODIMP Skip(ULONG count) override
        {
            const size_t remaining = ARRAYSIZE(GroupedOperations) - position_;
            if (count > remaining)
            {
                position_ = ARRAYSIZE(GroupedOperations);
                return S_FALSE;
            }
            position_ += count;
            return S_OK;
        }

        IFACEMETHODIMP Reset() override
        {
            position_ = 0;
            return S_OK;
        }

        IFACEMETHODIMP Clone(IEnumExplorerCommand** enumerator) override
        {
            if (enumerator == nullptr)
                return E_POINTER;

            *enumerator = new (std::nothrow) SubCommandEnumerator(position_);
            return *enumerator != nullptr ? S_OK : E_OUTOFMEMORY;
        }

    private:
        ~SubCommandEnumerator()
        {
            ReleaseModuleReference();
        }

        long referenceCount_ = 1;
        size_t position_;
    };

    // Explorer のメニューに出る「Lhamiel」見出し。展開と圧縮をサブメニューにまとめる。
    class ExplorerCommandGroup final : public IExplorerCommand
    {
    public:
        ExplorerCommandGroup() noexcept
        {
            AddModuleReference();
        }

        IFACEMETHODIMP QueryInterface(REFIID interfaceId, void** object) override
        {
            if (object == nullptr)
                return E_POINTER;

            *object = nullptr;
            if (IsEqualIID(interfaceId, IID_IUnknown) || IsEqualIID(interfaceId, __uuidof(IExplorerCommand)))
                *object = static_cast<IExplorerCommand*>(this);
            else
                return E_NOINTERFACE;

            AddRef();
            return S_OK;
        }

        IFACEMETHODIMP_(ULONG) AddRef() override
        {
            return InterlockedIncrement(&referenceCount_);
        }

        IFACEMETHODIMP_(ULONG) Release() override
        {
            const long referenceCount = InterlockedDecrement(&referenceCount_);
            if (referenceCount == 0)
                delete this;
            return referenceCount;
        }

        IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* title) override
        {
            if (title == nullptr)
                return E_POINTER;
            return SHStrDupW(GroupMenuText, title);
        }

        IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* icon) override
        {
            return DuplicateApplicationIcon(icon);
        }

        IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* toolTip) override
        {
            if (toolTip != nullptr)
                *toolTip = nullptr;
            return E_NOTIMPL;
        }

        IFACEMETHODIMP GetCanonicalName(GUID* commandName) override
        {
            if (commandName == nullptr)
                return E_POINTER;
            *commandName = GroupCommandClsid;
            return S_OK;
        }

        // 子が一つでも表示対象なら見出しを出す。
        IFACEMETHODIMP GetState(IShellItemArray* selectedItems, BOOL, EXPCMDSTATE* state) override
        {
            if (state == nullptr)
                return E_POINTER;

            *state = ECS_HIDDEN;
            for (const auto mode : GroupedOperations)
            {
                if (GetOperationState(mode, selectedItems) == ECS_ENABLED)
                {
                    *state = ECS_ENABLED;
                    break;
                }
            }
            return S_OK;
        }

        // 見出し自体は実行できない。実行は子コマンドが担う。
        IFACEMETHODIMP Invoke(IShellItemArray*, IBindCtx*) override
        {
            return E_NOTIMPL;
        }

        IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override
        {
            if (flags == nullptr)
                return E_POINTER;
            *flags = ECF_HASSUBCOMMANDS;
            return S_OK;
        }

        IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** commands) override
        {
            if (commands == nullptr)
                return E_POINTER;

            *commands = new (std::nothrow) SubCommandEnumerator();
            return *commands != nullptr ? S_OK : E_OUTOFMEMORY;
        }

    private:
        ~ExplorerCommandGroup()
        {
            ReleaseModuleReference();
        }

        long referenceCount_ = 1;
    };

    // 子コマンドと見出しのどちらを生成するか。
    enum class CommandKind
    {
        Extract,
        Compress,
        Group,
    };

    class ClassFactory final : public IClassFactory
    {
    public:
        explicit ClassFactory(CommandKind kind) noexcept : kind_(kind)
        {
            AddModuleReference();
        }

        IFACEMETHODIMP QueryInterface(REFIID interfaceId, void** object) override
        {
            if (object == nullptr)
                return E_POINTER;

            *object = nullptr;
            if (IsEqualIID(interfaceId, IID_IUnknown) || IsEqualIID(interfaceId, IID_IClassFactory))
                *object = static_cast<IClassFactory*>(this);
            else
                return E_NOINTERFACE;

            AddRef();
            return S_OK;
        }

        IFACEMETHODIMP_(ULONG) AddRef() override
        {
            return InterlockedIncrement(&referenceCount_);
        }

        IFACEMETHODIMP_(ULONG) Release() override
        {
            const long referenceCount = InterlockedDecrement(&referenceCount_);
            if (referenceCount == 0)
                delete this;
            return referenceCount;
        }

        IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID interfaceId, void** object) override
        {
            if (outer != nullptr)
                return CLASS_E_NOAGGREGATION;
            if (object == nullptr)
                return E_POINTER;

            *object = nullptr;
            IUnknown* command = nullptr;
            if (kind_ == CommandKind::Group)
                command = static_cast<IExplorerCommand*>(new (std::nothrow) ExplorerCommandGroup());
            else
                command = static_cast<IExplorerCommand*>(new (std::nothrow) ExplorerCommand(
                    kind_ == CommandKind::Extract ? OperationMode::Extract : OperationMode::Compress));
            if (command == nullptr)
                return E_OUTOFMEMORY;

            const HRESULT result = command->QueryInterface(interfaceId, object);
            command->Release();
            return result;
        }

        IFACEMETHODIMP LockServer(BOOL lock) override
        {
            lock ? AddModuleReference() : ReleaseModuleReference();
            return S_OK;
        }

    private:
        ~ClassFactory()
        {
            ReleaseModuleReference();
        }

        long referenceCount_ = 1;
        CommandKind kind_;
    };

    template<typename Operation>
    HRESULT RunPackageOperationOnMta(Operation&& operation)
    {
        HRESULT result = E_FAIL;
        try
        {
            std::thread worker([&result, operation = std::forward<Operation>(operation)]() mutable
            {
                bool apartmentInitialized = false;
                try
                {
                    winrt::init_apartment(winrt::apartment_type::multi_threaded);
                    apartmentInitialized = true;
                    result = operation();
                }
                catch (const winrt::hresult_error& error)
                {
                    result = error.code();
                }
                catch (...)
                {
                    result = E_FAIL;
                }

                if (apartmentInitialized)
                    winrt::uninit_apartment();
            });
            worker.join();
        }
        catch (const std::bad_alloc&)
        {
            result = E_OUTOFMEMORY;
        }
        catch (...)
        {
            result = E_FAIL;
        }
        return result;
    }

    HRESULT GetDeploymentResult(const winrt::Windows::Management::Deployment::DeploymentResult& deploymentResult)
    {
        const HRESULT extendedError = deploymentResult.ExtendedErrorCode();
        return FAILED(extendedError) ? extendedError : S_OK;
    }
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, void*)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        // 静的 CRT（/MT）の DLL では、CRT がスレッド終了時の後始末を DLL_THREAD_DETACH で行うため
        // DisableThreadLibraryCalls を呼ばない（Microsoft Learn の Remarks）。
        moduleHandle = instance;
    }
    return TRUE;
}

__control_entrypoint(DllExport)
STDAPI DllCanUnloadNow(void)
{
    return moduleReferenceCount == 0 ? S_OK : S_FALSE;
}

_Check_return_
STDAPI DllGetClassObject(
    _In_ REFCLSID classId,
    _In_ REFIID interfaceId,
    _Outptr_ LPVOID FAR* object)
{
    if (object == nullptr)
        return E_POINTER;
    *object = nullptr;
    CommandKind kind;
    if (IsEqualCLSID(classId, ExtractCommandClsid))
        kind = CommandKind::Extract;
    else if (IsEqualCLSID(classId, CompressCommandClsid))
        kind = CommandKind::Compress;
    else if (IsEqualCLSID(classId, GroupCommandClsid))
        kind = CommandKind::Group;
    else
        return CLASS_E_CLASSNOTAVAILABLE;

    auto* factory = new (std::nothrow) ClassFactory(kind);
    if (factory == nullptr)
        return E_OUTOFMEMORY;

    const HRESULT result = factory->QueryInterface(interfaceId, object);
    factory->Release();
    return result;
}

extern "C" __declspec(dllexport) HRESULT WINAPI LhamielIsSparsePackageCurrent(
    PCWSTR familyName, PCWSTR externalDirectory, UINT64 expectedVersion)
{
    if (familyName == nullptr || externalDirectory == nullptr)
        return E_INVALIDARG;
    try
    {
        const std::wstring family(familyName);
        const std::wstring directory(externalDirectory);
        return RunPackageOperationOnMta([family, directory, expectedVersion]() -> HRESULT
        {
            using namespace winrt::Windows::Management::Deployment;
            PackageManager manager;
            for (const auto& package : manager.FindPackagesForUserWithPackageTypes(L"", family, PackageTypes::Main))
            {
                const auto version = package.Id().Version();
                const UINT64 packed = (UINT64(version.Major) << 48) | (UINT64(version.Minor) << 32)
                    | (UINT64(version.Build) << 16) | version.Revision;
                if (packed == expectedVersion && package.Status().VerifyIsOK()
                    && CompareStringOrdinal(package.EffectiveExternalPath().c_str(), -1,
                        directory.c_str(), -1, TRUE) == CSTR_EQUAL)
                    return S_OK;
            }
            return S_FALSE;
        });
    }
    catch (...)
    {
        return E_FAIL;
    }
}

extern "C" __declspec(dllexport) HRESULT WINAPI LhamielCheckSelectionCommandActivation(PCWSTR classId)
{
    if (classId == nullptr || *classId == L'\0')
        return E_INVALIDARG;

    try
    {
        const std::wstring classIdCopy(classId);
        return RunPackageOperationOnMta([classIdCopy]() -> HRESULT
        {
            CLSID commandClassId{};
            HRESULT result = CLSIDFromString(classIdCopy.c_str(), &commandClassId);
            if (FAILED(result))
                return result;

            // 配置が保留されて旧サーバーが残っている間は、新しい verb を公開しない。
            winrt::com_ptr<IExecuteCommand> command;
            result = CoCreateInstance(commandClassId, nullptr, CLSCTX_LOCAL_SERVER,
                __uuidof(IExecuteCommand), command.put_void());
            if (FAILED(result))
                return result;

            winrt::com_ptr<IObjectWithSelection> selection;
            return command->QueryInterface(__uuidof(IObjectWithSelection), selection.put_void());
        });
    }
    catch (const std::bad_alloc&)
    {
        return E_OUTOFMEMORY;
    }
    catch (...)
    {
        return E_FAIL;
    }
}

extern "C" __declspec(dllexport) HRESULT WINAPI LhamielRegisterSparsePackage(
    PCWSTR packageUri,
    PCWSTR externalLocationUri)
{
    if (packageUri == nullptr || externalLocationUri == nullptr)
        return E_INVALIDARG;

    try
    {
        const std::wstring packageUriCopy(packageUri);
        const std::wstring externalLocationUriCopy(externalLocationUri);
        return RunPackageOperationOnMta([packageUriCopy, externalLocationUriCopy]
        {
            using namespace winrt::Windows::Foundation;
            using namespace winrt::Windows::Management::Deployment;

            PackageManager packageManager;
            AddPackageOptions options;
            options.ExternalLocationUri(Uri(externalLocationUriCopy));
            options.ForceUpdateFromAnyVersion(true);
            options.DeferRegistrationWhenPackagesAreInUse(true);
            return GetDeploymentResult(packageManager.AddPackageByUriAsync(Uri(packageUriCopy), options).get());
        });
    }
    catch (const std::bad_alloc&)
    {
        return E_OUTOFMEMORY;
    }
    catch (...)
    {
        return E_FAIL;
    }
}

extern "C" __declspec(dllexport) HRESULT WINAPI LhamielUnregisterSparsePackage(PCWSTR packageFamilyName)
{
    if (packageFamilyName == nullptr || *packageFamilyName == L'\0')
        return E_INVALIDARG;

    try
    {
        const std::wstring packageFamilyNameCopy(packageFamilyName);
        return RunPackageOperationOnMta([packageFamilyNameCopy]
        {
            using namespace winrt::Windows::Management::Deployment;

            PackageManager packageManager;
            for (const auto& package : packageManager.FindPackagesForUserWithPackageTypes(
                L"", packageFamilyNameCopy, PackageTypes::Main))
            {
                const HRESULT result = GetDeploymentResult(packageManager.RemovePackageAsync(
                    package.Id().FullName(),
                    RemovalOptions::DeferRemovalWhenPackagesAreInUse).get());
                if (FAILED(result))
                    return result;
            }
            return S_OK;
        });
    }
    catch (const std::bad_alloc&)
    {
        return E_OUTOFMEMORY;
    }
    catch (...)
    {
        return E_FAIL;
    }
}
