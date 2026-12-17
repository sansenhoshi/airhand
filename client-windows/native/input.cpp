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
static std::atomic<Input*> atomicCaptureOwner{nullptr};
static std::atomic<Input*> activeOwner{nullptr};
static LRESULT CALLBACK rawProc(HWND,UINT,WPARAM,LPARAM);
static LRESULT CALLBACK viewportProc(HWND,UINT,WPARAM,LPARAM);
constexpr UINT VIEWPORT_BOUNDS = WM_APP + 24, VIEWPORT_CURSOR = WM_APP + 25, VIEWPORT_RELEASE = WM_APP + 26;
constexpr uint32_t POSSIBLE_REMOTE_MENU = 4;
constexpr uint32_t RELATIVE_CAPTURED = 5, RELATIVE_CAPTURE_RECOVERED = 6;

static RECT relativeAnchor(const RECT& picture) noexcept {
    LONG width = std::min<LONG>(3, picture.right - picture.left);
    LONG height = std::min<LONG>(3, picture.bottom - picture.top);
    LONG left = picture.left + (picture.right - picture.left) / 2 - width / 2;
    LONG top = picture.top + (picture.bottom - picture.top) / 2 - height / 2;
    return {left, top, left + width, top + height};
}
enum class ClipResult { Unchanged, Applied, Recovered, Failed };

static uint32_t relativeCaptureEvent(bool acquiring, ClipResult result) noexcept {
    if (acquiring && result == ClipResult::Applied) return RELATIVE_CAPTURED;
    if (!acquiring && result == ClipResult::Recovered) return RELATIVE_CAPTURE_RECOVERED;
    return 0;
}

struct RelativeClip {
    RECT bounds{};
    bool owned = false;
    ULONGLONG verifiedAt = 0;

    ClipResult ensure(const RECT& expected, decltype(&GetClipCursor) read, decltype(&ClipCursor) apply) noexcept {
        RECT actual{};
        if (!read(&actual)) return ClipResult::Failed;
        bool displaced = owned && !EqualRect(&actual, &bounds);
        if (!displaced && owned && EqualRect(&expected, &bounds)) {
            verifiedAt = GetTickCount64();
            return ClipResult::Unchanged;
        }
        if (!apply(&expected)) return ClipResult::Failed;
        bounds = expected;
        owned = true;
        if (!read(&actual) || !EqualRect(&actual, &expected)) return ClipResult::Failed;
        verifiedAt = GetTickCount64();
        return displaced ? ClipResult::Recovered : ClipResult::Applied;
    }

