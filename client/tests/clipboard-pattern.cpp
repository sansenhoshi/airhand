#define NOMINMAX
#include <windows.h>
static LRESULT CALLBACK proc(HWND h,UINT m,WPARAM w,LPARAM l) {
    if(m==WM_PAINT) {
        PAINTSTRUCT p{};HDC dc=BeginPaint(h,&p);RECT r{};GetClientRect(h,&r);
        HBRUSH background=CreateSolidBrush(RGB(240,244,248));FillRect(dc,&r,background);DeleteObject(background);
        const COLORREF colors[]={RGB(220,48,60),RGB(36,156,96),RGB(44,108,216),RGB(244,188,36)};
        for(int i=0;i<4;i++){RECT box{120+i*220,180,320+i*220,500};HBRUSH b=CreateSolidBrush(colors[i]);FillRect(dc,&box,b);DeleteObject(b);}
        SetBkMode(dc,TRANSPARENT);SetTextColor(dc,RGB(20,28,40));
        RECT title{120,75,r.right-80,160};DrawTextW(dc,L"AIRHAND CLIPBOARD TEST - SYNTHETIC IMAGE",-1,&title,DT_LEFT|DT_VCENTER|DT_SINGLELINE);
        RECT note{120,530,r.right-80,610};DrawTextW(dc,L"Only capture the color patches. No private content.",-1,&note,DT_LEFT|DT_VCENTER|DT_SINGLELINE);
        EndPaint(h,&p);return 0;
    }
    if(m==WM_CLOSE){DestroyWindow(h);return 0;}
    if(m==WM_DESTROY){PostQuitMessage(0);return 0;}
    return DefWindowProcW(h,m,w,l);
}
int WINAPI wWinMain(HINSTANCE module,HINSTANCE,LPWSTR,int) {
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    WNDCLASSW c{};c.lpfnWndProc=proc;c.hInstance=module;c.lpszClassName=L"Airhand.Clipboard.Pattern";c.hCursor=LoadCursorW(nullptr,IDC_ARROW);RegisterClassW(&c);
    HWND h=CreateWindowW(c.lpszClassName,L"Airhand Clipboard Test Pattern",WS_OVERLAPPEDWINDOW,CW_USEDEFAULT,CW_USEDEFAULT,1200,800,nullptr,nullptr,module,nullptr);
    if(!h)return 1;ShowWindow(h,SW_MAXIMIZE);MSG m{};while(GetMessageW(&m,nullptr,0,0)>0){TranslateMessage(&m);DispatchMessageW(&m);}return 0;
}
