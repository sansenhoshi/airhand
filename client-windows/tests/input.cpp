#include "../../client/src-tauri/src/native/viewer.cpp"
#define AVW_BUILD
#include "../native/input.cpp"
#include <cassert>
// Render actual HCURSORs on a memory DC; never move, replace, or inject the user's pointer.
static void cursorRasterTest() {
    BYTE none[4]{};
    HCURSOR hidden = awi_cursor_create(none, sizeof(none), 1, 1, 0, 0, 1);
    BYTE pixels[4*4*4]{};
    for (size_t i=0;i<sizeof(pixels);i+=4) { pixels[i]=0xff; pixels[i+3]=0xff; }
    HCURSOR remote = awi_cursor_create(pixels, sizeof(pixels), 4, 4, 1, 2, 1);
    assert(hidden && remote && !awi_cursor_create(pixels, 1, 4, 4, 1, 2, 1));
    ICONINFO icon{}; assert(GetIconInfo(remote, &icon));
    assert(!icon.fIcon && icon.xHotspot==1 && icon.yHotspot==2);
    DeleteObject(icon.hbmColor); DeleteObject(icon.hbmMask);
    HDC dc=CreateCompatibleDC(nullptr);
    BITMAPINFO info{}; info.bmiHeader.biSize=sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biPlanes=1; info.bmiHeader.biBitCount=32; info.bmiHeader.biWidth=8; info.bmiHeader.biHeight=-8;
    void* bits=nullptr; HBITMAP target=CreateDIBSection(dc,&info,DIB_RGB_COLORS,&bits,nullptr,0);
    assert(dc && target && bits); auto previous=SelectObject(dc,target);
    for (DWORD backdrop : {DWORD(0x123456), DWORD(0xf0e0d0)}) {
        auto data=static_cast<DWORD*>(bits); std::fill_n(data,64,backdrop);
        assert(DrawIconEx(dc,2,2,hidden,4,4,0,nullptr,DI_NORMAL)); GdiFlush();
        assert(std::all_of(data,data+64,[=](DWORD pixel){ return (pixel & 0xffffff)==backdrop; }));
        assert(DrawIconEx(dc,2,2,remote,4,4,0,nullptr,DI_NORMAL)); GdiFlush();
        unsigned painted=0; for(unsigned i=0;i<64;++i) if((data[i]&0xffffff)!=backdrop) ++painted;
        assert(painted==16 && (data[2*8+2]&0xffffff)==0xff0000);
    }
    SelectObject(dc,previous); DeleteObject(target); DeleteDC(dc); DestroyCursor(remote); DestroyCursor(hidden);
    using SetCursorCreationScaling = UINT(WINAPI*)(UINT);
    HMODULE user32 = GetModuleHandleW(L"user32.dll");
    auto setScaling = user32 ? reinterpret_cast<SetCursorCreationScaling>(GetProcAddress(user32, "SetThreadCursorCreationScaling")) : nullptr;
    if (setScaling) setScaling(2 /* CURSOR_CREATION_SCALING_DEFAULT */);
    HCURSOR upscaled = awi_cursor_create(pixels, sizeof(pixels), 4, 4, 1, 2, 3.0);
    assert(upscaled);
    if (setScaling) assert(setScaling(2) == 2); // Thread cursor scaling mode must be restored after creation.
    ICONINFO upIcon{}; assert(GetIconInfo(upscaled, &upIcon));
    BITMAP upBmp{}; assert(GetObjectW(upIcon.hbmColor, sizeof(upBmp), &upBmp) == sizeof(upBmp));
    assert(upBmp.bmWidth == 12 && upBmp.bmHeight == 12 && upIcon.xHotspot == 3 && upIcon.yHotspot == 6);
    DeleteObject(upIcon.hbmColor); DeleteObject(upIcon.hbmMask); DestroyCursor(upscaled);
    std::puts("Win32 HCURSOR: transparent cursor changed zero pixels on two backdrops; peer RGBA cursor, >2x scaling, and thread DPI state verified");
}
int main(){
    assert(awi_version() == 5);
    cursorRasterTest();
    winui_input::Input p(nullptr);p.active=true;
    KBDLLHOOKSTRUCT key{};key.vkCode=VK_LCONTROL;key.scanCode=0x1d;
    assert(p.key(key,true,false,true));assert(p.held[VK_LCONTROL]);
    assert(!p.key(key,false,true,false));assert(!p.active);assert(!p.held[VK_LCONTROL]);
    assert(p.events.back()=="{\"type\":\"releaseAll\"}");
    p.active=true;key.vkCode=VK_ESCAPE;key.scanCode=1;assert(p.key(key,true,false,true));
    assert(p.key(key,true,false,true));assert(p.key(key,false,true,true));assert(p.active);
    assert(p.events.back()=="{\"type\":\"key\",\"code\":\"Escape\",\"down\":false}");
    auto press=[&](DWORD vk,bool down){KBDLLHOOKSTRUCT k{};k.vkCode=vk;return p.key(k,down,!down,true);};
    for(DWORD trigger:{VK_HOME,VK_INSERT,VK_F12}){
        p.events.clear();p.active=true;p.escaped=false;awi_release_key(&p,trigger);
        assert(press(VK_LCONTROL,true)&&press(VK_RMENU,true));
        if(trigger!=VK_HOME){assert(press(VK_HOME,true)&&press(VK_HOME,false));assert(p.active);}
        size_t count=p.events.size();
        assert(press(trigger,true)&&p.events.size()==count+2&&!p.active&&p.escaped);
        assert(p.events[count]=="{\"type\":\"releaseAll\"}"&&p.events.back()=="{\"type\":\"localRelease\"}");
        assert(press(trigger,true)&&press(trigger,false)&&press(VK_LCONTROL,false)&&press(VK_RMENU,false));
        assert(p.events.size()==count+2&&!p.held[VK_LCONTROL]&&!p.held[VK_RMENU]);
        assert(!press(trigger,true)); // subsequent local key is not intercepted
    }
    p.active=true;p.escaped=false;key.dwExtraInfo=AIRHAND_INJECTED;assert(!p.key(key,true,false,true));
    key.dwExtraInfo=0;key.vkCode=VK_RMENU;key.flags=LLKHF_EXTENDED;key.scanCode=0x38;
    assert(p.key(key,true,false,true));assert(p.events.back().find("AltRight")!=std::string::npos);
    p.events.clear();for(int i=0;i<300;++i)p.enqueue("{\"type\":\"key\"}");assert(p.escaped&&!p.active);assert(p.events.size()<256);
    p.events.clear();p.active=true;p.escaped=false;p.relativeRequested=true;
    p.delta(12,-7,true);assert(p.events.size()==1&&p.events.back()=="{\"type\":\"mouseDelta\",\"dx\":12,\"dy\":-7}");
    p.delta(0,0,true);p.delta(99,99,false);assert(p.events.size()==1);
    p.active=false;p.delta(99,99,true);assert(p.events.size()==1);
    p.active=true;p.escaped=true;p.delta(99,99,true);assert(p.events.size()==1);
    p.escaped=false;p.relativeRequested=false;p.delta(99,99,true);assert(p.events.size()==1);
    p.events.clear();p.relativeRequested=true;p.unsupportedRelative(false);assert(p.events.empty()&&p.relativeRequested);
    p.unsupportedRelative(true);assert(!p.relativeRequested&&p.events.back()=="{\"type\":\"localRelativeError\"}");

    // Hover-grab without stealing Win32 foreground: operates remote while pointer is over root,
    // releases immediately when pointer leaves or another local foreground window pops up.
    HWND localAppA = reinterpret_cast<HWND>(static_cast<uintptr_t>(0x1001));
    HWND localAppB = reinterpret_cast<HWND>(static_cast<uintptr_t>(0x1002));
    awi_owner(&p, false, false, true);
    p.events.clear();
    awi_owner(&p, true, true, false);
    p.hoverForeground = localAppA;
    assert(awi_active(&p));
    const char move1[] = "{\"type\":\"mouseMove\",\"x\":0.25,\"y\":0.5,\"stream\":0}";
    const char move2[] = "{\"type\":\"mouseMove\",\"x\":0.75,\"y\":0.5,\"stream\":0}";
    assert(awi_send(&p, move1, sizeof(move1) - 1) && awi_send(&p, move2, sizeof(move2) - 1));
    assert(p.events.size() == 1 && p.events.back() == move2);
    KBDLLHOOKSTRUCT aKey{}; aKey.vkCode = 'A'; aKey.scanCode = 0x1e;
    assert(p.key(aKey, true, false, false, true, localAppA) && p.held['A']);
    // Pointer slipped outside window before UI PointerExited: immediate local pass-through + releaseAll.
    assert(!p.key(aKey, false, true, false, false, localAppA) && !p.active && !p.held['A']);
    assert(p.events.back() == "{\"type\":\"releaseAll\"}");

    // Stationary mouse on remote window while a new local popup steals foreground on main screen:
    awi_owner(&p, true, true, false);
    p.hoverForeground = localAppA;
    assert(p.key(aKey, true, false, false, true, localAppA));
    assert(!p.key(aKey, false, true, false, true, localAppB) && !p.active && !p.held['A']);

    // Escape chord in hover mode blocks hover re-acquire until pointer leaves (reset=true).
    p.events.clear();
    awi_owner(&p, true, true, false);
    p.hoverForeground = localAppA;
    awi_release_key(&p, VK_HOME);
    KBDLLHOOKSTRUCT ctrlKey{}; ctrlKey.vkCode = VK_LCONTROL;
    KBDLLHOOKSTRUCT altKey{}; altKey.vkCode = VK_LMENU;
    KBDLLHOOKSTRUCT homeKey{}; homeKey.vkCode = VK_HOME;
    assert(p.key(ctrlKey, true, false, false, true, localAppA));
    assert(p.key(altKey, true, false, false, true, localAppA));
    assert(p.key(homeKey, true, false, false, true, localAppA) && !p.active && p.escaped);
    assert(p.key(homeKey, false, true, false, true, localAppA));
    assert(p.key(altKey, false, true, false, true, localAppA));
    assert(p.key(ctrlKey, false, true, false, true, localAppA));
    awi_owner(&p, true, true, false);
    assert(!awi_active(&p)); // hover blocked while still escaped inside window
    awi_owner(&p, false, false, true); // pointer exited window -> resets escape
    awi_owner(&p, true, true, false);
    assert(awi_active(&p));

    // Drag-release outside preserves causal button-up before releaseAll and avoids duplicate releaseAll spam.
    p.events.clear();
    const char upEvent[] = "{\"type\":\"mouseButton\",\"button\":\"left\",\"down\":false}";
    assert(awi_send(&p, upEvent, sizeof(upEvent) - 1));
    awi_owner(&p, false, false, true);
    assert(p.events.size() == 2 && p.events.front() == upEvent && p.events.back() == "{\"type\":\"releaseAll\"}");
    awi_owner(&p, false, false, false);
    assert(p.events.size() == 2);

    // Multi-window atomic handoff: sliding from session A directly into session B releases session A.
    winui_input::Input q(nullptr);
    p.events.clear(); q.events.clear();
    awi_owner(&p, true, true, true);
    p.hoverForeground = localAppA;
    assert(p.key(aKey, true, false, false, true, localAppA) && p.held['A']);
    awi_owner(&q, true, true, true);
    assert(!awi_active(&p) && !p.held['A'] && p.events.back() == "{\"type\":\"releaseAll\"}");
    assert(awi_active(&q));
    awi_owner(&q, false, false, true);

    std::puts("session-owned shortcuts, Esc passthrough, hover grab/release, multi-window handoff, physical keys, overflow and relative delta passed (no OS input injected)");
}
