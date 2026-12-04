import type { DeviceStatus, SavedDevice } from "./api";
export function deviceState(device:Pick<SavedDevice,"hostKey">, status:DeviceStatus|undefined, connected:boolean):DeviceStatus["state"] {
  if(!connected)return "unknown";
  if(!device.hostKey)return "unpaired";
  return status?.state??"unknown";
}
export const deviceCanConnect=(device:Pick<SavedDevice,"hostKey">,status:DeviceStatus|undefined,connected:boolean)=>deviceState(device,status,connected)==="online";