    void release(decltype(&GetClipCursor) read, decltype(&ClipCursor) apply) noexcept {
        if (!owned) return;
        owned = false;
        verifiedAt = 0;
        RECT actual{};
        if (read(&actual) && EqualRect(&actual, &bounds)) apply(nullptr);
    }
};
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
    HWND viewport=nullptr;
    std::mutex viewportMutex;
    AwiViewportFn viewportFn=nullptr;
    void* viewportContext=nullptr;
    RECT viewportBounds{};
    HCURSOR viewportCursor=nullptr;
    bool viewportVisible=false, viewportTracking=false, viewportCaptured=false;
    bool relativeRequested=false;
    RECT relativeBounds{};
    RelativeClip relativeClip;
    UINT_PTR captureTimer=0;
    std::atomic<bool> fastActive{false}, fastEscaped{false}, fastHoverMode{false}, fastRelative{false};
    std::atomic<bool> cachedForeground{false}, cachedPointerOver{false}, hasWindowState{false};
    std::atomic<uintptr_t> cachedCurrentFg{0}, cachedHoverFg{0};
    std::atomic<unsigned> swallowCount{0};
    std::atomic<uint64_t> coreId{0}, coreWindow{0};
    std::atomic<AwcInputFn> coreInputFn{nullptr};
    AwiLocalFn localFn=nullptr;
    void* localCtx=nullptr;
    void syncRelative();
    void releaseRelativeCaptureLocked() noexcept;
    void raw(LPARAM);
    void syncAtomicsLocked() noexcept {
        fastActive.store(active,std::memory_order_release);
        fastEscaped.store(escaped,std::memory_order_release);
        fastHoverMode.store(hoverMode,std::memory_order_release);
        fastRelative.store(relativeRequested,std::memory_order_release);
        cachedHoverFg.store(reinterpret_cast<uintptr_t>(hoverForeground),std::memory_order_release);
        unsigned sc=0;
        for(bool v:swallowUntilUp)if(v)++sc;
        swallowCount.store(sc,std::memory_order_release);
    }
    bool canOwnFast() const noexcept {
        if(!fastActive.load(std::memory_order_acquire)||fastEscaped.load(std::memory_order_acquire))return false;
        if(Input* owner=activeOwner.load(std::memory_order_acquire);owner&&owner!=this)return false;
        if(!root)return true;
        if(!hasWindowState.load(std::memory_order_acquire))return false;
        bool fg=cachedForeground.load(std::memory_order_acquire);
        if(fastRelative.load(std::memory_order_acquire)||!fastHoverMode.load(std::memory_order_acquire))return fg;
        return cachedPointerOver.load(std::memory_order_acquire)&&
            (fg||cachedCurrentFg.load(std::memory_order_acquire)==cachedHoverFg.load(std::memory_order_acquire));
    }
    bool emitRemote(uint8_t kind,int32_t a,int32_t b,float fx,float fy,const char* code,size_t codeLen,bool possibleMenu=false) noexcept {
        auto fn=coreInputFn.load(std::memory_order_acquire);
        if(!fn)return false;
        uint64_t id=coreId.load(std::memory_order_acquire);
        uint64_t win=coreWindow.load(std::memory_order_acquire);
        if(!id||!win)return true;
        int result=fn(id,win,kind,a,b,fx,fy,reinterpret_cast<const uint8_t*>(code),codeLen);
        if(possibleMenu&&result==0)notifyLocalLocked(POSSIBLE_REMOTE_MENU,nullptr);
        return true;
    }
    void notifyLocalLocked(uint32_t eventCode,const char* fallbackJson) {
        if(localFn)localFn(localCtx,eventCode);
        else if(fallbackJson)enqueue(fallbackJson);
    }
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
        if(dx||dy){
            if(!emitRemote(2,dx,dy,0.f,0.f,nullptr,0))
                enqueue("{\"type\":\"mouseDelta\",\"dx\":"+std::to_string(dx)+",\"dy\":"+std::to_string(dy)+"}");
        }
    }
    void rawMouse(const RAWMOUSE& mouse, bool foreground) {
        // Absolute HID samples (e.g. a tablet alongside a mouse) are not
        // deltas and tell us nothing about the relative device's availability.
        if(mouse.usFlags & MOUSE_MOVE_ABSOLUTE)return;
        delta(mouse.lLastX,mouse.lLastY,foreground);
    }
    void relativeFailedLocked() {
        relativeRequested=false;syncAtomicsLocked();
        notifyLocalLocked(2,"{\"type\":\"localRelativeError\"}");
    }
    explicit Input(HWND owner):root(owner){}
    void viewportEvent(unsigned code, int x=0, int y=0, int buttons=0, int data=0) noexcept {
        std::lock_guard lock(viewportMutex);
        if (viewportVisible && viewportFn) viewportFn(viewportContext, code, x, y, buttons, data);
    }
    void enqueue(std::string value) {
        if(events.size()>=256){events.clear();events.push_back("{\"type\":\"releaseAll\"}");active=false;hoverMode=false;escaped=true;syncAtomicsLocked();}
        else events.push_back(std::move(value));
        wake.notify_one();
    }
    void release() {
        held.fill(false);
        if(!emitRemote(6,0,0,0.f,0.f,nullptr,0)){
            if(events.empty()||events.back()!="{\"type\":\"releaseAll\"}")enqueue("{\"type\":\"releaseAll\"}");
        }
    }
    bool key(const KBDLLHOOKSTRUCT& key, bool down, bool up, bool foreground, bool pointerOver=true, HWND currentForeground=nullptr) {
        std::lock_guard lock(mutex);
        if(key.dwExtraInfo==AIRHAND_INJECTED || key.vkCode>=held.size() || (!down&&!up))return false;
        if(!contextAllowedLocked(foreground,pointerOver,currentForeground)){
            if(up){swallowUntilUp[key.vkCode]=false;syncAtomicsLocked();}
            if(active){
                active=false;hoverMode=false;release();syncAtomicsLocked();
                Input* expected=this;activeOwner.compare_exchange_strong(expected,nullptr);
                if(localFn)localFn(localCtx,3);
            }
            return false;
        }
        if(swallowUntilUp[key.vkCode]){
            if(up){swallowUntilUp[key.vkCode]=false;syncAtomicsLocked();}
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
            active=false;escaped=true;release();syncAtomicsLocked();
            Input* expected=this;activeOwner.compare_exchange_strong(expected,nullptr);
            notifyLocalLocked(1,"{\"type\":\"localRelease\"}");return true;
        }
        if(up&&!held[key.vkCode])return false;
        bool possibleMenu = relativeRequested && down && !held[key.vkCode] &&
            (key.vkCode == VK_ESCAPE || key.vkCode == VK_LWIN || key.vkCode == VK_RWIN);
        held[key.vkCode]=down;
        if(!emitRemote(5,0,down?1:0,0.f,0.f,physical.data(),physical.size(),possibleMenu))
            enqueue("{\"type\":\"key\",\"code\":\""+physical+"\",\"down\":"+(down?"true":"false")+"}");
        return true;
    }
};
void Input::releaseRelativeCaptureLocked() noexcept {
    if (captureOwner != this) return;
    RAWINPUTDEVICE device{1, 2, RIDEV_REMOVE, nullptr};
    RegisterRawInputDevices(&device, 1, sizeof(device));
    relativeClip.release(GetClipCursor, ClipCursor);
    captureOwner = nullptr;
    atomicCaptureOwner.store(nullptr, std::memory_order_release);
}

