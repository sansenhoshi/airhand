import type { NativeSurface } from "./api";

export type Box = { left: number; top: number; right: number; bottom: number };
/** CSS corner radii, clockwise from top left. */
export type OverlayBox = Box & { radii?: [number, number, number, number] };

/** Keep the HWND no larger than the visible canvas. Zoom and scrolling use a source crop. */
export function nativeSurface(stream: number, canvas: Box, viewport: Box, overlays: OverlayBox[], dpr: number): NativeSurface | null {
  const left = Math.max(canvas.left, viewport.left), top = Math.max(canvas.top, viewport.top);
  const right = Math.min(canvas.right, viewport.right), bottom = Math.min(canvas.bottom, viewport.bottom);
  const fullWidth = canvas.right - canvas.left, fullHeight = canvas.bottom - canvas.top;
  if (right <= left || bottom <= top || fullWidth <= 0 || fullHeight <= 0) return null;
  const x = Math.round(left * dpr), y = Math.round(top * dpr);
  const width = Math.round(right * dpr) - x, height = Math.round(bottom * dpr) - y;
  if (width < 1 || height < 1) return null;
  return {
    stream, x, y, width, height,
    crop: [(left-canvas.left)/fullWidth, (top-canvas.top)/fullHeight,
      (right-canvas.left)/fullWidth, (bottom-canvas.top)/fullHeight],
    holes: overlays.filter(box => box.left < right && box.right > left && box.top < bottom && box.bottom > top)
      .slice(0, 128).map(box => {
        const hole: NativeSurface["holes"][number] = {
          left: Math.round(box.left*dpr), top: Math.round(box.top*dpr),
          right: Math.round(box.right*dpr), bottom: Math.round(box.bottom*dpr),
        };
        if (box.radii?.some(radius => radius > 0)) {
          const limit = Math.max(0, Math.floor(Math.min(hole.right-hole.left, hole.bottom-hole.top)/2));
          hole.radii = box.radii.map(radius => Math.min(limit, Math.max(0, Math.round(radius*dpr)))) as [number, number, number, number];
        }
        return hole;
      }),
  };
}
