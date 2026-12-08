// Isolate Windows hardware encoder startup/first keyframe/shutdown using synthetic
// NV12 textures. No desktop capture, window, network, configuration or OS input.
// Mirrors mf.rs setup; does NOT measure DXGI duplication or the full host pipeline.
#include <windows.h>
#include <d3d11_4.h>
#include <dxgi1_5.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <strmif.h>
#include <codecapi.h>
#include <wrl/client.h>
#include <algorithm>
#include <chrono>
#include <iostream>
#include <string>
#include <thread>
#include <vector>
using Microsoft::WRL::ComPtr;
using Clock=std::chrono::steady_clock;
static void check(HRESULT h){if(FAILED(h))throw h;}
static double ms(Clock::time_point t){return std::chrono::duration<double,std::milli>(Clock::now()-t).count();}
static UINT64 pack(UINT32 a,UINT32 b){return (UINT64(a)<<32)|b;}
struct Encoder {
    ComPtr<IMFActivate> activate;
    ComPtr<IMFTransform> transform;
    ComPtr<IMFMediaEventGenerator> events;
    ComPtr<ICodecAPI> api;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IMFDXGIDeviceManager> manager;
    ComPtr<ID3D11Texture2D> texture;
    UINT32 needs=0,outputs=0; DWORD outputSize=0; bool provides=false,ltr=false;
    UINT32 width=1920,height=1080; LONGLONG sampleTime=0; std::wstring name;
    ~Encoder(){close();}
    void close(){
        if(transform){
            transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM,0);
            transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING,0);
            ComPtr<IMFShutdown> shutdown;if(SUCCEEDED(transform.As(&shutdown)))shutdown->Shutdown();
        }
        if(activate)activate->ShutdownObject();
        events.Reset();api.Reset();transform.Reset();activate.Reset();texture.Reset();manager.Reset();context.Reset();device.Reset();
    }
    void set(REFGUID id,ULONG value){if(api){VARIANT v;VariantInit(&v);v.vt=VT_UI4;v.ulVal=value;api->SetValue(&id,&v);}}
    bool setLtr(REFGUID id,ULONG value){if(!api)return false;VARIANT v;VariantInit(&v);v.vt=VT_UI4;v.ulVal=value;return SUCCEEDED(api->SetValue(&id,&v));}
    void gpu(){
        check(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT|D3D11_CREATE_DEVICE_VIDEO_SUPPORT,nullptr,0,D3D11_SDK_VERSION,&device,nullptr,&context));
        ComPtr<ID3D11Multithread> multithread;check(context.As(&multithread));multithread->SetMultithreadProtected(TRUE);
        UINT token=0;check(MFCreateDXGIDeviceManager(&token,&manager));check(manager->ResetDevice(device.Get(),token));
        D3D11_TEXTURE2D_DESC d{};d.Width=width;d.Height=height;d.MipLevels=d.ArraySize=1;d.Format=DXGI_FORMAT_NV12;d.SampleDesc.Count=1;d.Usage=D3D11_USAGE_DEFAULT;d.BindFlags=D3D11_BIND_RENDER_TARGET;
        check(device->CreateTexture2D(&d,nullptr,&texture));
        std::vector<BYTE> pixels(size_t(width)*height*3/2,128);std::fill(pixels.begin(),pixels.begin()+size_t(width)*height,16);
        context->UpdateSubresource(texture.Get(),0,nullptr,pixels.data(),width,0);context->Flush();
    }
    void open(GUID codec){
        MFT_REGISTER_TYPE_INFO output{MFMediaType_Video,codec};IMFActivate** list=nullptr;UINT count=0;
        check(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER,MFT_ENUM_FLAG_HARDWARE|MFT_ENUM_FLAG_SORTANDFILTER,nullptr,&output,&list,&count));
        ComPtr<IDXGIDevice> gd;ComPtr<IDXGIAdapter> adapter;DXGI_ADAPTER_DESC ad{};check(device.As(&gd));check(gd->GetAdapter(&adapter));check(adapter->GetDesc(&ad));
        const UINT64 luid=pack(UINT32(ad.AdapterLuid.HighPart),ad.AdapterLuid.LowPart);
        for(UINT i=0;i<count;++i){UINT64 on=0;if(!activate&&(FAILED(list[i]->GetUINT64(MFT_ENUM_ADAPTER_LUID,&on))||on==luid))activate=list[i];list[i]->Release();}CoTaskMemFree(list);
        if(!activate)throw MF_E_TOPO_CODEC_NOT_FOUND;
        WCHAR* text=nullptr;UINT length=0;if(SUCCEEDED(activate->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute,&text,&length))){name.assign(text,length);CoTaskMemFree(text);}
        check(activate->ActivateObject(IID_PPV_ARGS(&transform)));ComPtr<IMFAttributes> attrs;check(transform->GetAttributes(&attrs));UINT32 async=0;attrs->GetUINT32(MF_TRANSFORM_ASYNC,&async);
        if(async){check(attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK,1));check(transform.As(&events));}
        attrs->SetUINT32(MF_LOW_LATENCY,1);check(transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,reinterpret_cast<ULONG_PTR>(manager.Get())));
        transform.As(&api);
        if(api){VARIANT v;VariantInit(&v);v.vt=VT_BOOL;v.boolVal=VARIANT_TRUE;api->SetValue(&CODECAPI_AVLowLatencyMode,&v);}
        set(CODECAPI_AVEncCommonRateControlMode,eAVEncCommonRateControlMode_LowDelayVBR);set(CODECAPI_AVEncCommonMeanBitRate,8000000);set(CODECAPI_AVEncCommonMaxBitRate,12000000);
        set(CODECAPI_AVEncMPVDefaultBPictureCount,0);set(CODECAPI_AVEncMPVGOPSize,18000);set(CODECAPI_AVEncCommonQualityVsSpeed,60);
        ltr=(codec==MFVideoFormat_H264)&&setLtr(CODECAPI_AVEncVideoLTRBufferControl,2|(1<<16));
        if(codec==MFVideoFormat_H264)set(CODECAPI_AVEncH264CABACEnable,1);
        ComPtr<IMFMediaType> out,in;check(MFCreateMediaType(&out));check(MFCreateMediaType(&in));
        for(auto type:{out.Get(),in.Get()}){
            check(type->SetGUID(MF_MT_MAJOR_TYPE,MFMediaType_Video));check(type->SetUINT64(MF_MT_FRAME_SIZE,pack(width,height)));check(type->SetUINT64(MF_MT_FRAME_RATE,pack(30,1)));check(type->SetUINT64(MF_MT_PIXEL_ASPECT_RATIO,pack(1,1)));check(type->SetUINT32(MF_MT_INTERLACE_MODE,MFVideoInterlace_Progressive));
            check(type->SetUINT32(MF_MT_YUV_MATRIX,MFVideoTransferMatrix_BT709));check(type->SetUINT32(MF_MT_VIDEO_PRIMARIES,MFVideoPrimaries_BT709));check(type->SetUINT32(MF_MT_TRANSFER_FUNCTION,MFVideoTransFunc_709));check(type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE,MFNominalRange_16_235));
        }
        check(out->SetGUID(MF_MT_SUBTYPE,codec));check(out->SetUINT32(MF_MT_AVG_BITRATE,8000000));check(out->SetUINT32(MF_MT_MPEG2_PROFILE,codec==MFVideoFormat_H264?eAVEncH264VProfile_High:eAVEncH265VProfile_Main_420_8));check(transform->SetOutputType(0,out.Get(),0));
        check(in->SetGUID(MF_MT_SUBTYPE,MFVideoFormat_NV12));check(in->SetUINT32(MF_MT_DEFAULT_STRIDE,width));check(transform->SetInputType(0,in.Get(),0));
        MFT_OUTPUT_STREAM_INFO osi{};check(transform->GetOutputStreamInfo(0,&osi));provides=(osi.dwFlags&(MFT_OUTPUT_STREAM_PROVIDES_SAMPLES|MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES))!=0;outputSize=std::max<DWORD>(osi.cbSize,width*height*3/2);
        check(transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH,0));check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING,0));check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM,0));
    }
    void pump(Clock::time_point deadline){
        if(Clock::now()>deadline)throw HRESULT_FROM_WIN32(WAIT_TIMEOUT);
        ComPtr<IMFMediaEvent> event;auto hr=events->GetEvent(MF_EVENT_FLAG_NO_WAIT,&event);
        if(hr==MF_E_NO_EVENTS_AVAILABLE){std::this_thread::sleep_for(std::chrono::microseconds(250));return;}check(hr);
        MediaEventType type{};check(event->GetType(&type));HRESULT status{};check(event->GetStatus(&status));check(status);
        if(type==METransformNeedInput)++needs;else if(type==METransformHaveOutput)++outputs;
    }
    bool encode(bool key){
        set(CODECAPI_AVEncVideoForceKeyFrame,key?1:0);
        ComPtr<IMFSample> sample;ComPtr<IMFMediaBuffer> buffer;check(MFCreateSample(&sample));check(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D),texture.Get(),0,FALSE,&buffer));check(sample->AddBuffer(buffer.Get()));check(sample->SetSampleTime(sampleTime));sampleTime+=333333;check(sample->SetSampleDuration(333333));
        auto deadline=Clock::now()+std::chrono::milliseconds(1500);
        if(events){while(!needs)pump(deadline);--needs;}check(transform->ProcessInput(0,sample.Get(),0));
        for(int attempts=0;attempts<4;++attempts){
            if(events){while(!outputs)pump(deadline);--outputs;}
            ComPtr<IMFSample> output;ComPtr<IMFMediaBuffer> memory;
            if(!provides){check(MFCreateSample(&output));check(MFCreateMemoryBuffer(outputSize,&memory));check(output->AddBuffer(memory.Get()));}
            MFT_OUTPUT_DATA_BUFFER data{};data.pSample=output.Get();DWORD status=0;auto hr=transform->ProcessOutput(0,1,&data,&status);if(data.pEvents)data.pEvents->Release();
            if(provides&&data.pSample)output.Attach(data.pSample);
            if(hr==MF_E_TRANSFORM_NEED_MORE_INPUT){if(!events)return false;continue;}
            if(hr==MF_E_TRANSFORM_STREAM_CHANGE){ComPtr<IMFMediaType> type;check(transform->GetOutputAvailableType(0,0,&type));check(transform->SetOutputType(0,type.Get(),0));continue;}
            check(hr);UINT32 clean=0;check(output?S_OK:E_UNEXPECTED);output->GetUINT32(MFSampleExtension_CleanPoint,&clean);return clean!=0;
        }
        throw E_UNEXPECTED;
    }
};
// Explicit opt-in: duplicate each currently attached desktop, wait for its first
// frame, and release it without reading, encoding, storing or displaying pixels.
static int captureStartup(){
    ComPtr<IDXGIFactory1> factory;check(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));UINT screen=0;
    for(UINT a=0;;++a){ComPtr<IDXGIAdapter1> adapter;if(factory->EnumAdapters1(a,&adapter)==DXGI_ERROR_NOT_FOUND)break;
        for(UINT o=0;;++o){ComPtr<IDXGIOutput> output;if(adapter->EnumOutputs(o,&output)==DXGI_ERROR_NOT_FOUND)break;DXGI_OUTPUT_DESC desc{};check(output->GetDesc(&desc));if(!desc.AttachedToDesktop)continue;
            for(int cycle=0;cycle<3;++cycle){
                auto start=Clock::now();ComPtr<ID3D11Device> device;ComPtr<ID3D11DeviceContext> context;
                check(D3D11CreateDevice(adapter.Get(),D3D_DRIVER_TYPE_UNKNOWN,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT|D3D11_CREATE_DEVICE_VIDEO_SUPPORT,nullptr,0,D3D11_SDK_VERSION,&device,nullptr,&context));double gpu=ms(start);
                auto duplicate=Clock::now();ComPtr<IDXGIOutputDuplication> dup;ComPtr<IDXGIOutput5> modern;HRESULT hr=E_NOINTERFACE;
                if(SUCCEEDED(output.As(&modern))){DXGI_FORMAT formats[]={DXGI_FORMAT_B8G8R8A8_UNORM,DXGI_FORMAT_R16G16B16A16_FLOAT};hr=modern->DuplicateOutput1(device.Get(),0,2,formats,&dup);}
                if(FAILED(hr)){ComPtr<IDXGIOutput1> legacy;check(output.As(&legacy));check(legacy->DuplicateOutput(device.Get(),&dup));}double setup=ms(duplicate);
                auto first=Clock::now();DXGI_OUTDUPL_FRAME_INFO info{};ComPtr<IDXGIResource> resource;
                for(int attempt=0;attempt<20;++attempt){hr=dup->AcquireNextFrame(100,&info,&resource);if(hr!=DXGI_ERROR_WAIT_TIMEOUT)break;}
                check(hr);check(dup->ReleaseFrame());double firstMs=ms(first);resource.Reset();auto close=Clock::now();dup.Reset();context.Reset();device.Reset();
                std::cout<<"{\"display_index\":"<<screen<<",\"cycle\":"<<cycle<<",\"gpu_ms\":"<<gpu<<",\"duplicate_ms\":"<<setup<<",\"first_capture_ms\":"<<firstMs<<",\"shutdown_ms\":"<<ms(close)<<"}"<<std::endl;
            }++screen;
        }
    }return screen?0:1;
}
int main(int argc,char** argv){
    HRESULT initialized=CoInitializeEx(nullptr,COINIT_MULTITHREADED);if(FAILED(initialized))return 2;
    if(argc==2&&std::string(argv[1])=="--capture-startup"){try{int result=captureStartup();CoUninitialize();return result;}catch(HRESULT hr){std::cout<<"{\"capture_error_hresult\":"<<static_cast<unsigned long>(hr)<<"}"<<std::endl;CoUninitialize();return 4;}}
    if(FAILED(MFStartup(MF_VERSION,MFSTARTUP_LITE)))return 3;int failures=0;
    for(auto codec:{MFVideoFormat_H264,MFVideoFormat_HEVC})for(int cycle=0;cycle<4;++cycle){
        try{
            Encoder e;auto begin=Clock::now();e.gpu();double gpu=ms(begin);auto open=Clock::now();e.open(codec);double setup=ms(open);
            auto smoke=Clock::now();e.encode(true);if(e.ltr){e.set(CODECAPI_AVEncVideoMarkLTRFrame,1);e.encode(false);e.set(CODECAPI_AVEncVideoUseLTRFrame,(1<<1)|(1<<16));e.encode(false);}double prime=ms(smoke);
            auto first=Clock::now();bool key=e.encode(true);double keyMs=ms(first);auto close=Clock::now();e.close();double shutdown=ms(close);
            std::cout<<"{\"codec\":\""<<(codec==MFVideoFormat_H264?"h264":"h265")<<"\",\"cycle\":"<<cycle<<",\"gpu_ms\":"<<gpu<<",\"mft_setup_ms\":"<<setup<<",\"smoke_ltr_ms\":"<<prime<<",\"first_key_ms\":"<<keyMs<<",\"key\":"<<(key?"true":"false")<<",\"shutdown_ms\":"<<shutdown<<"}"<<std::endl;
            if(!key)++failures;
        }catch(HRESULT hr){++failures;std::cout<<"{\"error_hresult\":"<<static_cast<unsigned long>(hr)<<",\"cycle\":"<<cycle<<"}"<<std::endl;}
    }
    MFShutdown();CoUninitialize();return failures?1:0;
}
