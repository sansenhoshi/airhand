// Included after the existing viewer implementation to reuse physical keyCode.
#include "input.h"
#include <condition_variable>
HCURSOR awi_cursor_create(const BYTE* rgba, size_t bytes, unsigned width, unsigned height, unsigned hotX, unsigned hotY, double scale) noexcept {
    if (width > 512 || height > 512 || bytes != size_t(width) * height * 4) return nullptr;
    try { return makeDesktopCursor(rgba, width, height, hotX, hotY, scale); } catch (...) { return nullptr; }
}
namespace winui_input {
struct Input;
static std::mutex captureMutex;
static Input* captureOwner=nullptr;
static std::atomic<Input*> activeOwner{nullptr};
static LRESULT CALLBACK rawProc(HWND,UINT,WPARAM,LPARAM);
static bool pointerOverRoot(HWND root) noexcept {
    if(!root||!IsWindowVisible(root)||IsIconic(root))return false;
    POINT pt{};if(!GetCursorPos(&pt))return false;
    HWND hit=WindowFromPoint(pt);
    return hit&&(hit==root||GetAncestor(hit,GA_ROOT)==root);
}
struct Input {
    HWND root;
    std::mutex mutex;
    std::condition_variable wake;
    std::deque<std::string> events;
    std::array<bool,256> held{};
    bool active=false, escaped=false, hoverMode=false;
    HWND hoverForeground=nullptr;
    DWORD releaseKey=VK_HOME;
    std::array<bool,256> swallowUntilUp{};
    std::thread thread;
    DWORD threadId=0;
    HWND rawWindow=nullptr;
    bool relativeRequested=false;
    RECT relativeBounds{};
    UINT_PTR captureTimer=0;
    void syncRelative();
    void raw(LPARAM);
    bool hasHeldKeys() const noexcept {
        return std::any_of(held.begin(),held.end(),[](bool v){return v;});
    }
    bool contextAllowedLocked(bool foreground,bool pointerOver,HWND currentForeground) const noexcept {
        if(Input* owner=activeOwner.load(std::memory_order_acquire);owner&&owner!=this)return false;
        if(relativeRequested||!hoverMode)return foreground;
        return pointerOver&&(foreground||currentForeground==hoverForeground);
    }
    bool canOwnLocked(bool foreground,bool pointerOver,HWND currentForeground) const noexcept {
        return active&&!escaped&&contextAllowedLocked(foreground,pointerOver,currentForeground);
    }
    void delta(int dx,int dy,bool foreground) {
        std::lock_guard lock(mutex);if(!relativeRequested||!canOwnLocked(foreground,true,root))return;
        if(dx||dy)enqueue("{\"type\":\"mouseDelta\",\"dx\":"+std::to_string(dx)+",\"dy\":"+std::to_string(dy)+"}");
    }
    void unsupportedRelative(bool foreground) {
        std::lock_guard lock(mutex);if(relativeRequested&&canOwnLocked(foreground,true,root)){relativeRequested=false;enqueue("{\"type\":\"localRelativeError\"}");}
    }
    explicit Input(HWND owner):root(owner){}
    void enqueue(std::string value) {
        if(events.size()>=256){events.clear();events.push_back("{\"type\":\"releaseAll\"}");active=false;hoverMode=false;escaped=true;}
        else events.push_back(std::move(value));
        wake.notify_one();
    }
    void release() {
        if(events.empty()||events.back()!="{\"type\":\"releaseAll\"}")enqueue("{\"type\":\"releaseAll\"}");
        held.fill(false);
    }
    bool key(const KBDLLHOOKSTRUCT& key, bool down, bool up, bool foreground, bool pointerOver=true, HWND currentForeground=nullptr) {
        std::lock_guard lock(mutex);
        if(key.dwExtraInfo==AIRHAND_INJECTED || key.vkCode>=held.size() || (!down&&!up))return false;
        if(!contextAllowedLocked(foreground,pointerOver,currentForeground)){
            if(up)swallowUntilUp[key.vkCode]=false;
            if(active){
                active=false;hoverMode=false;release();
                Input* expected=this;activeOwner.compare_exchange_strong(expected,nullptr);
            }
            return false;
        }
        if(swallowUntilUp[key.vkCode]){
            if(up)swallowUntilUp[key.vkCode]=false;
            return true;
        }
        if(!active||escaped)return false;
        auto physical=keyCode(key);if(physical.empty())return false;
        const bool ctrl=held[VK_LCONTROL]||held[VK_RCONTROL];
        const bool alt=held[VK_LMENU]||held[VK_RMENU];
        if(down&&key.vkCode==releaseKey&&ctrl&&alt&&!held[VK_LSHIFT]&&!held[VK_RSHIFT]&&!held[VK_LWIN]&&!held[VK_RWIN]){
            // Consume the trigger including repeat/up; never let it reach the peer or the local toolbar.
            for(auto vk:{VK_LCONTROL,VK_RCONTROL,VK_LMENU,VK_RMENU})swallowUntilUp[vk]=held[vk];
            swallowUntilUp[key.vkCode]=true;
            active=false;escaped=true;release();
            Input* expected=this;activeOwner.compare_exchange_strong(expected,nullptr);
            enqueue("{\"type\":\"localRelease\"}");return true;
        }
        if(up&&!held[key.vkCode])return false;
        held[key.vkCode]=down;
        enqueue("{\"type\":\"key\",\"code\":\""+physical+"\",\"down\":"+(down?"true":"false")+"}");return true;
    }
};
void Input::syncRelative() {
    std::lock_guard lock(mutex);
    std::lock_guard capture(captureMutex);
    HWND fg=GetForegroundWindow();
    bool foreground=fg==root;
    bool over=active&&hoverMode?pointerOverRoot(root):true;
    if(active&&!contextAllowedLocked(foreground,over,fg)){
        active=false;hoverMode=false;release();
        Input* expected=this;activeOwner.compare_exchange_strong(expected,nullptr);
    }
    bool wanted=relativeRequested&&active&&!escaped&&foreground&&!IsIconic(root)&&IsWindowVisible(root)&&relativeBounds.right>relativeBounds.left&&relativeBounds.bottom>relativeBounds.top;
    if(wanted){
        if(captureOwner!=this){
            RAWINPUTDEVICE device{1,2,RIDEV_INPUTSINK,rawWindow};
            if(!RegisterRawInputDevices(&device,1,sizeof(device))){relativeRequested=false;enqueue("{\"type\":\"localRelativeError\"}");return;}
            captureOwner=this;
        }
        if(!ClipCursor(&relativeBounds)){
            relativeRequested=false;enqueue("{\"type\":\"localRelativeError\"}");
            RAWINPUTDEVICE device{1,2,RIDEV_REMOVE,nullptr};RegisterRawInputDevices(&device,1,sizeof(device));ClipCursor(nullptr);captureOwner=nullptr;
        }
    }else if(captureOwner==this){
        RAWINPUTDEVICE device{1,2,RIDEV_REMOVE,nullptr};RegisterRawInputDevices(&device,1,sizeof(device));
        ClipCursor(nullptr);captureOwner=nullptr;
    }
    bool needGuard=(wanted&&relativeRequested)||(active&&hoverMode);
    if(needGuard&&!captureTimer)captureTimer=SetTimer(nullptr,0,50,nullptr);
    else if(!needGuard&&captureTimer){KillTimer(nullptr,captureTimer);captureTimer=0;}
}
void Input::raw(LPARAM packet) {
    UINT size=0;if(GetRawInputData(reinterpret_cast<HRAWINPUT>(packet),RID_INPUT,nullptr,&size,sizeof(RAWINPUTHEADER))!=0||size<sizeof(RAWINPUTHEADER)||size>65536)return;
    std::vector<BYTE> data(size);if(GetRawInputData(reinterpret_cast<HRAWINPUT>(packet),RID_INPUT,data.data(),&size,sizeof(RAWINPUTHEADER))!=size)return;
    auto* input=reinterpret_cast<const RAWINPUT*>(data.data());if(input->header.dwType!=RIM_TYPEMOUSE||size<sizeof(RAWINPUT))return;
    if(input->data.mouse.usFlags&MOUSE_MOVE_ABSOLUTE){unsupportedRelative(GetForegroundWindow()==root);return;}
    auto& mouse=input->data.mouse;
    delta(mouse.lLastX,mouse.lLastY,GetForegroundWindow()==root);
}
static LRESULT CALLBACK rawProc(HWND hwnd,UINT msg,WPARAM wp,LPARAM lp){
    auto* input=reinterpret_cast<Input*>(GetWindowLongPtrW(hwnd,GWLP_USERDATA));
    if(msg==WM_NCCREATE){input=static_cast<Input*>(reinterpret_cast<CREATESTRUCTW*>(lp)->lpCreateParams);SetWindowLongPtrW(hwnd,GWLP_USERDATA,reinterpret_cast<LONG_PTR>(input));}
    if(msg==WM_INPUT&&input)input->raw(lp);
    return DefWindowProcW(hwnd,msg,wp,lp);
}
thread_local Input* current=nullptr;
static LRESULT CALLBACK hook(int code,WPARAM wp,LPARAM lp){
    auto p=current;
    if(code!=HC_ACTION||!p)return CallNextHookEx(nullptr,code,wp,lp);
    const auto& k=*reinterpret_cast<KBDLLHOOKSTRUCT*>(lp);
    HWND fg=GetForegroundWindow();
    bool foreground=fg==p->root;
    bool checkHover=false;
    {std::lock_guard lock(p->mutex);checkHover=p->hoverMode&&(p->active||p->swallowUntilUp[k.vkCode<p->swallowUntilUp.size()?k.vkCode:0]);}
    bool over=checkHover?pointerOverRoot(p->root):true;
    bool handled=p->key(k,wp==WM_KEYDOWN||wp==WM_SYSKEYDOWN,wp==WM_KEYUP||wp==WM_SYSKEYUP,foreground,over,fg);
    return handled?1:CallNextHookEx(nullptr,code,wp,lp);
}
}
void* awi_create(HWND owner) noexcept {
    try{
        if(!IsWindow(owner))return nullptr;
        auto p=std::make_unique<winui_input::Input>(owner);std::promise<bool> ready;auto result=ready.get_future();
        p->thread=std::thread([input=p.get(),ready=std::move(ready)]()mutable{
            winui_input::current=input;input->threadId=GetCurrentThreadId();MSG msg{};PeekMessageW(&msg,nullptr,0,0,PM_NOREMOVE);
            HMODULE module=nullptr;
            GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,reinterpret_cast<LPCWSTR>(&winui_input::hook),&module);
            WNDCLASSW wc{};wc.hInstance=module;wc.lpfnWndProc=winui_input::rawProc;wc.lpszClassName=L"Airhand.WinUI.RawInput.v2";
            if(!RegisterClassW(&wc)&&GetLastError()!=ERROR_CLASS_ALREADY_EXISTS){ready.set_value(false);return;}
            input->rawWindow=CreateWindowExW(0,wc.lpszClassName,L"",0,0,0,0,0,HWND_MESSAGE,nullptr,module,input);
            if(!input->rawWindow){ready.set_value(false);return;}
            HHOOK h=SetWindowsHookExW(WH_KEYBOARD_LL,winui_input::hook,module,0);
            ready.set_value(h!=nullptr);if(!h){DestroyWindow(input->rawWindow);return;}
            while(GetMessageW(&msg,nullptr,0,0)>0){
                TranslateMessage(&msg);DispatchMessageW(&msg);
                input->syncRelative();
            }
            {std::lock_guard lock(input->mutex);input->active=false;input->hoverMode=false;input->relativeRequested=false;}
            input->syncRelative();DestroyWindow(input->rawWindow);
            UnhookWindowsHookEx(h);winui_input::current=nullptr;
        });
        if(!result.get()){p->thread.join();return nullptr;}return p.release();
    }catch(...){return nullptr;}
}
unsigned awi_version() noexcept {return 5;}
void awi_release_key(void* handle,unsigned vk) noexcept {
    auto p=static_cast<winui_input::Input*>(handle);if(!p)return;
    std::lock_guard lock(p->mutex);p->releaseKey=vk==VK_INSERT||vk==VK_F12?vk:VK_HOME;
}
void awi_relative(void* handle,bool enabled,int x,int y,int width,int height) noexcept {
    auto p=static_cast<winui_input::Input*>(handle);if(!p)return;
    {std::lock_guard lock(p->mutex);p->relativeRequested=enabled;p->relativeBounds={x,y,x+std::max(0,width),y+std::max(0,height)};}
    if(p->threadId)PostThreadMessageW(p->threadId,WM_APP+17,0,0);
}
void awi_owner(void* handle,bool active,bool hover,bool reset) noexcept {
    auto p=static_cast<winui_input::Input*>(handle);if(!p)return;
    if(active){
        winui_input::Input* prev=winui_input::activeOwner.exchange(p);
        if(prev&&prev!=p){
            bool notifyPrev=false;
            {
                std::lock_guard prevLock(prev->mutex);
                if(prev->active||prev->relativeRequested||prev->hasHeldKeys()){
                    prev->active=false;prev->hoverMode=false;prev->hoverForeground=nullptr;prev->relativeRequested=false;
                    prev->release();notifyPrev=true;
                }
            }
            if(notifyPrev&&prev->threadId)PostThreadMessageW(prev->threadId,WM_APP+17,0,0);
        }
    }
    {
        std::lock_guard lock(p->mutex);
        if(!active){
            bool release=p->active||p->hasHeldKeys();
            p->active=false;p->hoverMode=false;p->hoverForeground=nullptr;
            if(release)p->release();
            if(reset)p->escaped=false;
            winui_input::Input* expected=p;winui_input::activeOwner.compare_exchange_strong(expected,nullptr);
        }else{
            if(reset){
                if(p->escaped&&p->hasHeldKeys())p->release();
                p->escaped=false;
            }
            HWND fg=p->root?GetForegroundWindow():nullptr;
            bool foreground=!p->root||fg==p->root;
            bool over=!p->root||!hover||winui_input::pointerOverRoot(p->root);
            if(!p->escaped&&(hover?over:foreground)){
                p->active=true;
                p->hoverMode=hover;
                p->hoverForeground=fg;
            }else{
                winui_input::Input* expected=p;
                if(!p->active)winui_input::activeOwner.compare_exchange_strong(expected,nullptr);
            }
        }
    }
    if(p->threadId)PostThreadMessageW(p->threadId,WM_APP+17,0,0);
}
bool awi_active(void* handle) noexcept {
    auto p=static_cast<winui_input::Input*>(handle);if(!p)return false;
    std::lock_guard lock(p->mutex);
    HWND fg=p->root?GetForegroundWindow():p->hoverForeground;
    bool foreground=!p->root||fg==p->root;
    bool over=!p->root||!p->hoverMode||winui_input::pointerOverRoot(p->root);
    return p->canOwnLocked(foreground,over,fg);
}
bool awi_pointer_over(void* handle) noexcept {
    auto p=static_cast<winui_input::Input*>(handle);if(!p)return false;
    return !p->root||winui_input::pointerOverRoot(p->root);
}
bool awi_send(void* handle,const char* data,size_t size) noexcept {
    try{auto p=static_cast<winui_input::Input*>(handle);if(!p||!data||!size||size>4096)return false;
        std::string value(data,size);std::lock_guard lock(p->mutex);
        HWND fg=p->root?GetForegroundWindow():p->hoverForeground;
        bool foreground=!p->root||fg==p->root;
        bool over=!p->root||!p->hoverMode||winui_input::pointerOverRoot(p->root);
        if(!p->canOwnLocked(foreground,over,fg))return false;
        // Coalesce only adjacent absolute mouse moves, never button/release edges.
        if(value.rfind("{\"type\":\"mouseMove\"",0)==0&&!p->events.empty()&&p->events.back().rfind("{\"type\":\"mouseMove\"",0)==0)p->events.back()=std::move(value);
        else p->enqueue(std::move(value));p->wake.notify_one();return true;
    }catch(...){return false;}
}
size_t awi_poll(void* handle,char* buffer,size_t capacity) noexcept {
    auto p=static_cast<winui_input::Input*>(handle);if(!p||!buffer)return 0;std::lock_guard lock(p->mutex);
    if(p->events.empty())return 0;const auto& s=p->events.front();if(s.size()>capacity)return s.size();
    size_t n=s.size();memcpy(buffer,s.data(),n);p->events.pop_front();return n;
}
void awi_wait(void* handle,unsigned ms) noexcept {auto p=static_cast<winui_input::Input*>(handle);if(!p)return;std::unique_lock lock(p->mutex);p->wake.wait_for(lock,std::chrono::milliseconds(std::min(ms,200u)),[&]{return !p->events.empty();});}
void awi_close(void* handle) noexcept {auto p=static_cast<winui_input::Input*>(handle);if(!p)return;winui_input::Input* expected=p;winui_input::activeOwner.compare_exchange_strong(expected,nullptr);if(p->threadId)PostThreadMessageW(p->threadId,WM_QUIT,0,0);if(p->thread.joinable())p->thread.join();delete p;}
