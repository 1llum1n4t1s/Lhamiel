// 製品と同じネイティブ実装を直接検証する。登録・プロセス起動は行わない。
#include "ShellExtension.cpp"
#include <iostream>
#include <stdexcept>

void Require(bool value, const char* message)
{
    if (!value)
        throw std::runtime_error(message);
}

int wmain()
{
    try
    {
        const std::wstring app = L"C:\\Program Files\\Lhamiel\\Lhamiel.exe";
        std::wstring command;
        {
            SelectionFile file;
            Require(SUCCEEDED(BuildLaunchCommand(app, OperationMode::Extract,
                { L"C:\\日本語 空白\\archive.exe" }, command, file)), "short command");
            Require(file.path.empty(), "short command must not use a file");
            Require(command == QuoteCommandLineArgument(app) + L" --extract \"C:\\日本語 空白\\archive.exe\"",
                "quoted short command");
        }
        std::vector<std::wstring> paths;
        {
            const auto prefix = QuoteCommandLineArgument(app) + L" --compress";
            SelectionFile exact;
            const std::wstring boundary(32766 - prefix.size() - 3, L'a');
            Require(SUCCEEDED(BuildLaunchCommand(app, OperationMode::Compress,
                { boundary }, command, exact)), "exact command limit");
            Require(command.size() == 32766 && exact.path.empty(), "exact limit stays direct");
        }
        std::wstring expected;
        for (int i = 0; i < 2000; ++i)
        {
            paths.push_back(L"C:\\日本語のフォルダー\\選択 " + std::to_wstring(i) + L".txt");
            expected.append(paths.back()).push_back(L'\0');
        }
        std::wstring generated;
        for (const auto mode : { OperationMode::Extract, OperationMode::Compress })
        {
            {
                SelectionFile file;
                Require(SUCCEEDED(BuildLaunchCommand(app, mode, paths, command, file)), "large selection");
                Require(!file.path.empty() && command.size() + 1 <= 32767, "bounded command");
                Require(command.find(L" --shell-selection ") != std::wstring::npos, "selection argument");
                generated = file.path;
                winrt::file_handle input(CreateFileW(file.path.c_str(), GENERIC_READ, FILE_SHARE_READ,
                    nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
                Require(bool(input), "open selection");
                std::wstring actual(expected.size(), L'\0');
                DWORD read = 0;
                const auto size = static_cast<DWORD>(actual.size() * sizeof(wchar_t));
                Require(ReadFile(input.get(), actual.data(), size, &read, nullptr) && read == size,
                    "read selection");
                Require(actual == expected, "complete ordered UTF-16 selection");
            }
            Require(GetFileAttributesW(generated.c_str()) == INVALID_FILE_ATTRIBUTES, "failure cleanup");
        }
        {
            // 親コマンド（見出し）: アイコンを自前で返し、展開・圧縮をサブコマンドとして列挙する。
            winrt::com_ptr<IClassFactory> factory;
            Require(SUCCEEDED(DllGetClassObject(GroupCommandClsid, IID_IClassFactory, factory.put_void())),
                "group class factory");
            winrt::com_ptr<IExplorerCommand> group;
            Require(SUCCEEDED(factory->CreateInstance(nullptr, __uuidof(IExplorerCommand), group.put_void())),
                "group instance");

            LPWSTR text = nullptr;
            Require(SUCCEEDED(group->GetTitle(nullptr, &text)) && std::wstring(text) == L"Lhamiel", "group title");
            CoTaskMemFree(text);
            text = nullptr;
            Require(SUCCEEDED(group->GetIcon(nullptr, &text)), "group icon");
            const std::wstring icon(text);
            CoTaskMemFree(text);
            Require(icon.size() > 14 && icon.ends_with(L"\\Lhamiel.exe,0"), "group icon points at the executable");
            GUID canonical{};
            Require(SUCCEEDED(group->GetCanonicalName(&canonical)) && IsEqualGUID(canonical, GroupCommandClsid),
                "group canonical name");
            EXPCMDFLAGS flags{};
            Require(SUCCEEDED(group->GetFlags(&flags)) && (flags & ECF_HASSUBCOMMANDS) != 0, "group has subcommands");
            Require(group->Invoke(nullptr, nullptr) == E_NOTIMPL, "group is not directly invocable");
            EXPCMDSTATE hidden = ECS_ENABLED;
            Require(SUCCEEDED(group->GetState(nullptr, FALSE, &hidden)) && hidden == ECS_HIDDEN,
                "group is hidden without a selection");

            winrt::com_ptr<IEnumExplorerCommand> children;
            Require(SUCCEEDED(group->EnumSubCommands(children.put())), "enumerate subcommands");
            IExplorerCommand* items[3]{};
            ULONG fetched = 0;
            Require(children->Next(3, items, &fetched) == S_FALSE && fetched == 2, "two subcommands");
            const std::wstring expectedTitles[] = { L"Lhamielで展開", L"Lhamielで圧縮" };
            const GUID expectedNames[] = { ExtractCommandClsid, CompressCommandClsid };
            for (ULONG index = 0; index < 2; ++index)
            {
                winrt::com_ptr<IExplorerCommand> child;
                child.attach(items[index]);
                Require(SUCCEEDED(child->GetTitle(nullptr, &text)) && std::wstring(text) == expectedTitles[index],
                    "subcommand title");
                CoTaskMemFree(text);
                Require(SUCCEEDED(child->GetCanonicalName(&canonical)) && IsEqualGUID(canonical, expectedNames[index]),
                    "subcommand canonical name");
            }
            Require(items[2] == nullptr, "no third subcommand");

            Require(SUCCEEDED(children->Reset()) && children->Skip(1) == S_OK, "skip first subcommand");
            winrt::com_ptr<IEnumExplorerCommand> clone;
            Require(SUCCEEDED(children->Clone(clone.put())), "clone enumerator");
            IExplorerCommand* rest = nullptr;
            Require(clone->Next(1, &rest, &fetched) == S_OK && fetched == 1, "clone keeps position");
            winrt::com_ptr<IExplorerCommand> restOwner;
            restOwner.attach(rest);
            Require(SUCCEEDED(restOwner->GetTitle(nullptr, &text)) && std::wstring(text) == expectedTitles[1],
                "clone continues with compress");
            CoTaskMemFree(text);
            Require(clone->Next(1, &rest, &fetched) == S_FALSE && fetched == 0, "clone is exhausted");
        }
        Require(DllCanUnloadNow() == S_OK, "all command objects are released");
        Require(LhamielIsSparsePackageCurrent(L"Nephilim.Lhamiel.ContextMenu_n9k69gpd3y5t4",
            L"C:\\not-lhamiel", 0) == S_FALSE, "wrong registration is not current");
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
        winrt::Windows::Management::Deployment::PackageManager manager;
        for (const auto& package : manager.FindPackagesForUserWithPackageTypes(
            L"", L"Nephilim.Lhamiel.ContextMenu_n9k69gpd3y5t4",
            winrt::Windows::Management::Deployment::PackageTypes::Main))
        {
            const auto version = package.Id().Version();
            const UINT64 packed = (UINT64(version.Major) << 48) | (UINT64(version.Minor) << 32)
                | (UINT64(version.Build) << 16) | version.Revision;
            const auto directory = package.EffectiveExternalPath();
            const auto result = LhamielIsSparsePackageCurrent(
                L"Nephilim.Lhamiel.ContextMenu_n9k69gpd3y5t4", directory.c_str(), packed);
            Require(result == (package.Status().VerifyIsOK() ? S_OK : S_FALSE), "installed package comparison");
            Require(LhamielIsSparsePackageCurrent(L"Nephilim.Lhamiel.ContextMenu_n9k69gpd3y5t4",
                L"C:\\not-lhamiel", packed) == S_FALSE, "external path mismatch");
            Require(LhamielIsSparsePackageCurrent(L"Nephilim.Lhamiel.ContextMenu_n9k69gpd3y5t4",
                directory.c_str(), 0) == S_FALSE, "version mismatch");
            std::cout << "PASS: installed package identity/path/version/status (read-only)\n";
        }
        std::cout << "PASS: short/large extract+compress, quoting, file format, cleanup, registration query\n";
        return 0;
    }
    catch (const std::exception& error)
    {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