void Input::syncRelative() {
    std::lock_guard lock(mutex);
    std::lock_guard capture(captureMutex);
    HWND fg=GetForegroundWindow();
    bool foreground=fg==root;
    bool over=active&&hoverMode?pointerOverRoot(root):cachedPointerOver.load(std::memory_order_acquire);
    cachedCurrentFg.store(reinterpret_cast<uintptr_t>(fg),std::memory_order_release);
    cachedForeground.store(foreground,std::memory_order_release);
    if(active&&hoverMode)cachedPointerOver.store(over,std::memory_order_release);
    if(active&&!contextAllowedLocked(foreground,active&&hoverMode?over:true,fg)){
        active=false;hoverMode=false;release();syncAtomicsLocked();
        Input* expected=this;activeOwner.compare_exchange_strong(expected,nullptr);
        if(localFn)localFn(localCtx,3);
    }
    bool wanted=relativeRequested&&active&&!escaped&&foreground&&!IsIconic(root)&&IsWindowVisible(root)&&relativeBounds.right>relativeBounds.left&&relativeBounds.bottom>relativeBounds.top;
    if (wanted) {
        const bool acquiring = captureOwner != this;
        if (acquiring) {
            if (captureOwner) captureOwner->releaseRelativeCaptureLocked();
            RAWINPUTDEVICE device{1, 2, RIDEV_INPUTSINK, rawWindow};
            if (RegisterRawInputDevices(&device, 1, sizeof(device))) captureOwner = this;
        }
        if (captureOwner == this) {
            RECT expected = relativeAnchor(relativeBounds);
            ULONGLONG now = GetTickCount64();
            const bool boundsChanged = !relativeClip.owned || !EqualRect(&relativeClip.bounds, &expected);
            const bool verifyDue = now - relativeClip.verifiedAt >= 50;
            ClipResult result = boundsChanged || verifyDue
                ? relativeClip.ensure(expected, GetClipCursor, ClipCursor)
                : ClipResult::Unchanged;
            if (result == ClipResult::Failed) {
                releaseRelativeCaptureLocked();
                relativeFailedLocked();
            } else if (GetForegroundWindow() != root) {
                releaseRelativeCaptureLocked();
            } else {
                atomicCaptureOwner.store(this, std::memory_order_release);
                if (uint32_t event = relativeCaptureEvent(acquiring, result)) notifyLocalLocked(event, nullptr);
            }
        } else {
            relativeFailedLocked();
        }
    } else {
        releaseRelativeCaptureLocked();
    }
    syncAtomicsLocked();
    bool needGuard=(wanted&&relativeRequested)||(active&&hoverMode);
    if(needGuard&&!captureTimer)captureTimer=SetTimer(nullptr,0,50,nullptr);
    else if(!needGuard&&captureTimer){KillTimer(nullptr,captureTimer);captureTimer=0;}
}
void Input::raw(LPARAM packet) {
    syncRelative();
    if (atomicCaptureOwner.load(std::memory_order_acquire) != this || GetForegroundWindow() != root) return;
    UINT size=0;if(GetRawInputData(reinterpret_cast<HRAWINPUT>(packet),RID_INPUT,nullptr,&size,sizeof(RAWINPUTHEADER))!=0||size<sizeof(RAWINPUTHEADER)||size>65536)return;
    std::vector<BYTE> data(size);if(GetRawInputData(reinterpret_cast<HRAWINPUT>(packet),RID_INPUT,data.data(),&size,sizeof(RAWINPUTHEADER))!=size)return;
    auto* input=reinterpret_cast<const RAWINPUT*>(data.data());if(input->header.dwType!=RIM_TYPEMOUSE||size<sizeof(RAWINPUT))return;
    rawMouse(input->data.mouse,GetForegroundWindow()==root);
}
static LRESULT CALLBACK rawProc(HWND hwnd,UINT msg,WPARAM wp,LPARAM lp){
    auto* input=reinterpret_cast<Input*>(GetWindowLongPtrW(hwnd,GWLP_USERDATA));
    if(msg==WM_NCCREATE){input=static_cast<Input*>(reinterpret_cast<CREATESTRUCTW*>(lp)->lpCreateParams);SetWindowLongPtrW(hwnd,GWLP_USERDATA,reinterpret_cast<LONG_PTR>(input));}
    if(msg==WM_INPUT&&input)input->raw(lp);
    return DefWindowProcW(hwnd,msg,wp,lp);
}
static int viewportButtons(WPARAM keys) noexcept {
    return ((keys & MK_LBUTTON) ? 1 : 0) | ((keys & MK_RBUTTON) ? 2 : 0) |
           ((keys & MK_MBUTTON) ? 4 : 0) | ((keys & MK_XBUTTON1) ? 8 : 0) |
           ((keys & MK_XBUTTON2) ? 16 : 0);
}
static void releaseViewportCapture(Input& input) {
    input.viewportCaptured = false;
    if (GetCapture() == input.viewport) ReleaseCapture();
}
static LRESULT CALLBACK viewportProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    auto input = reinterpret_cast<Input*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (msg == WM_NCCREATE) {
        input = static_cast<Input*>(reinterpret_cast<CREATESTRUCTW*>(lp)->lpCreateParams);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(input));
    }
    if (!input) return DefWindowProcW(hwnd, msg, wp, lp);
    auto applyCursor = [&] {
        HCURSOR cursor;
        { std::lock_guard lock(input->viewportMutex); cursor = input->viewportCursor; }
        SetCursor(cursor ? cursor : LoadCursorW(nullptr, IDC_ARROW));
    };
    auto point = [&] { return POINT{short(LOWORD(lp)), short(HIWORD(lp))}; };
    switch (msg) {
    case VIEWPORT_BOUNDS: {
        RECT bounds;
        bool visible;
        {
            std::lock_guard lock(input->viewportMutex);
            bounds = input->viewportBounds;
            visible = input->viewportVisible;
        }
        if (!visible) {
            releaseViewportCapture(*input);
            input->viewportTracking = false;
            ShowWindow(hwnd, SW_HIDE);
        } else SetWindowPos(hwnd, HWND_TOP, bounds.left, bounds.top, bounds.right, bounds.bottom,
                            SWP_NOACTIVATE | SWP_SHOWWINDOW);
        return 0;
    }
    case VIEWPORT_CURSOR: {
        POINT screen{};
        if (GetCursorPos(&screen) && (GetCapture() == hwnd || WindowFromPoint(screen) == hwnd))
            applyCursor();
        return 0;
    }
    case VIEWPORT_RELEASE:
        releaseViewportCapture(*input);
        return 0;
    case WM_ERASEBKGND:
        return TRUE;
    case WM_SETCURSOR:
        if (LOWORD(lp) == HTCLIENT) { applyCursor(); return TRUE; }
        break;
    case WM_MOUSEMOVE: {
        POINT pos = point();
        if (!input->viewportTracking) {
            TRACKMOUSEEVENT track{sizeof(track), TME_LEAVE, hwnd, 0};
            input->viewportTracking = TrackMouseEvent(&track) != FALSE;
        }
        // Raw Input on this same thread already forwards the high-rate relative path.
        // Win32 moves while locked merely reflect the clipped local cursor.
        if (!input->fastRelative.load(std::memory_order_acquire))
            input->viewportEvent(1, pos.x, pos.y, viewportButtons(wp));
        return 0;
    }
    case WM_MOUSELEAVE:
        input->viewportTracking = false;
        input->viewportEvent(2);
        return 0;
    case WM_LBUTTONDOWN: case WM_RBUTTONDOWN: case WM_MBUTTONDOWN: case WM_XBUTTONDOWN:
    case WM_LBUTTONUP: case WM_RBUTTONUP: case WM_MBUTTONUP: case WM_XBUTTONUP: {
        bool pressed = msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN || msg == WM_XBUTTONDOWN;
        int buttons = viewportButtons(wp);
        if (pressed && !input->viewportCaptured) {
            SetCapture(hwnd);
            input->viewportCaptured = GetCapture() == hwnd;
        }
        POINT pos = point();
        input->viewportEvent(pressed ? 3 : 4, pos.x, pos.y, buttons);
        if (!buttons) releaseViewportCapture(*input);
        return msg == WM_XBUTTONDOWN || msg == WM_XBUTTONUP ? TRUE : 0;
    }
    case WM_MOUSEWHEEL: case WM_MOUSEHWHEEL: {
        POINT pos = point();
        ScreenToClient(hwnd, &pos);
        input->viewportEvent(msg == WM_MOUSEWHEEL ? 5 : 6, pos.x, pos.y, 0, short(HIWORD(wp)));
        return 0;
    }
    case WM_CAPTURECHANGED:
        if (input->viewportCaptured) {
            input->viewportCaptured = false;
            input->viewportEvent(7);
        }
        return 0;
    case WM_CANCELMODE:
        if (input->viewportCaptured) input->viewportEvent(7);
        releaseViewportCapture(*input);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}
