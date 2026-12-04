import { api, type DeviceWatch } from "./api";
import { store } from "./store";

/** Independent of open sessions; reconnects replace the relay subscription. */
export function startDevicePresence():()=>void {
  let previous="";let stopped=false;
  let timer:ReturnType<typeof setTimeout>|undefined;
  const unStatus=api.onDeviceStatus(store.setDeviceStatus);
  const unPreview=api.onDevicePreview(store.setDevicePreview);
  const sync=()=>{
    const state=store.get();
    const devices:DeviceWatch[]=state.devices.filter(d=>d.hostKey).map(d=>({code:Number(d.code),hostKey:d.hostKey!,resume:d.resume}));
    const signature=JSON.stringify([state.server.state,devices]);
    if(signature===previous)return;
    previous=signature;clearTimeout(timer);
    if(state.server.state!=="connected")return;
    timer=setTimeout(()=>{void api.watchDevices(devices).catch(()=>{
      if(stopped)return;
      previous="";timer=setTimeout(sync,1500);
    });},500);
  };
  const unStore=store.subscribe(sync);sync();
  return ()=>{stopped=true;clearTimeout(timer);unStore();unStatus();unPreview();};
}
