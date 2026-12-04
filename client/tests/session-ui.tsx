// A deterministic desktop signal feeding the production RemoteSession and
// SessionView. No remote host, native input, clipboard or network is accessed.
import { useState } from "react";
import { createRoot } from "react-dom/client";
import { SessionView } from "../src/components/SessionView";
import { Button, ChoiceGroup, SelectField } from "../src/components/ui";
import { api, type Command, type ConnectOptions, type SessionEvent, type QualitySettings, type WindowFrame } from "../src/lib/api";
import type { MediaView, ViewOutput } from "../src/lib/console";
import { RemoteSession } from "../src/lib/session";
import { store } from "../src/lib/store";
import { setLang } from "../src/lib/i18n";
import { setThemeMode } from "../src/lib/theme";
import "../src/framework.css";
import "../src/styles.css";
import "../src/ui.css";
import "./session-ui.css";

setLang("zh"); setThemeMode("dark");
let event: (event: SessionEvent) => void = () => {};
let output: ViewOutput;
let paused = false, pattern = false, poorNetwork = false;
let activeApp = "files", typed = "", pointer = { x: 920, y: 540 };
let frame = 0, nextSid = 1, currentDisplay = 0;
let switchDelay = 700, switchTimer: ReturnType<typeof setTimeout> | undefined;
function switchDisplay(index: number) {
  if (index === currentDisplay) { clearTimeout(switchTimer); return; }
  clearTimeout(switchTimer);
  switchTimer = setTimeout(() => {
    currentDisplay = index;
    event({type:"displays",displays:screens,current:currentDisplay,shown:[currentDisplay]});
  }, poorNetwork ? switchDelay * 2 : switchDelay);
}
let quality: QualitySettings = { codec: "h265", fps: 60, bitrateKbps: 18000, maxShort: 1440, adaptive: true };
const screens = [
  { index: 0, name: "主显示器", x: 0, y: 0, width: 1600, height: 900, primary: true },
  { index: 1, name: "副显示器", x: 1600, y: 0, width: 1600, height: 900, primary: false },
];
const canvases = new Map<number, HTMLCanvasElement>();
let previewMaximized = false;
const frameListeners = new Set<() => void>();
const previewFrame: WindowFrame = {
  startDragging:async()=>{},minimize:async()=>{},close:async()=>{},destroy:async()=>{},
  isMaximized:async()=>previewMaximized,
  toggleMaximize:async()=>{previewMaximized=!previewMaximized;frameListeners.forEach((notify)=>notify());},
  onResized:(notify)=>{frameListeners.add(notify);return()=>{frameListeners.delete(notify);};},
  onCloseRequested:()=>()=>{},
};

