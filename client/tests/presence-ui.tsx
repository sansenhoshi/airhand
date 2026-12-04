// Isolated visual/interaction fixture using the production component and store.
// No relay, user clipboard, settings files or remote desktop is accessed.
import {createRoot} from "react-dom/client";
import {ConnectView} from "../src/components/ConnectView";
import {TitleBar} from "../src/components/TitleBar";
import {ConfirmDialog} from "../src/components/ConfirmDialog";
import type {RemoteSession} from "../src/lib/session";
import {api,type DeviceStatus,type DevicePreview,type DeviceWatch,type LocalHostAction,type SavedDevice} from "../src/lib/api";
import {store} from "../src/lib/store";
import {startDevicePresence} from "../src/lib/device-presence";
import {setLang} from "../src/lib/i18n";
import {setThemeMode} from "../src/lib/theme";
import "../src/framework.css";
import "../src/styles.css";
import "../src/ui.css";

let statusEvent:(status:DeviceStatus)=>void=()=>{};
let previewEvent:(code:number,preview:DevicePreview|null)=>void=()=>{};
const subscriptions:DeviceWatch[][]=[];const copies:LocalHostAction[]=[];
const options = new URLSearchParams(location.search);
let previewMaximized = false;
const frameListeners = new Set<() => void>();
let lockOnEnd = false;
let autostart = true;
let connections=0;let previewRequests=0;
const canvas=document.createElement("canvas");canvas.width=320;canvas.height=180;
const ctx=canvas.getContext("2d")!;
const wallpaper=ctx.createLinearGradient(0,0,320,180);wallpaper.addColorStop(0,"#233d63");wallpaper.addColorStop(1,"#0e1b30");
ctx.fillStyle=wallpaper;ctx.fillRect(0,0,320,180);
ctx.strokeStyle="#366c9a";ctx.lineWidth=26;ctx.beginPath();ctx.ellipse(240,85,110,70,-.55,0,7);ctx.stroke();
const png=[...Uint8Array.from(atob(canvas.toDataURL("image/png").split(",")[1]),c=>c.charCodeAt(0))];
Object.assign(api,{
  independentSessions:true,
  frame:{
    minimize:async()=>{},close:async()=>{},destroy:async()=>{},
    isMaximized:async()=>previewMaximized,
    toggleMaximize:async()=>{previewMaximized=!previewMaximized;frameListeners.forEach((notify)=>notify());},
    onResized:(notify:()=>void)=>{frameListeners.add(notify);return()=>{frameListeners.delete(notify);};},
    onCloseRequested:()=>()=>{},
  },
  kind:"desktop",localHostInfo:async()=>({code:123456,pairingAvailable:true,pairing:"654321",pairingLocked:false,controllers:0,pairedControllers:[],server:{state:"connected"}}),
  localHostAction:async(action:LocalHostAction)=>{copies.push(action);},
  onDeviceStatus:(cb:typeof statusEvent)=>{statusEvent=cb;return()=>{};},
  onDevicePreview:(cb:typeof previewEvent)=>{previewEvent=cb;return()=>{};},
  watchDevices:async(devices:DeviceWatch[])=>{subscriptions.push(devices);},
  requestDevicePreview:async(code:number)=>{previewRequests++;previewEvent(code,{width:320,height:180,capturedMs:Date.now(),png});},
  connect:async()=>{connections++;throw{kind:"failed",detail:"UI fixture stops before a real connection"};},
  saveDevices:async()=>{},
  localClipboardText:async()=>navigator.clipboard.readText(),
  setLanguage:async(lang:"zh"|"en")=>setLang(lang),
  hostSettings:{
    get:async()=>({lockOnEnd,autostart,autostartAtSignIn:true}),
    set:async(setting:string,on:boolean)=>{if(setting==="lockOnEnd")lockOnEnd=on;else autostart=on;return on;},
    onChanged:()=>()=>{},
  },
});
setLang(options.get("lang")==="en"?"en":"zh");setThemeMode(options.get("theme")==="light"?"light":"dark");
store.setApp({hostname:"DESKTOP-AIRHAND",version:"0.4.1",lang:options.get("lang")==="en"?"en":"zh",server:"relay.example.com:4433",pinned:true,configPath:null});
store.setDecoders(["h264","h265","av1"]);
const titles=["设计工作站","办公室电脑","家庭服务器","便携工作站"];
const devices:SavedDevice[]=titles.map((name,i)=>({code:String(123451+i),name,alias:"",os:"Windows",resume:Array(16).fill(2),hostKey:"ab".repeat(32),lastUsed:Date.now(),quality:null}));
store.setDevices(devices,true);store.setServer({state:"connected"});
const stop=startDevicePresence();
const states=["online","offline","unknown","unpaired"] as const;
devices.forEach((device,i)=>statusEvent({code:Number(device.code),state:states[i],lastSeenMs:i===2||i===3?null:Date.now()-3600000,preview:i===0}));
// Optional sample window entries let the browser preview show the persistent
// console with active sessions; no remote connection or native window is opened.
if (options.get("connections") === "2") devices.slice(0,2).forEach((device,i) => {
  const listeners = new Set<() => void>();
  let version = 0;
  const session = {
    id:`preview-window-${i}`,code:device.code,hostName:device.name,hostOs:device.os,
    independentWindow:true,nativeWindow:true,state:"live",sid:i+1,settings:{fps:60,bitrateKbps:8000,maxShort:1080,adaptive:true,codec:"h265"},
    stats:{fps:60,rttMs:8+i*6},getVersion:()=>version,subscribe:(notify:()=>void)=>{listeners.add(notify);return()=>{listeners.delete(notify);};},
    setVisible:()=>{},setForeground:()=>{},focus:()=>{},dispose:()=>{session.state="closed";version++;listeners.forEach((notify)=>notify());},
  };
  store.add(session as unknown as RemoteSession);
});
Object.assign(window,{presenceQA:{store,devices,subscriptions,copies,stop,
  state:(code:number,state:DeviceStatus["state"])=>statusEvent({code,state,lastSeenMs:Date.now()-60000,preview:state==="online"}),
  server:(connected:boolean)=>store.setServer(connected?{state:"connected"}:{state:"disconnected",reason:{kind:"consoleLost"}}),
  connections:()=>connections,previewRequests:()=>previewRequests,
  lang:setLang,theme:setThemeMode,
}});
createRoot(document.getElementById("root")!).render(<div className="app"><TitleBar/><main className="main"><ConnectView/></main><ConfirmDialog/></div>);