thread_local Input* current=nullptr;
static LRESULT CALLBACK hook(int code,WPARAM wp,LPARAM lp){
    auto p=current;
    if(code!=HC_ACTION||!p)return CallNextHookEx(nullptr,code,wp,lp);
    const auto& k=*reinterpret_cast<KBDLLHOOKSTRUCT*>(lp);
    if(k.dwExtraInfo==AIRHAND_INJECTED)return CallNextHookEx(nullptr,code,wp,lp);
    if(!p->fastActive.load(std::memory_order_acquire)&&
       p->swallowCount.load(std::memory_order_acquire)==0&&
       atomicCaptureOwner.load(std::memory_order_acquire)!=p){
        return CallNextHookEx(nullptr,code,wp,lp);
    }
    HWND fg=GetForegroundWindow();
    bool foreground=fg==p->root;
    p->cachedCurrentFg.store(reinterpret_cast<uintptr_t>(fg),std::memory_order_release);
    p->cachedForeground.store(foreground,std::memory_order_release);
    bool over=true;
    if(p->fastHoverMode.load(std::memory_order_acquire)){
        over=p->hasWindowState.load(std::memory_order_acquire)
            ?p->cachedPointerOver.load(std::memory_order_acquire)
            :pointerOverRoot(p->root);
    }
    bool handled=p->key(k,wp==WM_KEYDOWN||wp==WM_SYSKEYDOWN,wp==WM_KEYUP||wp==WM_SYSKEYUP,foreground,over,fg);
    if ((!foreground || !p->fastActive.load(std::memory_order_acquire)) &&
        atomicCaptureOwner.load(std::memory_order_acquire) == p) {
        std::lock_guard capture(captureMutex);
        p->releaseRelativeCaptureLocked();
    }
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
            if(!h){ready.set_value(false);DestroyWindow(input->rawWindow);return;}
            // Creation can send messages to the UI parent, so signal readiness before
            // creating the child. The managed stats tick discovers it when available.
            ready.set_value(true);
            if (input->root) {
                wc.lpfnWndProc=winui_input::viewportProc; wc.lpszClassName=L"Airhand.WinUI.VideoViewport";
                if (RegisterClassW(&wc) || GetLastError()==ERROR_CLASS_ALREADY_EXISTS) {
                    HWND viewport = CreateWindowExW(WS_EX_NOPARENTNOTIFY, wc.lpszClassName, L"",
                        WS_CHILD | WS_CLIPSIBLINGS, 0, 0, 1, 1, input->root, nullptr, module, input);
                    std::lock_guard lock(input->viewportMutex);
                    input->viewport = viewport;
                }
            }
            while(GetMessageW(&msg,nullptr,0,0)>0){
                TranslateMessage(&msg);DispatchMessageW(&msg);
                if (msg.message != WM_INPUT || msg.hwnd != input->rawWindow) input->syncRelative();
            }
            {std::lock_guard lock(input->mutex);input->active=false;input->hoverMode=false;input->relativeRequested=false;input->syncAtomicsLocked();}
            input->syncRelative();
            if (input->viewport) DestroyWindow(input->viewport);
            DestroyWindow(input->rawWindow);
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
    {std::lock_guard lock(p->mutex);p->relativeRequested=enabled;p->relativeBounds={x,y,x+std::max(0,width),y+std::max(0,height)};p->syncAtomicsLocked();}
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
                    prev->release();prev->syncAtomicsLocked();notifyPrev=true;
                    if(prev->localFn)prev->localFn(prev->localCtx,3);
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
            p->syncAtomicsLocked();
            winui_input::Input* expected=p;winui_input::activeOwner.compare_exchange_strong(expected,nullptr);
        }else{
            if(reset){
                if(p->escaped&&p->hasHeldKeys())p->release();
                p->escaped=false;
            }
            HWND fg=p->root?GetForegroundWindow():nullptr;
            bool foreground=!p->root||fg==p->root;
            bool over=!p->root||!hover||(p->hasWindowState.load(std::memory_order_acquire)?p->cachedPointerOver.load(std::memory_order_acquire):winui_input::pointerOverRoot(p->root));
            if(p->root){
                p->cachedCurrentFg.store(reinterpret_cast<uintptr_t>(fg),std::memory_order_release);
                p->cachedForeground.store(foreground,std::memory_order_release);
            }
            if(!p->escaped&&(hover?over:foreground)){
                p->active=true;
                p->hoverMode=hover;
                p->hoverForeground=fg;
            }else{
                winui_input::Input* expected=p;
                if(!p->active)winui_input::activeOwner.compare_exchange_strong(expected,nullptr);
            }
            p->syncAtomicsLocked();
        }
    }
    if(p->threadId)PostThreadMessageW(p->threadId,WM_APP+17,0,0);
}
bool awi_active(void* handle) noexcept {
    auto p=static_cast<winui_input::Input*>(handle);if(!p)return false;
    if(p->root&&p->hasWindowState.load(std::memory_order_acquire))return p->canOwnFast();
    std::lock_guard lock(p->mutex);
    HWND fg=p->root?GetForegroundWindow():p->hoverForeground;
    bool foreground=!p->root||fg==p->root;
    bool over=!p->root||!p->hoverMode||winui_input::pointerOverRoot(p->root);
    return p->canOwnLocked(foreground,over,fg);
}
bool awi_pointer_over(void* handle) noexcept {
    auto p=static_cast<winui_input::Input*>(handle);if(!p)return false;
    bool over=!p->root||winui_input::pointerOverRoot(p->root);
    if(p->root)p->cachedPointerOver.store(over,std::memory_order_release);
    return over;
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
void awi_bind_core(void* handle,uint64_t coreId,uint64_t window,AwcInputFn inputFn,AwiLocalFn localFn,void* localCtx) noexcept {
    auto p=static_cast<winui_input::Input*>(handle);if(!p)return;
    std::lock_guard lock(p->mutex);
    p->coreId.store(coreId,std::memory_order_release);
    p->coreWindow.store(window,std::memory_order_release);
    p->coreInputFn.store(inputFn,std::memory_order_release);
    p->localFn=localFn;
    p->localCtx=localCtx;
}
void awi_window_state(void* handle,bool foreground,bool pointerOver) noexcept {
    auto p=static_cast<winui_input::Input*>(handle);if(!p)return;
    HWND fg=foreground&&p->root?p->root:(p->root?GetForegroundWindow():nullptr);
    bool actualFg=!p->root||foreground||fg==p->root;
    p->cachedCurrentFg.store(reinterpret_cast<uintptr_t>(fg),std::memory_order_release);
    p->cachedForeground.store(actualFg,std::memory_order_release);
    p->cachedPointerOver.store(pointerOver,std::memory_order_release);
    p->hasWindowState.store(true,std::memory_order_release);
}
bool awi_input(void* handle,uint8_t kind,int32_t a,int32_t b,float fx,float fy,const char* code,size_t codeLen) noexcept {
    auto p=static_cast<winui_input::Input*>(handle);if(!p)return false;
    // kind == 107 is forced Touch cancel during ReleaseInput teardown before ownership drops.
    if(kind==107)return p->emitRemote(7,a,b,fx,fy,nullptr,0);
    if(kind==1&&p->fastRelative.load(std::memory_order_acquire))return false;
    bool active=(p->root&&p->hasWindowState.load(std::memory_order_acquire))?p->canOwnFast():awi_active(handle);
    if(!active)return false;
    return p->emitRemote(kind,a,b,fx,fy,code,codeLen);
}
HWND awi_viewport(void* handle, AwiViewportFn callback, void* context) noexcept {
    auto p = static_cast<winui_input::Input*>(handle);
    if (!p) return nullptr;
    std::lock_guard lock(p->viewportMutex);
    p->viewportFn = callback;
    p->viewportContext = context;
    return p->viewport;
}
void awi_viewport_bounds(void* handle, bool visible, int x, int y, int width, int height) noexcept {
    auto p = static_cast<winui_input::Input*>(handle);
    if (!p) return;
    std::lock_guard lock(p->viewportMutex);
    if (!p->viewport) return;
    RECT bounds{x, y, width, height};
    if (p->viewportVisible == visible && EqualRect(&p->viewportBounds, &bounds)) return;
    p->viewportVisible = visible;
    p->viewportBounds = bounds;
    PostMessageW(p->viewport, winui_input::VIEWPORT_BOUNDS, 0, 0);
}
void awi_viewport_cursor(void* handle, HCURSOR cursor) noexcept {
    auto p = static_cast<winui_input::Input*>(handle);
    if (!p) return;
    std::lock_guard lock(p->viewportMutex);
    if (!p->viewport || p->viewportCursor == cursor) return;
    p->viewportCursor = cursor;
    PostMessageW(p->viewport, winui_input::VIEWPORT_CURSOR, 0, 0);
}
void awi_viewport_release(void* handle) noexcept {
    auto p = static_cast<winui_input::Input*>(handle);
    if (!p) return;
    std::lock_guard lock(p->viewportMutex);
    if (p->viewport) PostMessageW(p->viewport, winui_input::VIEWPORT_RELEASE, 0, 0);
}
