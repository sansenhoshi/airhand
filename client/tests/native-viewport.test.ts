import assert from "node:assert/strict";
import { test } from "node:test";
import { nativeSurface } from "../src/lib/native-geometry.ts";
test("native viewport keeps pixel positions, popup holes and zoom crop aligned at fractional DPI", () => {
  const surface = nativeSurface(2, {left:-100,top:80,right:1900,bottom:1080},
    {left:0,top:100,right:800,bottom:600}, [{left:600,top:150,right:900,bottom:450}], 1.5);
  assert.deepEqual(surface, {stream:2,x:0,y:150,width:1200,height:750,
    crop:[0.05,0.02,0.45,0.52],holes:[{left:900,top:225,right:1350,bottom:675}]});
});
test("native viewport hides offscreen surfaces and bounds each HWND to visible pixels", () => {
  assert.equal(nativeSurface(0,{left:0,top:0,right:100,bottom:100},{left:200,top:200,right:300,bottom:300},[],1),null);
  const surface = nativeSurface(0,{left:-8000,top:-4000,right:8000,bottom:4000},
    {left:0,top:0,right:1200,bottom:800},[],2);
  assert.equal(surface.width,2400); assert.equal(surface.height,1600);
  assert.ok(surface.crop[0] > 0); assert.ok(surface.crop[2] < 1);
});

test("popup holes match the DOM bounds without an extra black shadow gutter", () => {
  for (const dpr of [1, 1.25, 1.5, 2]) {
    const popup = { left: 102.4, top: 120, right: 442.4, bottom: 320, radii: [12, 12, 12, 12] as [number,number,number,number] };
    const surface = nativeSurface(0, {left:0,top:0,right:1600,bottom:900}, {left:0,top:0,right:1600,bottom:900}, [popup], dpr)!;
    assert.deepEqual(surface.holes[0], {
      left: Math.round(popup.left*dpr), top: Math.round(popup.top*dpr),
      right: Math.round(popup.right*dpr), bottom: Math.round(popup.bottom*dpr),
      radii: Array(4).fill(Math.round(12*dpr)),
    });
  }
});

test("toolbar recall keeps its square top corners and rounded bottom corners", () => {
  const surface = nativeSurface(0, {left:0,top:0,right:800,bottom:600}, {left:0,top:0,right:800,bottom:600},
    [{left:300,top:0,right:420,bottom:28,radii:[0,0,8,8]}], 1.5)!;
  assert.deepEqual(surface.holes[0].radii, [0,0,12,12]);
  const small = nativeSurface(0, {left:0,top:0,right:800,bottom:600}, {left:0,top:0,right:800,bottom:600},
    [{left:10,top:10,right:20,bottom:16,radii:[99,99,99,99]}], 1)!;
  assert.deepEqual(small.holes[0].radii, [3,3,3,3]);
});
