// Exercise the real video WndProc with real HWND focus/capture, without hooks,
// SendInput, GPU setup, remote sessions, or moving the user's pointer.
#include "../src-tauri/src/native/viewer.cpp"

struct Event { unsigned kind, a, b; std::string text; };
static unsigned localCommands=0;
static void observe(void* context,unsigned kind,unsigned a,unsigned b,const char* value) {
    static_cast<std::vector<Event>*>(context)->push_back({kind,a,b,value?value:""});
}
static LRESULT CALLBACK parentProc(HWND window,UINT message,WPARAM wp,LPARAM lp) {
    if(message==WM_APPCOMMAND){++localCommands;return TRUE;}
    return DefWindowProcW(window,message,wp,lp);
}
static void expect(bool condition,const char* text){if(!condition)throw std::runtime_error(text);std::printf("PASS %s\n",text);}
static std::vector<std::string> buttons(const std::vector<Event>& events) {
    std::vector<std::string> result;for(const auto& e:events)if(e.kind==3&&e.text.find("\"type\":\"mouseButton\"")!=std::string::npos)result.push_back(e.text);return result;
}
int main(){
    HWND parent=nullptr,screen=nullptr;HWND previous=GetForegroundWindow();
    const LPARAM oldExtra=SetMessageExtraInfo(0);
    std::vector<Event> events;Viewer viewer{};viewer.callback=observe;viewer.context=&events;viewer.standalone=false;
    try{
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        HINSTANCE module=GetModuleHandleW(nullptr);
        WNDCLASSW root{};root.lpfnWndProc=parentProc;root.hInstance=module;root.lpszClassName=L"Airhand.Buttons.Parent";RegisterClassW(&root);
        WNDCLASSW video{};video.lpfnWndProc=videoProc;video.hInstance=module;video.lpszClassName=L"Airhand.Buttons.Video";RegisterClassW(&video);
        parent=CreateWindowW(root.lpszClassName,L"Airhand native mouse buttons regression",WS_OVERLAPPEDWINDOW,80,80,440,330,nullptr,nullptr,module,nullptr);
        expect(parent!=nullptr,"parent HWND created");viewer.window=parent;
        screen=CreateWindowW(video.lpszClassName,L"",WS_CHILD|WS_VISIBLE,0,0,400,200,parent,nullptr,module,&viewer);
        expect(screen!=nullptr,"actual video WndProc attached");viewer.screen=screen;viewer.graphics.embedded=true;viewer.graphics.width=400;viewer.graphics.height=200;
        HWND toolbar=CreateWindowW(L"BUTTON",L"Local control",WS_CHILD|WS_VISIBLE|WS_TABSTOP,10,220,180,28,parent,nullptr,module,nullptr);
        // A terminal-launched test does not own the foreground queue. Attach
        // briefly to acquire real focus; never fake captures() or inject keys.
        HWND foreground=GetForegroundWindow();DWORD foregroundThread=GetWindowThreadProcessId(foreground,nullptr);
        DWORD ownThread=GetCurrentThreadId();bool attached=foregroundThread&&foregroundThread!=ownThread&&AttachThreadInput(ownThread,foregroundThread,TRUE);
        ShowWindow(parent,SW_SHOW);BringWindowToTop(parent);SetForegroundWindow(parent);SetActiveWindow(parent);SetFocus(screen);
        if(attached)AttachThreadInput(ownThread,foregroundThread,FALSE);
        MSG message{};while(PeekMessageW(&message,nullptr,0,0,PM_REMOVE)){TranslateMessage(&message);DispatchMessageW(&message);}
        expect(viewer.captures(),"real native focus acquired");events.clear();
        auto x=[&](UINT message,WORD key,WORD held){return SendMessageW(screen,message,MAKEWPARAM(held,key),MAKELPARAM(64,48));};
        expect(x(WM_XBUTTONDOWN,XBUTTON1,MK_XBUTTON1)==TRUE,"back down handled");
        expect(GetCapture()==screen,"back down captures mouse");
        expect(x(WM_XBUTTONDOWN,XBUTTON2,MK_XBUTTON1|MK_XBUTTON2)==TRUE,"forward down handled");
        expect(x(WM_XBUTTONUP,XBUTTON1,MK_XBUTTON2)==TRUE,"back up handled");
        expect(GetCapture()==screen,"releasing back preserves held forward capture");
        expect(x(WM_XBUTTONUP,XBUTTON2,0)==TRUE,"forward up handled");
        expect(GetCapture()!=screen,"last side-button release ends desktop capture");
        expect(buttons(events)==std::vector<std::string>{
            "{\"type\":\"mouseButton\",\"button\":\"back\",\"down\":true}",
            "{\"type\":\"mouseButton\",\"button\":\"forward\",\"down\":true}",
            "{\"type\":\"mouseButton\",\"button\":\"back\",\"down\":false}",
            "{\"type\":\"mouseButton\",\"button\":\"forward\",\"down\":false}"},"both side buttons emit ordered protocol edges");
        bool backMask=false,bothMask=false;for(const auto&e:events)if(e.kind==6&&e.a==1){backMask|=e.b==8;bothMask|=e.b==24;}
        expect(backMask&&bothMask,"original UI receives five-button masks");
        events.clear();x(WM_XBUTTONDOWN,3,MK_XBUTTON1|MK_XBUTTON2);x(WM_XBUTTONUP,0,0);
        expect(buttons(events).empty(),"unknown XBUTTON selector cannot turn into middle/forward");
        events.clear();x(WM_XBUTTONDOWN,XBUTTON1,MK_XBUTTON1);SetFocus(toolbar);
        bool released=false;for(const auto&e:events)released|=e.kind==3&&e.text=="{\"type\":\"releaseAll\"}";
        expect(released&&GetCapture()!=screen,"local-control focus releases held remote side button");
        events.clear();viewer.inputEnabled=false;x(WM_XBUTTONDOWN,XBUTTON2,MK_XBUTTON2);x(WM_XBUTTONUP,XBUTTON2,0);
        expect(buttons(events).empty(),"noninteractive preview does not forward side buttons");viewer.inputEnabled=true;
        events.clear();SetMessageExtraInfo(LPARAM(AIRHAND_INJECTED));x(WM_XBUTTONDOWN,XBUTTON1,MK_XBUTTON1);x(WM_XBUTTONUP,XBUTTON1,0);SetMessageExtraInfo(0);
        expect(buttons(events).empty(),"host-injected side buttons do not loop back");
        events.clear();for(auto pair:{std::make_pair(WM_LBUTTONDOWN,WM_LBUTTONUP),std::make_pair(WM_RBUTTONDOWN,WM_RBUTTONUP),std::make_pair(WM_MBUTTONDOWN,WM_MBUTTONUP)}){
            SendMessageW(screen,pair.first,0,MAKELPARAM(40,40));SendMessageW(screen,pair.second,0,MAKELPARAM(40,40));}
        auto ordinary=buttons(events);expect(ordinary.size()==6&&ordinary[0].find("left")!=std::string::npos&&ordinary[2].find("right")!=std::string::npos&&ordinary[4].find("middle")!=std::string::npos,"left/right/middle mapping retained");
        viewer.keyboardEnabled=true;viewer.focusScreen();events.clear();
        SendMessageW(screen,WM_MOUSEWHEEL,MAKEWPARAM(0,120),0);SendMessageW(screen,WM_MOUSEHWHEEL,MAKEWPARAM(0,-120),0);
        bool vertical=false,horizontal=false;for(const auto&e:events){vertical|=e.kind==3&&e.text=="{\"type\":\"wheel\",\"dx\":0,\"dy\":120}";horizontal|=e.kind==3&&e.text=="{\"type\":\"wheel\",\"dx\":-120,\"dy\":0}";}
        expect(vertical&&horizontal,"vertical/horizontal wheels retained");
        expect(localCommands==0,"handled side buttons do not invoke local navigation");
        viewer.release();viewer.stopped=true;DestroyWindow(screen);screen=nullptr;
        bool restore=GetForegroundWindow()==parent;DestroyWindow(parent);parent=nullptr;if(restore&&previous)SetForegroundWindow(previous);
        SetMessageExtraInfo(oldExtra);return 0;
    }catch(const std::exception&error){std::fprintf(stderr,"FAIL %s\n",error.what());viewer.stopped=true;bool restore=GetForegroundWindow()==parent;if(screen)DestroyWindow(screen);if(parent)DestroyWindow(parent);if(restore&&previous)SetForegroundWindow(previous);SetMessageExtraInfo(oldExtra);return 1;}
}
