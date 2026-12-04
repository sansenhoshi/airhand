import assert from "node:assert/strict";
import {test} from "node:test";
import {deviceState,deviceCanConnect} from "../src/lib/device-state.ts";
import type {DeviceStatus} from "../src/lib/api.ts";
test("only a confirmed online paired device can connect",()=>{
  const device={hostKey:"known"};
  for(const state of ["online","offline","unknown","unpaired"] as const){
    const status:DeviceStatus={code:123456,state,lastSeenMs:123,preview:true};
    assert.equal(deviceCanConnect(device,status,true),state==="online");
    assert.equal(deviceCanConnect(device,status,false),false);
    assert.equal(deviceState(device,status,false),"unknown");
    assert.equal(deviceCanConnect({hostKey:null},status,true),false);
  }
  assert.equal(deviceState(device,undefined,true),"unknown");
  assert.equal(deviceState({hostKey:null},undefined,true),"unpaired");
});
