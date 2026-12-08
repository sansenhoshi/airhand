// Two real independent MF/D3D11 containers; compressed fixture only.
// No HWND, configuration, host, network, desktop capture or OS input.
#include "../native/presenter.h"
#include <windows.h>
#include <chrono>
#include <fstream>
#include <iostream>
#include <thread>
#include <vector>
int wmain(int argc,wchar_t** argv){
    if(argc!=4)return 2;
    HMODULE dll=LoadLibraryW(argv[1]);if(!dll)return 3;
    const auto create=reinterpret_cast<decltype(&avw_create)>(GetProcAddress(dll,"avw_create"));
    const auto close=reinterpret_cast<decltype(&avw_close)>(GetProcAddress(dll,"avw_close"));
    const auto push=reinterpret_cast<decltype(&avw_push)>(GetProcAddress(dll,"avw_push"));
    const auto begin=reinterpret_cast<decltype(&avw_begin_stream)>(GetProcAddress(dll,"avw_begin_stream"));
    const auto stats=reinterpret_cast<decltype(&avw_stats)>(GetProcAddress(dll,"avw_stats"));
    const auto resize=reinterpret_cast<decltype(&avw_resize)>(GetProcAddress(dll,"avw_resize"));
    if(!create||!close||!push||!begin||!stats||!resize)return 4;
    unsigned codec=unsigned(_wtoi(argv[3]));
    std::ifstream file(argv[2],std::ios::binary|std::ios::ate);
    if(!file||file.tellg()<=0||file.tellg()>64*1024*1024)return 5;
    std::vector<unsigned char> data(size_t(file.tellg()));file.seekg(0);file.read(reinterpret_cast<char*>(data.data()),data.size());
    std::vector<size_t> starts;
    for(size_t i=0;i+5<data.size();++i){size_t prefix=0;if(!data[i]&&!data[i+1]&&!data[i+2]&&data[i+3]==1)prefix=4;else if(!data[i]&&!data[i+1]&&data[i+2]==1)prefix=3;if(!prefix)continue;unsigned nal=codec==0?data[i+prefix]&31:(data[i+prefix]>>1)&63;if(nal==(codec==0?9u:35u))starts.push_back(i);i+=prefix;}
    if(starts.size()<10)return 6;starts.front()=0;starts.push_back(data.size());
    void* old=create();if(!old)return 7;void* candidate=nullptr;int failure=0;unsigned assertions=0;
    auto check=[&](bool ok){++assertions;if(!ok&&!failure)failure=int(assertions)+10;return ok;};
    auto feed=[&](void* handle,size_t i,uint64_t epoch){return push(handle,data.data()+starts[i],starts[i+1]-starts[i],codec,2560,1440,i==0,i*16667,epoch);};
    auto wait=[&](void* handle,uint64_t frames,uint64_t epoch){for(int i=0;i<4000;++i){AvwStats value{};if(!stats(handle,&value)||value.error)return false;if(value.frames>=frames&&value.presentedEpoch==epoch)return true;std::this_thread::sleep_for(std::chrono::milliseconds(1));}return false;};
    resize(old,640,360,1,1);check(begin(old,2)==2);
    for(size_t i=0;i<8;++i)check(feed(old,i,2));
    check(wait(old,8,2));AvwStats frozen{};stats(old,&frozen);
    auto started=std::chrono::steady_clock::now();candidate=create();check(candidate!=nullptr);
    if(candidate){
        resize(candidate,640,360,1,1);check(begin(candidate,3)==3);
        check(!feed(candidate,0,2)); // Old local presentation generation cannot enter.
        for(size_t i=0;i<8;++i)check(feed(candidate,i,3));
        check(wait(candidate,1,3));
        double first=std::chrono::duration<double,std::milli>(std::chrono::steady_clock::now()-started).count();
        AvwStats kept{};stats(old,&kept);check(kept.frames==frozen.frames&&kept.presentedEpoch==2);
        std::thread retired([&]{close(old);});
        check(feed(candidate,8,3));check(wait(candidate,9,3));retired.join();old=nullptr;
        AvwStats live{};check(stats(candidate,&live)&&live.presentedEpoch==3&&live.frames>=9);
        std::cout<<"{\"codec\":"<<codec<<",\"assertions\":"<<assertions<<",\"failure\":"<<failure<<",\"oldFrames\":"<<kept.frames<<",\"newFrames\":"<<live.frames<<",\"newContainerToPresentMs\":"<<first<<",\"scope\":\"local-independent-containers-only\"}"<<std::endl;
        close(candidate);
    }
    if(old)close(old);FreeLibrary(dll);return failure?1:0;
}
