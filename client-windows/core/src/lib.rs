//! ABI v3: adds explicit source host policy; no implicit test identity generation.
use std::{collections::HashMap, sync::{Arc, LazyLock, Mutex, atomic::{AtomicU64,Ordering}}, time::Duration};
use airhand_lib::windows_client::WindowsClient;
static RUNTIME: LazyLock<tokio::runtime::Runtime> = LazyLock::new(|| {
    let rt=tokio::runtime::Runtime::new().unwrap(); airhand_lib::windows_client_runtime(rt.handle().clone()); rt
});
static CLIENTS: LazyLock<Mutex<HashMap<u64,Arc<WindowsClient>>>>=LazyLock::new(Mutex::default);
static NEXT: AtomicU64=AtomicU64::new(1);
fn client(id:u64)->Option<Arc<WindowsClient>> { CLIENTS.lock().ok()?.get(&id).cloned() }
fn protect<T>(fallback:T, f:impl FnOnce()->T)->T { std::panic::catch_unwind(std::panic::AssertUnwindSafe(f)).unwrap_or(fallback) }
#[unsafe(no_mangle)] pub extern "C" fn awc_version()->u32 {3}
#[unsafe(no_mangle)]
pub extern "C" fn awc_service_cli() -> i32 {
    protect(1, || {
        airhand_lib::windows_client::forget_installer_env();
        let Some(first) = std::env::args().nth(1) else { return i32::MIN; };
        if first == "--verify-service-cli" {
            let _enter = RUNTIME.enter();
            return airhand_lib::windows_client::verify_service_cli();
        }
        if !matches!(first.as_str(), "--service" | "--agent" | "--install" | "--install-user" | "--stop" | "--uninstall" | "--install-vdd" | "--uninstall-vdd" | "--terminal") {
            return i32::MIN;
        }
        let _enter = RUNTIME.enter();
        airhand_lib::windows_client::service_cli().unwrap_or(i32::MIN)
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn awc_start_network_log(path: *const u8, len: usize) -> i32 {
    protect(-1, || {
        if path.is_null() || len == 0 || len > 32768 { return -1; }
        let Ok(path) = std::str::from_utf8(unsafe { std::slice::from_raw_parts(path, len) }) else { return -1 };
        if airhand_lib::windows_client::start_network_log(std::path::Path::new(path)).is_ok() { 0 } else { -1 }
    })
}
#[unsafe(no_mangle)] pub unsafe extern "C" fn awc_prepare_profile(json:*const u8,len:usize,error:*mut u8,capacity:usize)->i32 {
    protect(-1,||{
        let result=(||->Result<(),String>{
            if json.is_null()||len>32768{return Err("invalid profile options".into());}
            let v:serde_json::Value=serde_json::from_slice(unsafe{std::slice::from_raw_parts(json,len)}).map_err(|e|e.to_string())?;
            let source=v["source"].as_str().ok_or("missing source")?;let mode=v["mode"].as_str().ok_or("missing mode")?;
            airhand_lib::windows_client::prepare_source_profile(std::path::Path::new(source),mode).map_err(|e|format!("{e:#}"))
        })();
        match result {Ok(())=>0,Err(e)=>{if !error.is_null()&&capacity>0{let n=e.len().min(capacity-1);unsafe{std::ptr::copy_nonoverlapping(e.as_ptr(),error,n);*error.add(n)=0;}}-1}}
    })
}
#[unsafe(no_mangle)] pub unsafe extern "C" fn awc_check_profile(path:*const u8,len:usize,error:*mut u8,capacity:usize)->i32 {
    protect(-1,||{
        let result=(||->Result<(),String>{
            if path.is_null()||len>32768{return Err("invalid profile path".into());}
            let path=std::str::from_utf8(unsafe{std::slice::from_raw_parts(path,len)}).map_err(|e|e.to_string())?;
            airhand_lib::windows_client::check_source_profile(std::path::Path::new(path)).map_err(|e|format!("{e:#}"))
        })();
        match result {Ok(())=>0,Err(e)=>{if !error.is_null()&&capacity>0{let n=e.len().min(capacity-1);unsafe{std::ptr::copy_nonoverlapping(e.as_ptr(),error,n);*error.add(n)=0;}}-1}}
    })
}
#[unsafe(no_mangle)] pub unsafe extern "C" fn awc_start(json:*const u8,len:usize,error:*mut u8,capacity:usize)->u64 {
    protect(0,||{
        let result=(||->Result<Arc<WindowsClient>,String>{
            if json.is_null() || len>16384 {return Err("invalid startup options".into());}
            let options:serde_json::Value=serde_json::from_slice(unsafe{std::slice::from_raw_parts(json,len)}).map_err(|e|e.to_string())?;
            let path=options["config"].as_str().ok_or("select the original config.toml")?;
            let _enter=RUNTIME.enter();
            WindowsClient::start(RUNTIME.handle().clone(),std::path::Path::new(path),options["isolated"].as_bool().unwrap_or(false),options["openConsole"].as_bool().unwrap_or(true),options["development"].as_bool().unwrap_or(false),options["hostMode"].as_str().unwrap_or("")).map_err(|e|format!("{e:#}"))
        })();
        match result {
            Ok(c)=>{let id=NEXT.fetch_add(1,Ordering::Relaxed); CLIENTS.lock().unwrap().insert(id,c); id}
            Err(e)=>{if !error.is_null()&&capacity>0 {let bytes=e.as_bytes();let n=bytes.len().min(capacity-1);unsafe{std::ptr::copy_nonoverlapping(bytes.as_ptr(),error,n);*error.add(n)=0;}}0}
        }
    })
}
#[unsafe(no_mangle)] pub unsafe extern "C" fn awc_submit(id:u64,json:*const u8,len:usize)->i32 {
    protect(-1,||{let Some(c)=client(id) else{return -1;};if json.is_null()||len>1024*1024{return -1;}
        match serde_json::from_slice(unsafe{std::slice::from_raw_parts(json,len)}){Ok(r)=>{c.submit(r);0},Err(_)=>-1}})
}
#[unsafe(no_mangle)] pub unsafe extern "C" fn awc_poll(id:u64,buffer:*mut u8,capacity:usize,window:*mut u64,kind:*mut u32,length:*mut usize)->i32 {
    protect(-1,||{let Some(c)=client(id) else{return -1;};if buffer.is_null()||window.is_null()||kind.is_null()||length.is_null()||capacity>64*1024*1024{return -1;}
        match c.mailbox.read(unsafe{std::slice::from_raw_parts_mut(buffer,capacity)}) {None=>0,Some((w,k,n,fits))=>{unsafe{*window=w;*kind=k;*length=n;}if fits{1}else{2}}}})
}
#[unsafe(no_mangle)] pub extern "C" fn awc_wait(id:u64,ms:u32) {protect((),||{if let Some(c)=client(id){c.mailbox.wait(Duration::from_millis(u64::from(ms.min(200))));}})}
#[unsafe(no_mangle)] pub extern "C" fn awc_close(id:u64) {protect((),||{CLIENTS.lock().unwrap().remove(&id);});}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn awc_bind_presenter(id: u64, window: u64, stream: u8, presenter: usize, push_fn: usize, epoch: u64) -> i32 {
    protect(-1, || {
        let Some(c) = client(id) else { return -1; };
        let fn_ptr = if presenter != 0 && push_fn != 0 {
            Some(unsafe { std::mem::transmute::<usize, airhand_lib::windows_client::AvwPushFn>(push_fn) })
        } else {
            None
        };
        c.bind_presenter(window, stream, if fn_ptr.is_some() { presenter } else { 0 }, fn_ptr, epoch);
        0
    })
}
#[unsafe(no_mangle)]
pub unsafe extern "C" fn awc_input(
    id: u64,
    window: u64,
    kind: u8,
    a: i32,
    b: i32,
    fx: f32,
    fy: f32,
    code: *const u8,
    code_len: usize,
) -> i32 {
    protect(-1, || {
        let Some(c) = client(id) else { return -1; };
        let bytes = if kind == 5 {
            if code.is_null() || code_len == 0 || code_len > 64 { return -1; }
            unsafe { std::slice::from_raw_parts(code, code_len) }
        } else {
            &[]
        };
        if c.submit_binary_input(window, kind, a, b, fx, fy, bytes).is_ok() { 0 } else { -1 }
    })
}
