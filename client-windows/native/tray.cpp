#include <shellapi.h>
namespace winui_tray {
constexpr UINT CALLBACK_MESSAGE=WM_APP+91;
constexpr UINT STATUS_MESSAGE=WM_APP+92;
struct Tray {
    HWND window=nullptr; std::thread thread; std::mutex mutex; std::deque<unsigned> events;
    std::wstring iconPath,host=L"正在连接被控端"; int terminal=-1; unsigned controllers=0; HICON icon=nullptr;
    void push(unsigned command){std::lock_guard lock(mutex);if(events.size()<32)events.push_back(command);}
    void install(){
        NOTIFYICONDATAW n{sizeof(n)};n.hWnd=window;n.uID=1;n.uFlags=NIF_MESSAGE|NIF_ICON|NIF_TIP;n.uCallbackMessage=CALLBACK_MESSAGE;n.hIcon=icon;
        wcscpy_s(n.szTip,L"Airhand");Shell_NotifyIconW(NIM_ADD,&n);n.uVersion=NOTIFYICON_VERSION_4;Shell_NotifyIconW(NIM_SETVERSION,&n);updateTip(false);
    }
    void updateTip(bool firstConnection){
        std::wstring status; unsigned count;
        {std::lock_guard lock(mutex);status=host;count=controllers;}
        NOTIFYICONDATAW n{sizeof(n)};n.hWnd=window;n.uID=1;n.uFlags=NIF_TIP|NIF_SHOWTIP;
        wcsncpy_s(n.szTip,(L"Airhand · "+status).c_str(),_TRUNCATE);
        if(firstConnection&&count){n.uFlags|=NIF_INFO;n.dwInfoFlags=NIIF_INFO;
            wcscpy_s(n.szInfoTitle,L"有控制端已接入本机");
            wcsncpy_s(n.szInfo,(status+L"。要断开传入控制，请在托盘菜单中选择“停止共享”。").c_str(),_TRUNCATE);}
        Shell_NotifyIconW(NIM_MODIFY,&n);
    }
    void menu(){
        HMENU menu=CreatePopupMenu();AppendMenuW(menu,MF_STRING,1,L"打开控制台");
        {std::lock_guard lock(mutex);AppendMenuW(menu,MF_STRING|MF_DISABLED,0,host.c_str());
            if(controllers)AppendMenuW(menu,MF_STRING,2,L"停止共享");
            if(terminal>=0)AppendMenuW(menu,MF_STRING|(terminal?MF_CHECKED:0),3,L"允许远程终端");
            AppendMenuW(menu,MF_SEPARATOR,0,nullptr);AppendMenuW(menu,MF_STRING,6,L"断开我的远程会话");
            AppendMenuW(menu,MF_STRING,4,terminal==-2?L"退出 Airhand":L"退出 Airhand 并停止本机被控服务");}
        POINT p{};GetCursorPos(&p);SetForegroundWindow(window);unsigned command=TrackPopupMenu(menu,TPM_RETURNCMD|TPM_NONOTIFY|TPM_RIGHTBUTTON,p.x,p.y,0,window,nullptr);
        PostMessageW(window,WM_NULL,0,0);DestroyMenu(menu);if(command)push(command);
    }
};
static LRESULT CALLBACK proc(HWND hwnd,UINT message,WPARAM wp,LPARAM lp){
    auto p=reinterpret_cast<Tray*>(GetWindowLongPtrW(hwnd,GWLP_USERDATA));
    if(message==WM_NCCREATE){p=static_cast<Tray*>(reinterpret_cast<CREATESTRUCTW*>(lp)->lpCreateParams);SetWindowLongPtrW(hwnd,GWLP_USERDATA,reinterpret_cast<LONG_PTR>(p));p->window=hwnd;}
    if(!p)return DefWindowProcW(hwnd,message,wp,lp);
    static UINT restart=RegisterWindowMessageW(L"TaskbarCreated");
    if(message==restart){p->install();return 0;}
    if(message==STATUS_MESSAGE){p->updateTip(wp!=0);return 0;}
    if(message==CALLBACK_MESSAGE){auto event=LOWORD(lp);if(event==WM_LBUTTONDBLCLK||event==NIN_KEYSELECT)p->push(1);else if(event==WM_CONTEXTMENU||event==WM_RBUTTONUP)p->menu();return 0;}
    if(message==WM_QUERYENDSESSION)return TRUE;
    if(message==WM_ENDSESSION&&wp){p->push(5);return 0;}
    if(message==WM_CLOSE){DestroyWindow(hwnd);return 0;}
    if(message==WM_DESTROY){NOTIFYICONDATAW n{sizeof(n)};n.hWnd=hwnd;n.uID=1;Shell_NotifyIconW(NIM_DELETE,&n);PostQuitMessage(0);return 0;}
    return DefWindowProcW(hwnd,message,wp,lp);
}
}
extern "C" __declspec(dllexport) void* awt_create(const wchar_t* icon) noexcept {
    try{auto p=std::make_unique<winui_tray::Tray>();if(icon)p->iconPath=icon;std::promise<bool> ready;auto result=ready.get_future();
        p->thread=std::thread([p=p.get(),ready=std::move(ready)]()mutable{
            WNDCLASSW type{};type.hInstance=GetModuleHandleW(nullptr);type.lpfnWndProc=winui_tray::proc;type.lpszClassName=L"Airhand.WinUI.Tray";RegisterClassW(&type);
            p->icon=static_cast<HICON>(LoadImageW(nullptr,p->iconPath.c_str(),IMAGE_ICON,0,0,LR_LOADFROMFILE|LR_DEFAULTSIZE));if(!p->icon)p->icon=LoadIconW(nullptr,IDI_APPLICATION);
            HWND window=CreateWindowW(type.lpszClassName,L"Airhand",WS_POPUP,0,0,0,0,nullptr,nullptr,type.hInstance,p);
            ready.set_value(window!=nullptr);if(!window)return;p->install();MSG message{};
            while(GetMessageW(&message,nullptr,0,0)>0){TranslateMessage(&message);DispatchMessageW(&message);}
            if(!p->iconPath.empty())DestroyIcon(p->icon);
        });if(!result.get()){p->thread.join();return nullptr;}return p.release();
    }catch(...){return nullptr;}
}
extern "C" __declspec(dllexport) void awt_status(void* pointer,const wchar_t* host,int terminal,unsigned controllers) noexcept {
    try{auto p=static_cast<winui_tray::Tray*>(pointer);if(!p)return;bool firstConnection;
        {std::lock_guard lock(p->mutex);firstConnection=p->controllers==0&&controllers>0;
            p->host=host?host:L"";p->terminal=terminal;p->controllers=controllers;}
        PostMessageW(p->window,winui_tray::STATUS_MESSAGE,firstConnection,0);
    }catch(...){}
}
extern "C" __declspec(dllexport) unsigned awt_poll(void* pointer) noexcept {
    auto p=static_cast<winui_tray::Tray*>(pointer);if(!p)return 0;std::lock_guard lock(p->mutex);if(p->events.empty())return 0;auto event=p->events.front();p->events.pop_front();return event;
}
extern "C" __declspec(dllexport) void awt_close(void* pointer) noexcept {
    auto p=static_cast<winui_tray::Tray*>(pointer);if(!p)return;PostMessageW(p->window,WM_CLOSE,0,0);if(p->thread.joinable())p->thread.join();delete p;
}
