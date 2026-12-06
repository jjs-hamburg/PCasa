// SPDX-License-Identifier: GPL-3.0-only
// PCasa desktop share adapter. Compiled from source using the Windows SDK;
// Windows, not PCasa, enumerates registered storage-item share targets.
#include <windows.h>
#include <roapi.h>
#include <shobjidl_core.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.ApplicationModel.DataTransfer.h>
#include <winrt/Windows.Storage.h>
#include <memory>
#include <vector>

using namespace winrt;
using namespace winrt::Windows::ApplicationModel::DataTransfer;
using namespace winrt::Windows::Storage;

namespace
{
    struct Payload
    {
        std::vector<hstring> paths;
        hstring title;
        hstring failure;
    };

    // Accessed only from PCasa's owning WPF dispatcher thread.
    DataTransferManager manager{nullptr};
    event_token subscription{};
    event_token targetSubscription{};
    bool targetSubscribed=false;
    using TargetChosenCallback=void (WINAPI*)(wchar_t const*);
    bool apartmentInitialized=false;

    void Revoke() noexcept
    {
        if(manager)
        {
            try { manager.DataRequested(subscription); } catch(...) {}
            if(targetSubscribed)
            {
                try { manager.TargetApplicationChosen(targetSubscription); } catch(...) {}
                targetSubscribed=false;
            }
            manager=nullptr;
        }
    }

    // A standalone coroutine owns the payload and event args for the
    // complete asynchronous storage-file lookup, even if a later request
    // replaces the registration. Do not retain a coroutine lambda's this.
    fire_and_forget SupplyFiles(DataRequestedEventArgs args,std::shared_ptr<const Payload> payload)
    {
        DataRequest request{nullptr};
        DataRequestDeferral deferral{nullptr};
        try
        {
            request=args.Request();
            deferral=request.GetDeferral();
            auto package=request.Data();
            package.Properties().Title(payload->title);
            auto items=single_threaded_vector<IStorageItem>();
            for(auto const& path:payload->paths)
            {
                auto file=co_await StorageFile::GetFileFromPathAsync(path);
                items.Append(file.as<IStorageItem>());
            }
            package.SetStorageItems(items,true);
            package.RequestedOperation(DataPackageOperation::Copy);
        }
        catch(...)
        {
            try { if(request)request.FailWithDisplayText(payload->failure); } catch(...) {}
        }
        try { if(deferral)deferral.Complete(); } catch(...) {}
    }
}

extern "C" __declspec(dllexport) HRESULT WINAPI PcasaShowShare(HWND hwnd,
    wchar_t const* const* paths,int count,wchar_t const* title,wchar_t const* failure,
    TargetChosenCallback onTargetChosen) noexcept
{
    try
    {
        if(!IsWindow(hwnd)||!paths||count<=0||!title||!failure)return E_INVALIDARG;
        if(!apartmentInitialized)
        {
            check_hresult(RoInitialize(RO_INIT_SINGLETHREADED));
            apartmentInitialized=true;
        }
        auto payload=std::make_shared<Payload>();
        payload->title=title;
        payload->failure=failure;
        payload->paths.reserve(count);
        for(int i=0;i<count;i++)
        {
            if(!paths[i]||!*paths[i])return E_INVALIDARG;
            payload->paths.emplace_back(paths[i]);
        }
        auto interop=get_activation_factory<DataTransferManager,IDataTransferManagerInterop>();
        const GUID iid=winrt::guid_of<winrt::Windows::ApplicationModel::DataTransfer::IDataTransferManager>();
        DataTransferManager next{nullptr};
        check_hresult(interop->GetForWindow(hwnd,iid,put_abi(next)));
        Revoke();
        auto token=next.DataRequested([payload](DataTransferManager const&,DataRequestedEventArgs const& args)
        {
            SupplyFiles(args,payload);
        });
        manager=next;
        subscription=token;
        // The public share contract reports the chosen app name only.
        // Do not infer executable paths or claim a direct activation API.
        if(onTargetChosen)
        {
            targetSubscription=manager.TargetApplicationChosen(
                [onTargetChosen](DataTransferManager const&,TargetApplicationChosenEventArgs const& args)
                {
                    try
                    {
                        auto name=args.ApplicationName();
                        if(!name.empty())onTargetChosen(name.c_str());
                    }
                    catch(...) {}
                });
            targetSubscribed=true;
        }
        check_hresult(interop->ShowShareUIForWindow(hwnd));
        return S_OK;
    }
    catch(...)
    {
        auto error=to_hresult();
        Revoke();
        return error;
    }
}

extern "C" __declspec(dllexport) void WINAPI PcasaClearShare() noexcept
{
    Revoke();
    if(apartmentInitialized)
    {
        RoUninitialize();
        apartmentInitialized=false;
    }
}
