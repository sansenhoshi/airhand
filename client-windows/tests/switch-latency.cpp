// Encoded fixture -> MF/D3D11 composition surface. No HWND, host or input.
#include "../native/presenter.h"
#include <windows.h>
#include <algorithm>
#include <chrono>
#include <fstream>
#include <iostream>
#include <thread>
#include <vector>

int wmain(int argc, wchar_t** argv) {
    if(argc!=4)return 2;
    const auto module=LoadLibraryW(argv[1]);if(!module)return 3;
    const auto create=reinterpret_cast<decltype(&avw_create)>(GetProcAddress(module,"avw_create"));
    const auto close=reinterpret_cast<decltype(&avw_close)>(GetProcAddress(module,"avw_close"));
    const auto push=reinterpret_cast<decltype(&avw_push)>(GetProcAddress(module,"avw_push"));
    const auto begin=reinterpret_cast<decltype(&avw_begin_stream)>(GetProcAddress(module,"avw_begin_stream"));
    const auto stats=reinterpret_cast<decltype(&avw_stats)>(GetProcAddress(module,"avw_stats"));
    const auto resize=reinterpret_cast<decltype(&avw_resize)>(GetProcAddress(module,"avw_resize"));
    const auto diagnostic=reinterpret_cast<decltype(&avw_diagnostic)>(GetProcAddress(module,"avw_diagnostic"));
    if(!create||!close||!push||!begin||!stats||!resize)return 4;
    unsigned codec=unsigned(_wtoi(argv[3]));
    std::ifstream file(argv[2],std::ios::binary|std::ios::ate);if(!file||file.tellg()<=0||file.tellg()>64*1024*1024)return 5;
    std::vector<unsigned char> data(size_t(file.tellg()));file.seekg(0);file.read(reinterpret_cast<char*>(data.data()),data.size());
    std::vector<size_t> starts;
    for(size_t i=0;i+5<data.size();++i){size_t prefix=0;if(!data[i]&&!data[i+1]&&!data[i+2]&&data[i+3]==1)prefix=4;else if(!data[i]&&!data[i+1]&&data[i+2]==1)prefix=3;if(!prefix)continue;unsigned nal=codec==0?data[i+prefix]&31:(data[i+prefix]>>1)&63;if(nal==(codec==0?9u:35u))starts.push_back(i);i+=prefix;}
    if(starts.size()<8)return 6;starts.front()=0;starts.push_back(data.size());
    void* handle=create();if(!handle)return 7;resize(handle,640,360,1,1);
    std::vector<double> elapsed;
    int failure=0;
    for(unsigned cycle=0;cycle<7&&!failure;++cycle){
        AvwStats before{};stats(handle,&before);const uint64_t epoch=cycle+2;
        auto t0=std::chrono::steady_clock::now();if(begin(handle,epoch)!=epoch){failure=8;break;}
        auto deadline=t0+std::chrono::seconds(5);
        for(size_t frame=0;frame<8&&!failure;++frame){
            while(!push(handle,data.data()+starts[frame],starts[frame+1]-starts[frame],codec,2560,1440,frame==0,uint64_t(cycle*10+frame)*16667,epoch)){
                AvwStats s{};stats(handle,&s);if(s.error||std::chrono::steady_clock::now()>deadline){failure=9;break;}std::this_thread::sleep_for(std::chrono::milliseconds(1));
            }
        }
        AvwStats now{};
        do{stats(handle,&now);if(now.error){failure=10;break;}if(now.frames>before.frames&&now.presentedEpoch==epoch)break;std::this_thread::sleep_for(std::chrono::milliseconds(1));}while(std::chrono::steady_clock::now()<deadline);
        if(now.frames<=before.frames||now.presentedEpoch!=epoch)failure=11;
        double ms=std::chrono::duration<double,std::milli>(std::chrono::steady_clock::now()-t0).count();
        if(cycle)elapsed.push_back(ms);
    }
    if(failure&&diagnostic){char text[1024]{};diagnostic(handle,text,sizeof(text));std::cerr<<"failure="<<failure<<" "<<text<<"\n";}
    close(handle);FreeLibrary(module);
    if(failure)return failure;
    auto sorted=elapsed;std::sort(sorted.begin(),sorted.end());
    std::cout<<"{\"codec\":"<<codec<<",\"scope\":\"local encoded reset to first Present; no network or window\",\"medianMs\":"<<sorted[sorted.size()/2]<<",\"samplesMs\":[";
    for(size_t i=0;i<elapsed.size();++i){if(i)std::cout<<",";std::cout<<elapsed[i];}std::cout<<"]}\n";
    return 0;
}