function encoder() {
  event({ type: "encoder", stream: 0, codec: quality.codec, name: "模拟 GPU 编码器", hardware: true, width: 1600, height: 900 });
}
function hello() {
  output.size(0,1600,900);
  event({ type:"hello",hostname:"设计工作站",os:"Windows 11",version:"0.4.1",displays:screens,current:currentDisplay,shown:[currentDisplay],maxStreams:1,codecs:["av1","h265","h264"],platform:"windows",touch:false,actions:[] });
  encoder();
  event({type:"privacy",state:"off",detail:null});
  event({type:"mic",state:"ready",detail:null});
}
const view: MediaView = {
  id:1,setSync:()=>{},setAudio:()=>{},setMic:()=>{},audioClock:()=>{},requestKeyframe:()=>{},
  addCanvas:(stream,canvas)=>{canvas.width=1600;canvas.height=900;canvases.set(stream,canvas);},
  setLayout:()=>{},dispose:()=>{},
};
Object.assign(api,{
  kind:"desktop",nativeSessions:false,independentSessions:false,frame:null,hostSettings:undefined,
  view:(canvas:HTMLCanvasElement,out:ViewOutput)=>{output=out;view.addCanvas(0,canvas);return view;},
  connect:async(_code:string,options:ConnectOptions,_view:MediaView,onEvent:typeof event)=>{
    event=onEvent;quality={...options.settings};
    setTimeout(hello,40);
    return {sid:nextSid++,nativeWindow:false,code:"123456",hostName:"设计工作站",hostOs:"Windows 11",resume:Array(16).fill(2),hostKey:"ab".repeat(32),safety:"123456"};
  },
  localClipboardText:async()=>"Airhand 模拟输入：这段文本不会读取你的剪贴板。",
  setWindowFullscreen:async()=>{},onWindowFullscreenExit:()=>()=>{},
  command:async(command:Command)=>{
    if(command.cmd==="settings"){quality={...command.settings};encoder();}
    if(command.cmd==="display")switchDisplay(command.index);
    if(command.cmd==="view")switchDisplay(command.streams[0]?.display??0);
    if(command.cmd==="privacy")event({type:"privacy",state:command.on?"on":"off",detail:null});
    if(command.cmd==="disconnect")event({type:"closed",reason:{kind:"sessionEnded"},retry:false});
    if(command.cmd==="input") for(const input of command.events){
      if(input.type==="mouseMove")pointer={x:input.x*1600,y:input.y*900};
      if(input.type==="mouseButton"&&input.down){
        if(pointer.y>842)activeApp=pointer.x<780?"files":"editor";
        else if(pointer.x>270&&pointer.x<610&&pointer.y>380&&pointer.y<650)activeApp="editor";
      }
      if(input.type==="text")typed+=input.text;
      if(input.type==="key"&&input.down){if(/^Key[A-Z]$/.test(input.code))typed+=input.code.slice(3).toLowerCase();else if(input.code==="Space")typed+=" ";else if(input.code==="Backspace")typed=typed.slice(0,-1);}
    }
  },
});
store.setDecoders(["av1","h265","h264"]);store.setServer({state:"connected"});
const session = new RemoteSession("123456",quality);
// Keep the microphone menu interactive without opening a real input device.
Object.assign(session, { syncMic: () => {} });
session.audioEnabled=false;
await session.open();store.add(session);

