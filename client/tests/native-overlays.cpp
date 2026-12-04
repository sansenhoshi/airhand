// GDI-region regression only: no windows, input hooks or clipboard access.
#include "../src-tauri/src/native/viewer.cpp"

static void require(bool ok, const char* message) {
    if (!ok) { fprintf(stderr, "%s\n", message); exit(1); }
}
int main() {
    const RECT video{40, 60, 1640, 960};
    for (LONG scale = 1; scale <= 2; ++scale) {
        NativeHole popup{240,260,240+340*scale,260+200*scale,{12*scale,12*scale,12*scale,12*scale}};
        HRGN region = overlayRegion(popup, video);
        const LONG left = popup.left-video.left, top = popup.top-video.top;
        const LONG right = popup.right-video.left, bottom = popup.bottom-video.top;
        require(PtInRegion(region,left+30,top+30), "popup interior must expose WebView controls");
        require(!PtInRegion(region,left-2,top+40), "left gutter must retain native video");
        require(!PtInRegion(region,right+2,top+40), "right gutter must retain native video");
        require(!PtInRegion(region,left+40,bottom+2), "bottom gutter must retain native video");
        require(!PtInRegion(region,left+1,top+1), "rounded top corner must retain native video");
        require(!PtInRegion(region,right-2,bottom-2), "rounded bottom corner must retain native video");
        require(PtInRegion(region,(left+right)/2,top+1), "top border midpoint must expose the popup");
        DeleteObject(region);
    }
    const NativeHole recall{240,60,360,88,{0,0,8,8}};
    HRGN region = overlayRegion(recall,video);
    require(PtInRegion(region,201,1), "square recall top corner must expose the button");
    require(!PtInRegion(region,201,26), "rounded recall bottom corner must retain video");
    DeleteObject(region);
    puts("native popup regions: exact bounds, no gutters, rounded corners and asymmetric recall passed");
}