function rect(c:CanvasRenderingContext2D,x:number,y:number,w:number,h:number,color:string,r=0){c.fillStyle=color;c.beginPath();c.roundRect(x,y,w,h,r);c.fill();}
function text(c:CanvasRenderingContext2D,value:string,x:number,y:number,size=18,color="#dae1ec",font="Segoe UI, Microsoft YaHei UI, sans-serif") {c.fillStyle=color;c.font=`${size}px ${font}`;c.fillText(value,x,y);}
function desktop(c:CanvasRenderingContext2D){
  const gradient=c.createLinearGradient(0,0,1600,900);gradient.addColorStop(0,"#162b47");gradient.addColorStop(1,"#0b1626");c.fillStyle=gradient;c.fillRect(0,0,1600,900);
  c.strokeStyle="#294767";c.lineWidth=45;c.beginPath();c.ellipse(1320,365,350,260,-.7,0,7);c.stroke();
  [["回收站","#879aaf"],["项目文件","#e8ba61"],["Visual Studio Code","#429dda"]].forEach(([label,color],i)=>{rect(c,40,48+i*114,42,44,color,9);text(c,label,22,119+i*114,16);});
  rect(c,238,92,1110,674,"#0e1520",16);rect(c,238,92,1110,50,"#222d3d",16);rect(c,238,122,1110,22,"#222d3d");
  text(c,activeApp==="files"?"文件资源管理器":"Visual Studio Code",261,123,17);text(c,"—      □      ×",1203,124,19,"#9cacbf");
  if(activeApp==="files"){
    rect(c,256,157,1074,43,"#172231",7);text(c,"‹     ›     ↑       此电脑   /   工作区   /   Airhand",273,184,17);text(c,"搜索 Airhand",1110,184,16,"#74879e");
    rect(c,250,216,210,536,"#131c29",8);["主页","图库","此电脑","桌面","下载","文档","工作区"].forEach((label,i)=>{if(i===6)rect(c,261,237+i*53,186,39,"#263b52",6);text(c,label,290,264+i*53,18,i===6?"#d9ecff":"#9eaec1");});
    text(c,"Airhand",494,252,27);text(c,"名称",495,299,16,"#8296af");text(c,"修改日期",950,299,16,"#8296af");text(c,"类型",1180,299,16,"#8296af");
    const rows=[["client","文件夹"],["crates","文件夹"],["docs","文件夹"],["README.md","Markdown 文件"],["design-notes.md","Markdown 文件"],["Cargo.toml","TOML 文件"]];
    rows.forEach(([label,type],i)=>{const y=322+i*55;if(i===4)rect(c,480,y,832,48,"#263b52",6);rect(c,496,y+13,20,22,i<3?"#d6ae5e":"#789bbf",4);text(c,label,534,y+30,18);text(c,"2026/12/04  12:30",950,y+30,16,"#899db5");text(c,type,1180,y+30,15,"#899db5");});
    text(c,"6 个项目 · 点击文件可切换到编辑器",495,723,15,"#72869e");
  }else{
    rect(c,250,148,218,601,"#131c29");text(c,"资源管理器",272,182,15,"#96a7bd");["AIRHAND","  src","    App.tsx","    SessionView.tsx","    styles.css","  package.json"].forEach((s,i)=>text(c,s,270,225+i*36,16,i===3?"#8cc9ff":"#a0afc1"));
    text(c,"SessionView.tsx",495,181,17);const lines=["import { CanvasHost } from './CanvasHost';","","export function RemoteDesktop() {","  return (","    <SessionWindow>","      <Toolbar />","      <CanvasHost native />","    </SessionWindow>","  );","}","","// WebView2 controls + native video surface",typed||"// 在画面中输入文字，查看键盘交互"];lines.forEach((line,i)=>{text(c,String(i+1),492,233+i*31,17,"#536982","Cascadia Mono, Consolas, monospace");text(c,line,540,233+i*31,18,i===11?"#7da784":i===12?"#e5c585":"#a9c6e8","Cascadia Mono, Consolas, monospace");});
    const x=540+Math.min(typed.length,45)*10.8;if(Math.floor(frame/15)%2===0)rect(c,x,587,2,24,"#dce9f9");
    rect(c,250,742,1086,24,"#234c71");text(c,"main*      TypeScript React                         UTF-8      LF",270,760,14);
  }
  rect(c,0,842,1600,58,"#111b2b");["⊞","⌕","▣","<>"].forEach((s,i)=>{if((activeApp==="files"&&i===2)||(activeApp==="editor"&&i===3))rect(c,636+i*61,849,46,44,"#2a3a50",7);text(c,s,646+i*61,879,26);});
  text(c,"简   ◖  ▴",1390,876,17,"#b6c5d7");text(c,new Date().toLocaleTimeString("zh-CN",{hour:"2-digit",minute:"2-digit"}),1492,866,15);text(c,"2026/12/04",1482,887,13,"#8fabc8");
  const x=1080+Math.sin(frame/50)*115,y=500+Math.cos(frame/65)*65;c.fillStyle="#eaf2ff";c.strokeStyle="#12233a";c.lineWidth=2;c.beginPath();c.moveTo(x,y);c.lineTo(x+4,y+27);c.lineTo(x+11,y+20);c.lineTo(x+20,y+32);c.lineTo(x+25,y+28);c.lineTo(x+16,y+17);c.lineTo(x+26,y+16);c.closePath();c.fill();c.stroke();
  text(c,`LIVE  ${String(frame).padStart(6,"0")}`,1385,31,17,"#6b8cae","Consolas, monospace");
}
function testPattern(c:CanvasRenderingContext2D){
  c.fillStyle="#f6f7f9";c.fillRect(0,0,1600,900);text(c,"显示质量检查",65,78,36,"#152438");text(c,"检查文字、细线、灰阶，以及滚动画面中的清晰度",65,116,20,"#66788d");
  const colors=["#d7dce1","#e9d153","#55c9ca","#62bb75","#bd69a5","#cc6363","#586cb0","#19232e"];colors.forEach((color,i)=>rect(c,64+i*184,155,184,200,color));
  for(let i=0;i<16;i++){const v=Math.round(i*255/15);rect(c,64+i*92,385,92,78,`rgb(${v} ${v} ${v})`);}
  [14,18,24,32].forEach((size,i)=>text(c,`Airhand 远程桌面 · 0123456789 · Aa Bb Cc / UI 清晰度 ${size}px`,64,520+i*62,size,"#1c3046"));
  const x=64+(frame*5)%1100;rect(c,x,790,330,28,"#267fbe",4);
}
const drawTimer = setInterval(()=>{if(!paused){frame++;for(const canvas of canvases.values()){const c=canvas.getContext("2d");if(c)(pattern||currentDisplay===1?testPattern:desktop)(c);}}},1000/30);
const statsTimer = setInterval(()=>{if(session.state!=="live")return;event({type:"stats",fps:paused?0:Math.min(quality.fps,poorNetwork?24:60),kbps:Math.min(quality.bitrateKbps,poorNetwork?2100:6280),rttMs:poorNetwork?128:14,jitterMs:poorNetwork?22:2,stallPct:poorNetwork?1.6:0,width:1600,height:900,frames:frame,direct:!poorNetwork});},1000);

function Preview(){
  const [scene,setScene]=useState("desktop");const [stopped,setStopped]=useState(false);const [slow,setSlow]=useState(false);const [theme,setTheme]=useState("dark");
  const [delay,setDelay]=useState("700");
  return <div className="app signal-preview">
    <aside className="signal-preview-bar"><span className="signal-label"><i/>模拟信号</span>
      <ChoiceGroup label="模拟画面" value={scene} onChange={(value)=>{setScene(value);pattern=value==="pattern";}} options={[{value:"desktop",label:"桌面"},{value:"pattern",label:"清晰度"}]} />
      <Button variant="ghost" onPress={()=>{paused=!paused;setStopped(paused);}}>{stopped?"继续画面":"暂停画面"}</Button>
      <Button variant={slow?"secondary":"ghost"} onPress={()=>{poorNetwork=!poorNetwork;setSlow(poorNetwork);}}>{slow?"弱网 · 128 ms":"模拟弱网"}</Button>
      <Button variant="ghost" onPress={()=>{activeApp=activeApp==="files"?"editor":"files";}}>切换应用</Button>
      <SelectField label="显示器切换延迟" value={delay} onChange={(value)=>{setDelay(value);switchDelay=Number(value);}} options={[{value:"0",label:"切屏：即时"},{value:"700",label:"切屏：0.7 秒"},{value:"1500",label:"切屏：1.5 秒"},{value:"3000",label:"切屏：3 秒"}]} />
      <Button variant="ghost" onPress={()=>{const next=theme==="dark"?"light":"dark";setTheme(next);setThemeMode(next);}}>{theme==="dark"?"浅色界面":"深色界面"}</Button>
    </aside><main className="main"><SessionView s={session} captionFrame={previewFrame}/></main>
  </div>;
}
const root = createRoot(document.getElementById("root")!);
root.render(<Preview/>);
if (import.meta.hot) {
  import.meta.hot.accept();
  import.meta.hot.dispose(() => {
    clearInterval(drawTimer); clearInterval(statsTimer); clearTimeout(switchTimer);
    root.unmount(); store.remove(session.id); canvases.clear();
  });
}
