//! Narrow UI-independent facade for WinUI. No AppHandle, UIElement, public Rust
//! pointers or C ABI here. The independent client-windows/core crate owns ABI v1.
//! This reuses configuration/DPAPI, services, clipboard and encrypted sessions.
use std::{collections::{HashMap, HashSet, VecDeque}, path::Path, sync::{Arc, Condvar, Mutex, Weak, atomic::{AtomicBool, AtomicU32, Ordering}}, time::{Duration, Instant}};
use airhand_link::{controller::{Command, ConnectOptions, ControllerService, Frontend, SessionEvent, SessionInfo, SessionUi, UiClosed}, secure::Identity};
use airhand_proto::{media, session::QualitySettings};
use anyhow::{Result, bail, ensure};
use serde_json::{Value, json};
use tokio::runtime::Handle;
use crate::{config, devices, host::{HostCode, HostService}, status, winsvc};
#[path="windows_audio.rs"]mod audio;
#[path="windows_network_log.rs"]mod network_log;
pub use network_log::start as start_network_log;
static ISOLATED:AtomicBool=AtomicBool::new(false);
static DEVELOPMENT:AtomicBool=AtomicBool::new(false);
static DEVELOPMENT_CONTEXT:std::sync::OnceLock<bool>=std::sync::OnceLock::new();
pub(crate) fn development_mode()->bool{DEVELOPMENT.load(Ordering::Acquire)}
pub(crate) fn isolated_mode()->bool{ISOLATED.load(Ordering::Acquire)}
pub fn forget_installer_env(){winsvc::forget_installer_env();}
pub fn service_cli()->Option<i32>{winsvc::cli()}
pub fn verify_service_cli()->i32{let _=winsvc::state();0}
pub fn check_source_profile(path:&Path)->Result<()>{config::verify_windows_ui_profile(path)}
pub fn prepare_source_profile(source:&Path, mode:&str)->Result<()> {
    use std::io::Write;
    use std::os::windows::fs::MetadataExt;
    ensure!(matches!(mode,"controllerOnly"|"testHost"),"select a source mode");
    let root=std::path::PathBuf::from(std::env::var_os("LOCALAPPDATA").ok_or_else(||anyhow::anyhow!("LOCALAPPDATA unavailable"))?).join("Airhand/WinUI-Dev");
    let no_links=|p:&Path|->Result<()> {ensure!(std::fs::symlink_metadata(p)?.file_attributes()&0x400==0,"source profile cannot use a reparse point");Ok(())};
    no_links(root.parent().unwrap())?;no_links(&root)?;no_links(source)?;
    let root=std::fs::canonicalize(root)?;
    ensure!(std::fs::canonicalize(source)?==root.join("config.toml"),"select the private imported snapshot");
    let dir=root.join(if mode=="testHost"{"test-host"}else{"controller"});
    if !dir.exists(){std::fs::create_dir(&dir)?;}no_links(&dir)?;
    let target=dir.join("config.toml");
    if target.exists(){no_links(&target)?;return config::verify_windows_ui_profile_mode(&target,mode);}
    // Verify the reusable user identity before writing anything.
    let text=config::source_profile_document(&std::fs::read_to_string(source)?,mode)?;
    let mut file=std::fs::OpenOptions::new().write(true).create_new(true).open(&target)?;
    file.write_all(text.as_bytes())?;file.sync_all()?;drop(file);
    config::verify_windows_ui_profile_mode(&target,mode)
}
static INPUT_OBSERVER:std::sync::OnceLock<Weak<Mailbox>>=std::sync::OnceLock::new();
static PROCESS_MODE:std::sync::OnceLock<bool>=std::sync::OnceLock::new();
// Opt-in integration-test seam, after encrypted transport and before OS input.
// Once isolated, this process never injects OS input, even during teardown.
pub(crate) fn observe_isolated_input(events:&[airhand_proto::session::InputEvent])->bool {
    if !ISOLATED.load(Ordering::Acquire){return false;}
    if let Some(mailbox)=INPUT_OBSERVER.get().and_then(Weak::upgrade){mailbox.event(0,json!({"type":"isolatedInput","events":events}));}true
}

pub type AvwPushFn = unsafe extern "C" fn(
    handle: *mut std::ffi::c_void,
    data: *const u8,
    len: usize,
    codec: u32,
    width: u32,
    height: u32,
    key: bool,
    timestamp: u64,
    epoch: u64,
) -> bool;

const DIRECT_FRAME_META_LEN: usize = 52;

struct DirectPresenter {
    presenter: usize,
    push_fn: Option<AvwPushFn>,
    epoch: u64,
    first_reported: bool,
    last_width: u16,
    last_height: u16,
    last_meta_at: Instant,
    last_meta_accepted: Option<bool>,
    last_keyframe_req: Option<Instant>,
    batch_bytes: u64,
    batch_packets: u32,
    batch_keys: u32,
    batch_accepted: u32,
    batch_accepted_keys: u32,
    last_accepted_seq: u32,
}

impl Default for DirectPresenter {
    fn default() -> Self {
        Self {
            presenter: 0,
            push_fn: None,
            epoch: 0,
            first_reported: false,
            last_width: 0,
            last_height: 0,
            last_meta_at: Instant::now(),
            last_meta_accepted: None,
            last_keyframe_req: None,
            batch_bytes: 0,
            batch_packets: 0,
            batch_keys: 0,
            batch_accepted: 0,
            batch_accepted_keys: 0,
            last_accepted_seq: 0,
        }
    }
}

fn finish_direct_frame(request_keyframe: bool, ack: impl FnOnce(), request: impl FnOnce()) {
    // An ACK frees transport credit even if the presenter discarded this frame.
    // A rejected frame can fill the window the recovery keyframe needs.
    ack();
    if request_keyframe {
        request();
    }
}

pub struct Message { pub window: u64, pub kind: u32, pub stream: u8, pub data: Vec<u8> }
#[derive(Default)]
struct Queue { events: VecDeque<Message>, frames: VecDeque<Message>, bytes: usize, waiting_keyframe: HashSet<(u64, u8)> }
#[derive(Default)]
pub struct Mailbox { queue: Mutex<Queue>, wake: Condvar }
impl Mailbox {
    fn event(&self, window: u64, value: Value) {
        let data = serde_json::to_vec(&value).unwrap_or_default();
        let mut q = self.queue.lock().unwrap();
        // Events are low rate. Overflow closes the consumer visibly rather than
        // silently discarding an input release or a session's terminal state.
        if q.events.len() >= 512 { q.events.clear(); q.events.push_back(Message { window: 0, kind: 1, stream: 0, data: br#"{"type":"fatal","message":"UI event queue overflow"}"#.to_vec() }); }
        else { q.events.push_back(Message { window, kind: 1, stream: 0, data }); }
        self.wake.notify_one();
    }
    fn frame(&self, window: u64, stream: u8, key: bool, data: Vec<u8>) -> bool {
        let mut q = self.queue.lock().unwrap();
        if !key && q.waiting_keyframe.contains(&(window, stream)) {
            return false;
        }
        if key && (q.frames.len() >= 16 || q.bytes + data.len() > 64*1024*1024) {
            let mut freed = 0usize;
            q.frames.retain(|m| {
                if m.window == window && m.stream == stream { freed += m.data.len(); false }
                else { true }
            });
            q.bytes -= freed;
        }
        if q.frames.len() >= 16 || q.bytes + data.len() > 64*1024*1024 {
            q.waiting_keyframe.insert((window, stream));
            return false;
        }
        if key { q.waiting_keyframe.remove(&(window, stream)); }
        q.bytes += data.len(); q.frames.push_back(Message { window, kind: 2, stream, data }); self.wake.notify_one(); true
    }
    fn has_frames_for(&self, window: u64, stream: u8) -> bool {
        let q = self.queue.lock().unwrap();
        q.frames.iter().any(|m| m.window == window && m.kind == 2 && m.stream == stream)
    }
    fn frame_meta(&self, window: u64, stream: u8, meta: [u8; DIRECT_FRAME_META_LEN]) {
        let mut q = self.queue.lock().unwrap();
        let is_key = (meta[10] & 1) != 0;
        let epoch = u64::from_le_bytes(meta[16..24].try_into().unwrap());
        if !is_key {
            if let Some(existing) = q.frames.iter_mut().rev().find(|m| m.window == window && m.kind == 3 && m.stream == stream) {
                let existing_flags = existing.data[10];
                let existing_epoch = u64::from_le_bytes(existing.data[16..24].try_into().unwrap());
                if (existing_flags & 1) == 0 && existing_epoch == epoch && (existing_flags & 2) == (meta[10] & 2) {
                    let prev_bytes = u64::from_le_bytes(existing.data[24..32].try_into().unwrap());
                    let add_bytes = u64::from_le_bytes(meta[24..32].try_into().unwrap());
                    existing.data[..24].copy_from_slice(&meta[..24]);
                    existing.data[24..32].copy_from_slice(&prev_bytes.saturating_add(add_bytes).to_le_bytes());
                    for start in [32, 36, 40, 44] {
                        let end = start + 4;
                        let previous = u32::from_le_bytes(existing.data[start..end].try_into().unwrap());
                        let added = u32::from_le_bytes(meta[start..end].try_into().unwrap());
                        existing.data[start..end].copy_from_slice(&previous.saturating_add(added).to_le_bytes());
                    }
                    if meta[40..44] != [0; 4] {
                        existing.data[48..52].copy_from_slice(&meta[48..52]);
                    }
                    self.wake.notify_one();
                    return;
                }
            }
        }
        q.bytes += meta.len();
        q.frames.push_back(Message { window, kind: 3, stream, data: meta.to_vec() });
        self.wake.notify_one();
    }
    fn clear_window(&self, window: u64) {
        let mut q = self.queue.lock().unwrap();
        q.waiting_keyframe.retain(|&(w, _)| w != window);
        let mut freed = 0usize;
        q.frames.retain(|m| {
            if m.window == window { freed += m.data.len(); false }
            else { true }
        });
        q.bytes -= freed;
    }
    pub fn read(&self, buffer: &mut [u8]) -> Option<(u64,u32,usize,bool)> {
        let mut q = self.queue.lock().unwrap();
        let m = q.events.front().or_else(|| q.frames.front())?;
        let result = (m.window, m.kind, m.data.len(), m.data.len() <= buffer.len());
        if result.3 {
            buffer[..m.data.len()].copy_from_slice(&m.data);
            if !q.events.is_empty() { q.events.pop_front(); }
            else { let m=q.frames.pop_front().unwrap(); q.bytes -= m.data.len(); }
        }
        Some(result)
    }
    pub fn wait(&self, timeout: Duration) {
        let q=self.queue.lock().unwrap();
        drop(self.wake.wait_timeout_while(q, timeout, |q| q.events.is_empty() && q.frames.is_empty()).unwrap());
    }
}
// Route and offer number are local correlations, never file names or paths.
struct ObservedOffer {
    files: airhand_link::files::LocalFs,
    mailbox: Weak<Mailbox>,
    window: u64,
    offer: u64,
}
impl airhand_link::files::Provider for ObservedOffer {
    fn items(&self) -> Vec<airhand_proto::files::FileEntry> { self.files.items() }
    fn read_dir(&self, path: &[String]) -> Result<Vec<airhand_proto::files::FileEntry>, airhand_proto::files::FileError> {
        self.files.read_dir(path)
    }
    fn open(&self, path: &[String], offset: u64) -> Result<(Box<dyn std::io::Read + Send>, airhand_proto::files::FileEntry), airhand_proto::files::FileError> {
        self.files.open(path, offset)
    }
    fn transfer_state(&self, fetch: u32, state: airhand_link::files::TransferState) {
        if let Some(mailbox) = self.mailbox.upgrade() {
            mailbox.event(self.window, json!({"type":"session", "event":{"type":"offeredFileActivity",
                "offer":self.offer,"fetch":fetch,"phase":state}}));
        }
    }
}
struct Binding { live: Arc<AtomicBool>, sid: Arc<AtomicU32>, code: String, terminal:bool, cancel: Arc<tokio::sync::Notify>, audio:Option<Arc<audio::AudioPlayer>>,mic:Option<Arc<audio::Microphone>> }
struct Ui {
    window: u64,
    code: String,
    temporary: bool,
    client: Weak<WindowsClient>,
    mailbox: Arc<Mailbox>,
    live: Arc<AtomicBool>,
    sid: Arc<AtomicU32>,
    service: Weak<ControllerService>,
    ended: Arc<Mutex<Option<(airhand_link::Problem, bool)>>>,
    audio: Option<Arc<audio::AudioPlayer>>,
    mic: Option<Arc<audio::Microphone>>,
    // The session task owns this lease, including when the user closes the window.
    awake: Option<std::sync::OnceLock<crate::host::power::Awake>>,
}
impl SessionUi for Ui {
    fn connected(&self, sid: u32) {
        self.sid.store(sid, Ordering::Release);
        if let Some(awake) = &self.awake {
            awake.get_or_init(crate::host::power::keep_awake);
        }
    }
    fn packet(&self, data: Vec<u8>) -> Result<(),UiClosed> {
        if !self.live.load(Ordering::Acquire) { return Err(UiClosed); }
        if media::AudioHeader::decode(&data).is_some(){if let Some(player)=&self.audio{player.push(data);}return Ok(());}
        if media::Kind::of(&data)==Some(media::Kind::Cursor) {
            self.mailbox.event(self.window,json!({"type":"cursor","data":base64::Engine::encode(&base64::engine::general_purpose::STANDARD,&data)}));return Ok(());
        }
        if let Some(header)=media::VideoHeader::decode_any(&data) {
            let (stream,seq,key)=(header.stream,header.seq,header.key);
            if let Some(client)=self.client.upgrade() {
                if let Some(slot_arc)=client.direct_presenter(self.window,stream) {
                    let mut slot=slot_arc.lock().unwrap();
                    if slot.presenter!=0 {
                        if let Some(push_fn)=slot.push_fn {
                            if !self.mailbox.has_frames_for(self.window,stream) {
                                let payload=media::payload(&data).unwrap_or(&[]);
                                let codec_code=header.codec.code();
                                let accepted=header.codec.is_known()&&!payload.is_empty()&&unsafe {
                                    push_fn(
                                        slot.presenter as *mut std::ffi::c_void,
                                        payload.as_ptr(),
                                        payload.len(),
                                        codec_code,
                                        u32::from(header.width),
                                        u32::from(header.height),
                                        key,
                                        header.capture_us,
                                        slot.epoch,
                                    )
                                };
                                let epoch=slot.epoch;
                                slot.batch_bytes=slot.batch_bytes.saturating_add(data.len() as u64);
                                slot.batch_packets=slot.batch_packets.saturating_add(1);
                                if key { slot.batch_keys=slot.batch_keys.saturating_add(1); }
                                if accepted {
                                    slot.batch_accepted = slot.batch_accepted.saturating_add(1);
                                    slot.batch_accepted_keys = slot.batch_accepted_keys.saturating_add(u32::from(key));
                                    slot.last_accepted_seq = seq;
                                }
                                let now=Instant::now();
                                let geom_changed=accepted&&(!slot.first_reported||slot.last_width!=header.width||slot.last_height!=header.height);
                                let should_emit=geom_changed||key||slot.last_meta_accepted!=Some(accepted)||now.duration_since(slot.last_meta_at)>=Duration::from_millis(100);
                                let mut meta_to_send=None;
                                if should_emit {
                                    if accepted {
                                        slot.first_reported=true;
                                        slot.last_width=header.width;
                                        slot.last_height=header.height;
                                    }
                                    slot.last_meta_at=now;
                                    slot.last_meta_accepted=Some(accepted);
                                    let mut meta=[0u8;DIRECT_FRAME_META_LEN];
                                    meta[0..4].copy_from_slice(&seq.to_le_bytes());
                                    meta[4..6].copy_from_slice(&header.width.to_le_bytes());
                                    meta[6..8].copy_from_slice(&header.height.to_le_bytes());
                                    meta[8]=stream;
                                    meta[9]=codec_code as u8;
                                    meta[10]=u8::from(key)|(u8::from(accepted)<<1);
                                    meta[12..16].copy_from_slice(&(payload.len().min(u32::MAX as usize) as u32).to_le_bytes());
                                    meta[16..24].copy_from_slice(&epoch.to_le_bytes());
                                    meta[24..32].copy_from_slice(&slot.batch_bytes.to_le_bytes());
                                    meta[32..36].copy_from_slice(&slot.batch_packets.to_le_bytes());
                                    meta[36..40].copy_from_slice(&slot.batch_keys.to_le_bytes());
                                    meta[40..44].copy_from_slice(&slot.batch_accepted.to_le_bytes());
                                    meta[44..48].copy_from_slice(&slot.batch_accepted_keys.to_le_bytes());
                                    meta[48..52].copy_from_slice(&slot.last_accepted_seq.to_le_bytes());
                                    slot.batch_bytes=0;
                                    slot.batch_packets=0;
                                    slot.batch_keys=0;
                                    slot.batch_accepted=0;
                                    slot.batch_accepted_keys=0;
                                    meta_to_send=Some(meta);
                                }
                                let request_kf=!accepted&&slot.last_keyframe_req.is_none_or(|t|now.duration_since(t)>=Duration::from_millis(150));
                                if request_kf { slot.last_keyframe_req=Some(now); }
                                drop(slot);
                                if let Some(s)=self.service.upgrade() {
                                    let sid=self.sid.load(Ordering::Acquire);
                                    if sid!=0 {
                                        finish_direct_frame(
                                            request_kf,
                                            || { let _=s.ack(sid,stream,seq); },
                                            || { let _=s.command(Command::Keyframe { sid,stream }); },
                                        );
                                    }
                                }
                                if let Some(meta)=meta_to_send {
                                    self.mailbox.frame_meta(self.window,stream,meta);
                                }
                                return Ok(());
                            }
                        }
                    }
                }
            }
            if !self.mailbox.frame(self.window,stream,key,data) {
                if let Some(s)=self.service.upgrade() {
                    let sid=self.sid.load(Ordering::Acquire); let _=s.ack(sid,stream,seq);
                    let _=s.command(Command::Keyframe { sid,stream });
                }
            }
        }
        // Cursor adaptation is independent from the native audio/video queues.
        Ok(())
    }
    fn event(&self, event: SessionEvent) -> Result<(),UiClosed> {
        if !self.live.load(Ordering::Acquire) { return Err(UiClosed); }
        if let SessionEvent::Mic{state,..}=&event {if let Some(mic)=&self.mic{mic.remote_ready(*state==airhand_proto::session::MicState::Ready);}}
        if let SessionEvent::Closed {reason,retry}=&event {
            *self.ended.lock().unwrap()=Some((reason.clone(),*retry));
            self.live.store(false,Ordering::Release);
            if let Some(player)=&self.audio{player.stop();}
            if let Some(mic)=&self.mic{mic.stop();}
            if !self.temporary && matches!(reason, airhand_link::Problem::Kicked | airhand_link::Problem::CodeChanged) {
                if let Some(c) = self.client.upgrade() {
                    let code = self.code.clone();
                    let rt = c.rt.clone();
                    rt.spawn_blocking(move || c.clear_device_resume(&code));
                }
            }
        }
        self.mailbox.event(self.window, json!({"type":"session","event":event})); Ok(())
    }
}
struct Instance(Option<crate::single_instance::Guard>);
impl Drop for Instance { fn drop(&mut self) { if let Some(g)=self.0.take() { g.release(); } } }
enum Host { Local(HostService), Service(winsvc::ipc::AgentLink) }
pub struct WindowsClient {
    pub mailbox: Arc<Mailbox>, rt: Handle, hub: status::StatusHub,
    controller: Mutex<Option<Arc<ControllerService>>>, windows: Mutex<HashMap<u64,Binding>>,
    direct_presenters: Mutex<HashMap<(u64,u8),Arc<Mutex<DirectPresenter>>>>,
    saves: Mutex<()>,
    cancelled: Mutex<HashSet<u64>>,
    host: Mutex<Option<Host>>, service_mode: bool, _instance: Instance,
    isolated: bool,
}
impl WindowsClient {
    // Called off the UI thread. Isolated is only for explicit integration tests.
    pub fn start(rt: Handle, path: &Path, isolated: bool, open_console: bool, development: bool, host_mode:&str) -> Result<Arc<Self>> {
        winsvc::forget_installer_env();
        if let Some(mode)=DEVELOPMENT_CONTEXT.get(){ensure!(*mode==development,"restart before switching the source startup policy");}
        if let Some(mode)=PROCESS_MODE.get(){ensure!(*mode==isolated,"restart the process before switching isolation mode");}
        ensure!(!(isolated&&development),"development and automated isolation are separate contexts");
        if development {
            ensure!(matches!(winsvc::state(),winsvc::State::Missing|winsvc::State::Stopped),"an existing Airhand service is active; source mode will not stop or restart it");
            let profile=std::env::var_os("LOCALAPPDATA").map(std::path::PathBuf::from).ok_or_else(||anyhow::anyhow!("LOCALAPPDATA is unavailable"))?.join("Airhand/WinUI-Dev");
            let root=std::fs::canonicalize(profile)?;let selected=std::fs::canonicalize(path)?;
            ensure!(selected.starts_with(root),"source mode only writes its private test profile; use run-winui.ps1 to prepare it");
        }
        let _=DEVELOPMENT_CONTEXT.set(development);
        DEVELOPMENT.store(development,Ordering::Release);
        let configured=winsvc::configured_executable()?;
        let service_mode=!isolated && !development && configured.as_ref().is_some_and(|p|p.exists());
        if service_mode {
            let root=std::fs::canonicalize(path.parent().unwrap())?;
            let owner=std::fs::canonicalize(configured.unwrap())?;
            ensure!(owner.parent()==Some(root.as_path()), "selected configuration does not belong to the installed Airhand service");
        }
        config::select_windows_ui_config(path)?;
        if development { config::verify_windows_ui_profile_mode(path,host_mode)?; }
        let instance=if isolated { Instance(None) } else { Instance(Some(crate::single_instance::acquire().ok_or_else(||anyhow::anyhow!("Airhand is already running; exit its tray before switching clients"))?)) };
        let mailbox=Arc::new(Mailbox::default()); let hub=status::new_hub();
        let _=PROCESS_MODE.set(isolated);
        if isolated {ISOLATED.store(true,Ordering::Release);let _=INPUT_OBSERVER.set(Arc::downgrade(&mailbox));}
        if isolated { crate::host::ending::set_lock_on_end(false); }
        if !isolated && !development {
            let quit_events = mailbox.clone();
            winsvc::watch_quit(move || quit_events.event(0, json!({"type":"hostStopped"})));
        }
        let host=if development&&host_mode=="controllerOnly" {None} else if service_mode {
            winsvc::start()?;
            drop(winsvc::clip::start_tray());
            hub.send_modify(|s|s.service=Some(status::ServiceStatus { connected:false,running:true,elsewhere:false,autostart:config::settings().autostart }));
            let events=mailbox.clone();
            Some(Host::Service(winsvc::ipc::AgentLink::start(hub.clone(),move||events.event(0,json!({"type":"hostStopped"})))))
        } else { Some(Host::Local(HostService::start(hub.clone(),HostCode::default()))) };
        let client=Arc::new(Self { mailbox,rt,hub,controller:Mutex::new(None),windows:Mutex::new(HashMap::new()),direct_presenters:Mutex::new(HashMap::new()),saves:Mutex::new(()),cancelled:Mutex::new(HashSet::new()),host:Mutex::new(host),service_mode,_instance:instance,isolated });
        let weak=Arc::downgrade(&client); let mut status=client.hub.subscribe();
        client.rt.spawn(async move {
            while status.changed().await.is_ok() {
                let Some(c)=weak.upgrade() else { break; }; c.publish_host(false);
            }
        });
        if open_console {client.open_console()?;} client.publish_host(false); Ok(client)
    }
    fn publish_host(&self, reveal: bool) {
        let host_present=self.host.lock().unwrap().is_some();
        let s=self.hub.borrow();
        let reachable=!s.service.is_some_and(|service|!service.connected);
        let desktop_controllers=if reachable{s.host.controllers.iter().filter(|c|!c.terminal).count()}else{0};
        let autostart=if self.service_mode{s.service.and_then(|v|v.connected.then_some(v.autostart))}else if !development_mode()&&!self.isolated&&host_present{Some(config::settings().autostart)}else{None};
        self.mailbox.event(0,json!({"type":"host","code":s.host.code,"server":s.host.server,
            "pairing":if reveal {s.host.pairing.as_deref()} else {None},"controllers":s.host.controllers.len(),"desktopControllers":desktop_controllers,
            "service":s.service.map(|v|json!({"connected":v.connected,"running":v.running,"elsewhere":v.elsewhere,"autostart":v.autostart})),"autostart":autostart,"lockOnEnd":if reachable{s.host.lock_on_end}else{None},"pairingLocked":s.host.pairing_locked,"remoteTerminal":if reachable{s.host.remote_terminal}else{None},
            "diagnosticsEnabled":if reachable&&host_present{s.host.diagnostics_enabled}else{None},
            "pairingsAvailable":reachable&&host_present,"pairedControllers":if reachable{s.host.paired_controllers.as_slice()}else{&[]}}));
    }
    pub fn open_console(&self) -> Result<()> {
        let mut controller=self.controller.lock().unwrap(); if controller.is_some() { return Ok(()); }
        let (identity,key)=config::controller_identity();
        if let Some(key)=key {
            if self.service_mode {
                let until=Instant::now()+Duration::from_secs(6);
                while !self.hub.borrow().service.is_some_and(|s|s.connected) {
                    ensure!(Instant::now()<until,"installed Airhand service is not reachable"); std::thread::sleep(Duration::from_millis(25));
                }
                if let Some(Host::Service(link))=self.host.lock().unwrap().as_ref() { link.send(winsvc::ipc::ToAgent::SaveControllerKey { key:key.clone() }); }
                loop {
                    if config::read_text().is_some_and(|t|t.contains(&key)) { break; }
                    ensure!(Instant::now()<until,"the controller identity could not be persisted by the service"); std::thread::sleep(Duration::from_millis(25));
                }
            } else { config::save_controller_key(&key)?; }
        }
        self.start_controller(&mut controller,identity); self.hub.send_modify(|s|s.console=true); Ok(())
    }
    fn start_controller(&self, slot:&mut Option<Arc<ControllerService>>, identity: Identity) {
        let report=self.mailbox.clone(); let online=self.mailbox.clone();
        *slot=Some(Arc::new(ControllerService::start(config::link(),self.rt.clone(),Arc::new(move|state|report.event(0,json!({"type":"server","state":state}))),
            Arc::new(move|code|online.event(0,json!({"type":"hostOnline","code":code}))),identity)));
        let events=self.mailbox.clone();
        slot.as_ref().unwrap().set_device_events(Arc::new(move|event| {
            use airhand_link::controller::DeviceEvent;
            match event {
                DeviceEvent::Status(status)=>events.event(0,json!({"type":"deviceStatus","status":status})),
                DeviceEvent::Preview(code,preview)=>events.event(0,json!({"type":"devicePreview","code":code,"preview":preview.map(|p|json!({"width":p.width,"height":p.height,"capturedMs":p.captured_ms,"png":base64::Engine::encode(&base64::engine::general_purpose::STANDARD,&p.png)}))})),
            }
        }));
    }
    fn direct_presenter(&self, window: u64, stream: u8) -> Option<Arc<Mutex<DirectPresenter>>> {
        self.direct_presenters.lock().unwrap().get(&(window, stream)).cloned()
    }
    pub fn bind_presenter(&self, window: u64, stream: u8, presenter: usize, push_fn: Option<AvwPushFn>, epoch: u64) {
        if window == 0 || stream > 7 { return; }
        if presenter == 0 || push_fn.is_none() {
            let existing = self.direct_presenters.lock().unwrap().remove(&(window, stream));
            if let Some(slot_arc) = existing {
                let mut slot = slot_arc.lock().unwrap();
                slot.presenter = 0;
                slot.push_fn = None;
                slot.epoch = 0;
            }
            return;
        }
        let slot_arc = {
            let mut map = self.direct_presenters.lock().unwrap();
            map.entry((window, stream)).or_insert_with(|| Arc::new(Mutex::new(DirectPresenter::default()))).clone()
        };
        let mut slot = slot_arc.lock().unwrap();
        if slot.presenter != presenter || slot.epoch != epoch {
            slot.first_reported = false;
            slot.last_width = 0;
            slot.last_height = 0;
            slot.batch_bytes = 0;
            slot.batch_packets = 0;
            slot.batch_keys = 0;
            slot.batch_accepted = 0;
            slot.batch_accepted_keys = 0;
            slot.last_accepted_seq = 0;
            slot.last_meta_accepted = None;
            slot.last_keyframe_req = None;
            slot.last_meta_at = Instant::now();
        }
        slot.presenter = presenter;
        slot.push_fn = push_fn;
        slot.epoch = epoch;
    }
    fn clear_direct_presenters(&self, window: u64) {
        let removed: Vec<Arc<Mutex<DirectPresenter>>> = {
            let mut map = self.direct_presenters.lock().unwrap();
            let keys: Vec<(u64, u8)> = map.keys().copied().filter(|&(w, _)| w == window).collect();
            keys.into_iter().filter_map(|k| map.remove(&k)).collect()
        };
        for slot_arc in removed {
            let mut slot = slot_arc.lock().unwrap();
            slot.presenter = 0;
            slot.push_fn = None;
            slot.epoch = 0;
        }
    }
    pub fn submit_binary_input(&self, window: u64, kind: u8, a: i32, b: i32, fx: f32, fy: f32, code: &[u8]) -> Result<()> {
        use airhand_proto::session::{InputEvent, MouseButton, TouchPhase};
        let sid = self.window_sid(window)?;
        let event = match kind {
            1 => {
                ensure!(fx.is_finite() && fy.is_finite(), "non-finite mouse coordinates");
                let stream = u8::try_from(a).map_err(|_| anyhow::anyhow!("invalid stream"))?;
                InputEvent::MouseMove { x: fx, y: fy, stream }
            }
            2 => InputEvent::MouseDelta { dx: a, dy: b },
            3 => {
                let button = MouseButton::from_code(u32::try_from(a).map_err(|_| anyhow::anyhow!("invalid button"))?);
                ensure!(button.is_known(), "unknown mouse button");
                InputEvent::MouseButton { button, down: b != 0 }
            }
            4 => InputEvent::Wheel {
                dx: a.clamp(i32::from(i16::MIN), i32::from(i16::MAX)) as i16,
                dy: b.clamp(i32::from(i16::MIN), i32::from(i16::MAX)) as i16,
            },
            5 => {
                ensure!(!code.is_empty() && code.len() <= 64, "invalid key code length");
                let key_code = std::str::from_utf8(code)?.to_owned();
                InputEvent::Key { code: key_code, down: b != 0 }
            }
            6 => InputEvent::ReleaseAll,
            7 => {
                ensure!(fx.is_finite() && fy.is_finite(), "non-finite touch coordinates");
                let id = u8::try_from(a).map_err(|_| anyhow::anyhow!("invalid touch id"))?;
                let phase = TouchPhase::from_code(u32::try_from(b).map_err(|_| anyhow::anyhow!("invalid touch phase"))?);
                ensure!(phase.is_known(), "unknown touch phase");
                InputEvent::Touch { id, phase, x: fx, y: fy }
            }
            _ => bail!("invalid binary input kind"),
        };
        self.service()?.command(Command::Input { sid, events: vec![event] }).map_err(|e| anyhow::anyhow!("{e:?}"))
    }
    fn service(&self) -> Result<Arc<ControllerService>> { self.controller.lock().unwrap().clone().ok_or_else(||anyhow::anyhow!("console is closed")) }
    pub fn close_window(&self, window:u64) {
        self.clear_direct_presenters(window);
        self.mailbox.clear_window(window);
        let binding={let mut windows=self.windows.lock().unwrap();self.cancelled.lock().unwrap().insert(window);windows.remove(&window)};
        if let Some(b)=binding {
            b.live.store(false,Ordering::Release);
            if let Some(player)=&b.audio{player.stop();}
            if let Some(mic)=&b.mic{mic.stop();}
            b.cancel.notify_one();
            if let Ok(s)=self.service() { let sid=b.sid.load(Ordering::Acquire); if sid!=0 { s.disconnect(sid); } }
        }
    }
    pub fn close_console(&self) {
        let windows:Vec<_>=self.windows.lock().unwrap().keys().copied().collect(); for w in windows { self.close_window(w); }
        self.controller.lock().unwrap().take();
        self.hub.send_modify(|s|s.console=false);
    }
    pub fn submit(self:&Arc<Self>, request:Value) {
        // Input, ACK and cancellation execute in caller order. Spawning a task
        // per key edge would allow keyup/releaseAll to overtake an earlier keydown.
        if matches!(request["op"].as_str(),Some("input"|"ackWindow"|"ack"|"command"|"closeWindow"|"audio"|"mic")) {
            let id=request["id"].as_u64().unwrap_or(0);let result=self.fast(&request);
            if id!=0 {self.mailbox.event(0,match result {Ok(v)=>json!({"type":"reply","id":id,"ok":true,"value":v}),Err(e)=>json!({"type":"reply","id":id,"ok":false,"error":format!("{e:#}")})});}return;
        }
        let client=self.clone(); self.rt.spawn(async move {
            let id=request["id"].as_u64().unwrap_or(0);
            let result=client.execute(&request).await;
            if id!=0 { client.mailbox.event(0,match result { Ok(value)=>json!({"type":"reply","id":id,"ok":true,"value":value}),Err(e)=>json!({"type":"reply","id":id,"ok":false,"error":format!("{e:#}")}) }); }
        });
    }
    fn fast(&self,r:&Value)->Result<Value>{
        match r["op"].as_str().unwrap_or("") {
            "mic"=>{
                let window=r["window"].as_u64().unwrap_or(0);let enabled=r["enabled"].as_bool().unwrap_or(false);
                ensure!(!self.isolated||!enabled,"isolated tests do not capture the physical microphone");let sid=self.window_sid(window)?;
                if let Some(mic)=self.windows.lock().unwrap().get(&window).and_then(|b|b.mic.clone()){mic.enabled(enabled);}
                self.service()?.command(Command::Mic{sid,enabled}).map_err(|e|anyhow::anyhow!("{e:?}"))?;
            }
            "audio"=>{
                let window=r["window"].as_u64().unwrap_or(0);let enabled=r["enabled"].as_bool().unwrap_or(true);let volume=r["volume"].as_f64().unwrap_or(1.0) as f32;
                let sid=self.window_sid(window)?;
                if let Some(player)=self.windows.lock().unwrap().get(&window).and_then(|b|b.audio.clone()){player.enabled(enabled);player.volume(volume);}
                self.service()?.command(Command::Audio{sid,enabled}).map_err(|e|anyhow::anyhow!("{e:?}"))?;
            }
            "closeWindow"=>self.close_window(r["window"].as_u64().unwrap_or(0)),
            "input"=>{let sid=self.window_sid(r["window"].as_u64().unwrap_or(0))?;let event:airhand_proto::session::InputEvent=serde_json::from_value(r["event"].clone())?;
                self.service()?.command(Command::Input{sid,events:vec![event]}).map_err(|e|anyhow::anyhow!("{e:?}"))?;}
            "ackWindow"=>{let sid=self.window_sid(r["window"].as_u64().unwrap_or(0))?;self.service()?.ack(sid,r["stream"].as_u64().unwrap_or(0) as u8,r["seq"].as_u64().unwrap_or(0) as u32).map_err(|e|anyhow::anyhow!("{e:?}"))?;}
            "ack"=>{self.service()?.ack(r["sid"].as_u64().unwrap_or(0) as u32,r["stream"].as_u64().unwrap_or(0) as u8,r["seq"].as_u64().unwrap_or(0) as u32).map_err(|e|anyhow::anyhow!("{e:?}"))?;}
            "command"=>{let command:Command=serde_json::from_value(r["command"].clone())?;self.service()?.command(command).map_err(|e|anyhow::anyhow!("{e:?}"))?;}
            _=>bail!("invalid immediate command")
        }Ok(Value::Null)
    }
    async fn execute(self:&Arc<Self>, r:&Value) -> Result<Value> {
        match r["op"].as_str().unwrap_or("") {
            "openConsole"=>{ let c=self.clone(); tokio::task::spawn_blocking(move||c.open_console()).await??; Ok(Value::Null) }
            "closeConsole"=>{let c=self.clone();tokio::task::spawn_blocking(move||{c.close_console();drop(c.saves.lock().unwrap());}).await?;Ok(Value::Null)}
            "host"=>{self.publish_host(r["reveal"].as_bool().unwrap_or(false));Ok(Value::Null)}
            "relayRttMs"=>Ok(json!(self.service()?.relay_rtt().map(|rtt| rtt.as_secs_f64() * 1000.0))),
            "server"=>Ok(serde_json::to_value(tokio::task::spawn_blocking(config::server_config).await?)?),
            "validateServer"=>Ok(serde_json::to_value(config::ServerChoice::new(r["server"].as_str().unwrap_or(""),r["fingerprint"].as_str().unwrap_or(""))?)?),
            "offerFiles"=>{
                ensure!(!self.isolated,"isolated validation cannot announce user files");
                let window=r["window"].as_u64().ok_or_else(||anyhow::anyhow!("missing target window"))?;
                let sid=self.window_sid(window)?;
                let paths:Vec<std::path::PathBuf>=r["paths"].as_array().ok_or_else(||anyhow::anyhow!("select files first"))?.iter().map(|p|p.as_str().map(std::path::PathBuf::from).ok_or_else(||anyhow::anyhow!("invalid file path"))).collect::<Result<_>>()?;
                ensure!(!paths.is_empty()&&paths.iter().all(|p|p.is_absolute()),"select absolute local file paths");
                let selected=paths.len();
                let provider=tokio::task::spawn_blocking(move||airhand_link::files::LocalFs::new(&paths)).await?;
                let entries=airhand_link::files::Provider::items(&provider);
                if entries.is_empty() { return Ok(json!({"count":0,"skipped":selected})); }
                ensure!(self.window_sid(window)?==sid,"target session changed while preparing the file announcement");
                let count=entries.len();
                let observed = ObservedOffer { files: provider, mailbox: Arc::downgrade(&self.mailbox),
                    window, offer: r["offer"].as_u64().unwrap_or(0) };
                self.service()?.offer_files(sid,Arc::new(observed)).map_err(|e|anyhow::anyhow!("{e:?}"))?;
                Ok(json!({"count":count,"skipped":selected-count}))
            }
            "settings"=>{
                let c=self.clone();tokio::task::spawn_blocking(move||{
                    let host_present=c.host.lock().unwrap().is_some();
                    let s=c.hub.borrow();let reachable=host_present&&!s.service.is_some_and(|v|!v.connected);
                    let autostart=if c.service_mode{s.service.and_then(|v|v.connected.then_some(v.autostart))}else if !development_mode()&&!c.isolated&&host_present{Some(config::settings().autostart)}else{None};
                    Ok(json!({"version":config::VERSION,"updateRepo":crate::update::REPO,"hostName":std::env::var("COMPUTERNAME").unwrap_or_default(),"forceRelay":config::force_relay(),"server":config::server_config(),
                        "autostart":autostart,"lockOnEnd":if reachable{s.host.lock_on_end}else{None},"remoteTerminal":if reachable{s.host.remote_terminal}else{None},
                        "diagnosticsEnabled":if reachable{s.host.diagnostics_enabled}else{None}}))
                }).await?
            }
            "setAutostart"=>{
                ensure!(!development_mode()&&!self.isolated,"autostart is only available in installed mode");
                let on=r["on"].as_bool().ok_or_else(||anyhow::anyhow!("missing autostart value"))?;let c=self.clone();
                tokio::task::spawn_blocking(move||->Result<Value>{
                    let _save=c.saves.lock().unwrap();
                    if c.service_mode {
                        let host=c.host.lock().unwrap();
                        ensure!(c.hub.borrow().service.is_some_and(|s|s.connected),"host service is unavailable");
                        if let Some(Host::Service(link))=host.as_ref(){link.send(winsvc::ipc::ToAgent::SetAutostart{on});}
                        let until=Instant::now()+Duration::from_secs(5);
                        while c.hub.borrow().service.and_then(|s|s.connected.then_some(s.autostart))!=Some(on){
                            ensure!(Instant::now()<until,"autostart preference was not acknowledged");std::thread::sleep(Duration::from_millis(25));
                        }
                    } else {
                        winsvc::user::choose_autostart(on)?;
                        config::save_autostart(on)?;
                    }
                    c.publish_host(false);
                    Ok(json!(on))
                }).await?
            }
            "setHostSetting"=>{
                let on=r["on"].as_bool().ok_or_else(||anyhow::anyhow!("missing setting value"))?;let c=self.clone();
                tokio::task::spawn_blocking(move||->Result<Value>{
                    let _save=c.saves.lock().unwrap();
                    {let host=c.host.lock().unwrap();match host.as_ref(){
                        Some(Host::Local(_))=>crate::host::set_lock_on_end(&c.hub,on)?,
                        Some(Host::Service(link))=>{ensure!(c.hub.borrow().service.is_some_and(|s|s.connected),"host service is unavailable");link.send(winsvc::ipc::ToAgent::SetLockOnEnd{on});},
                        None=>bail!("local host is not enabled in this runtime mode")
                    }}
                    let until=Instant::now()+Duration::from_secs(5);
                    while c.hub.borrow().host.lock_on_end!=Some(on){ensure!(Instant::now()<until,"lock preference was not acknowledged");std::thread::sleep(Duration::from_millis(25));}
                    Ok(json!(on))
                }).await?
            }
            "setDiagnostics"=>{
                let on=r["on"].as_bool().ok_or_else(||anyhow::anyhow!("missing diagnostics value"))?;let c=self.clone();
                tokio::task::spawn_blocking(move||->Result<Value>{
                    let _save=c.saves.lock().unwrap();
                    {
                        let host=c.host.lock().unwrap();
                        match host.as_ref(){
                            Some(Host::Local(_))=>{
                                crate::host::set_diagnostics(on)?;
                                c.hub.send_modify(|s|s.host.diagnostics_enabled=Some(on));
                            }
                            Some(Host::Service(link))=>{
                                ensure!(c.hub.borrow().service.is_some_and(|s|s.connected),"host service is unavailable");
                                link.send(winsvc::ipc::ToAgent::SetDiagnostics{on});
                            }
                            None=>return Ok(json!({"enabled":on,"hostConfigured":false})),
                        }
                    }
                    let until=Instant::now()+Duration::from_secs(5);
                    while c.hub.borrow().host.diagnostics_enabled!=Some(on){
                        ensure!(Instant::now()<until,"host diagnostics setting was not acknowledged");
                        std::thread::sleep(Duration::from_millis(25));
                    }
                    Ok(json!({"enabled":on,"hostConfigured":true}))
                }).await?
            }
            "setForceRelay"=>{
                let on=r["on"].as_bool().ok_or_else(||anyhow::anyhow!("missing network preference"))?;let c=self.clone();
                tokio::task::spawn_blocking(move||->Result<Value>{
                    let _save=c.saves.lock().unwrap();
                    if c.service_mode {let host=c.host.lock().unwrap();ensure!(c.hub.borrow().service.is_some_and(|s|s.connected),"host service is unavailable");if let Some(Host::Service(link))=host.as_ref(){link.send(winsvc::ipc::ToAgent::SetForceRelay{on});}}
                    else{config::save_force_relay(on)?;}
                    let until=Instant::now()+Duration::from_secs(5);while config::force_relay()!=on{ensure!(Instant::now()<until,"network preference was not saved");std::thread::sleep(Duration::from_millis(25));}
                    if let Ok(service)=c.service(){for b in c.windows.lock().unwrap().values(){let sid=b.sid.load(Ordering::Acquire);if sid!=0{let _=service.command(Command::ForceRelay{sid,on});}}}
                    Ok(json!(on))
                }).await?
            }
            "setServer"=>{
                let choice=config::ServerChoice::new(r["server"].as_str().unwrap_or(""),r["fingerprint"].as_str().unwrap_or(""))?;let c=self.clone();
                tokio::task::spawn_blocking(move||->Result<Value>{
                    let _save=c.saves.lock().unwrap();
                    if config::ServerChoice::of(&config::link())!=choice {
                        if c.service_mode {let host=c.host.lock().unwrap();ensure!(c.hub.borrow().service.is_some_and(|s|s.connected),"host service is unavailable");if let Some(Host::Service(link))=host.as_ref(){link.send(winsvc::ipc::ToAgent::SetServer{server:choice.server.clone(),fingerprint:choice.fingerprint.clone()});}}
                        else{config::set_server(&choice)?;}
                        let until=Instant::now()+Duration::from_secs(5);while config::ServerChoice::of(&config::link())!=choice{ensure!(Instant::now()<until,"server settings were not applied");std::thread::sleep(Duration::from_millis(25));}
                        let routes:Vec<_>=c.windows.lock().unwrap().keys().copied().collect();
                        for window in routes {c.close_window(window);c.mailbox.event(window,json!({"type":"session","event":{"type":"closed","reason":airhand_link::Problem::failed("server settings changed"),"retry":true}}));}
                        let mut controller=c.controller.lock().unwrap();if controller.take().is_some(){let(identity,key)=config::controller_identity();ensure!(key.is_none(),"controller identity is unavailable");c.start_controller(&mut controller,identity);}
                    }
                    Ok(serde_json::to_value(config::server_config())?)
                }).await?
            }
            "hostAction"=>{
                let pairing=r["action"].as_str()==Some("newPairing");ensure!(pairing||r["action"].as_str()==Some("newCode"),"invalid host action");
                let mut status=self.hub.subscribe();let before=status.borrow_and_update().host.clone();
                ensure!(before.code.is_some(),"local host is unavailable");
                {let host=self.host.lock().unwrap();match host.as_ref(){
                    Some(Host::Local(h))=>if pairing{let gate=h.gate().clone();self.rt.spawn_blocking(move||gate.new_pairing_code());}else{h.send(crate::host::HostCmd::NewCode);},
                    Some(Host::Service(link))=>link.send(if pairing{winsvc::ipc::ToAgent::NewPairingCode}else{winsvc::ipc::ToAgent::NewCode}),None=>bail!("local host is unavailable")
                }}
                let applied=status.wait_for(|s|if pairing{s.host.pairing.is_some()&&(s.host.pairing!=before.pairing||(before.pairing_locked&&!s.host.pairing_locked))}else{s.host.code.is_some()&&s.host.code!=before.code});
                tokio::time::timeout(Duration::from_secs(15),applied).await??;self.publish_host(false);Ok(Value::Null)
            }
            "capabilities"=>{
                let decoders=tokio::task::spawn_blocking(crate::native::native_decoders).await?;Ok(json!({"decoders":decoders,"development":development_mode(),"supportsTemporaryControl":true}))
            }
            "devices"=>Ok(serde_json::to_value(tokio::task::spawn_blocking(devices::try_load).await??)?),
            "watchDevices"=>{
                ensure!(!self.isolated,"isolated validation cannot subscribe real device metadata");
                let devices:Vec<airhand_link::controller::WatchedDevice>=serde_json::from_value(r["devices"].clone())?;
                self.service()?.watch_devices(devices).map_err(|e|anyhow::anyhow!("{e:?}"))?;Ok(Value::Null)
            }
            "devicePreview"=>{
                ensure!(!self.isolated,"isolated validation cannot request a real device preview");
                let code=u32::try_from(r["code"].as_u64().ok_or_else(||anyhow::anyhow!("missing device code"))?)?;
                self.service()?.preview_device(code).map_err(|e|anyhow::anyhow!("{e:?}"))?;Ok(Value::Null)
            }
            "revokePairing"=>{
                ensure!(!self.isolated,"isolated validation cannot revoke a real pairing");
                let key=airhand_link::secure::unhex32(r["key"].as_str().unwrap_or("")).ok_or_else(||anyhow::anyhow!("invalid controller identity"))?;
                let encoded=airhand_link::secure::hex(&key);let since=r["since"].as_i64().ok_or_else(||anyhow::anyhow!("missing pairing generation"))?;
                let mut status=self.hub.subscribe();
                {let s=status.borrow_and_update();ensure!(s.service.is_none_or(|v|v.connected)&&s.host.paired_controllers.iter().any(|p|p.key==encoded&&p.since==since),"the selected pairing is no longer available");}
                let gate={let host=self.host.lock().unwrap();match host.as_ref(){
                    Some(Host::Local(h))=>Some(h.gate().clone()),
                    Some(Host::Service(link))=>{link.send(winsvc::ipc::ToAgent::RevokePairing{key,since});None},
                    None=>bail!("local host is unavailable")
                }};
                if let Some(gate)=gate {ensure!(tokio::task::spawn_blocking(move||gate.revoke_pairing(key,since)).await??,"the selected pairing is no longer available");}
                else {
                    let updated=status.wait_for(|s|s.service.is_none_or(|v|!v.connected)||!s.host.paired_controllers.iter().any(|p|p.key==encoded&&p.since==since));
                    let s=tokio::time::timeout(Duration::from_secs(5),updated).await??;
                    ensure!(s.service.is_some_and(|v|v.connected),"local host disconnected before pairing revocation was acknowledged");
                }
                self.publish_host(false);Ok(Value::Null)
            }
            "saveDevices"=>{
                let list:Vec<devices::Device>=serde_json::from_value(r["devices"].clone())?;let c=self.clone();
                tokio::task::spawn_blocking(move||c.save_devices(list)).await??;Ok(Value::Null)
            }
            "saveQuality"=>{
                let code=r["code"].as_str().unwrap_or("").to_string();ensure!(devices::valid_code(&code),"invalid device code");
                let identity=r["hostKey"].as_str().map(str::to_string);let quality:airhand_proto::session::QualitySettings=serde_json::from_value(r["quality"].clone())?;
                ensure!((1..=120).contains(&quality.fps)&&(100..=100000).contains(&quality.bitrate_kbps)&&quality.max_short<=8192,"unsupported quality bounds");
                let c=self.clone();tokio::task::spawn_blocking(move||->Result<()> {
                    let _save=c.saves.lock().unwrap();let mut list=devices::load();
                    let Some(device)=list.iter_mut().find(|d|d.code==code)else{return Ok(())};
                    ensure!(device.host_key==identity,"device identity changed; quality was not saved");
                    device.quality=Some(quality);c.save_devices(list)
                }).await??;Ok(Value::Null)
            }
            "editDevice"=>{
                let code=r["code"].as_str().unwrap_or("").to_string();ensure!(devices::valid_code(&code),"invalid device code");
                let identity=r["hostKey"].as_str().map(str::to_string);
                let alias=r["alias"].as_str().unwrap_or("").trim().to_string();ensure!(alias.encode_utf16().count()<=60,"device alias is too long");
                let forget=r["forget"].as_bool().unwrap_or(false);let c=self.clone();
                tokio::task::spawn_blocking(move||->Result<()> {
                    // Reload under the same save lock as connection completion.
                    // Editing one alias must not replace a stale UI device list.
                    let _save=c.saves.lock().unwrap();let mut list=devices::load();
                    let index=list.iter().position(|d|d.code==code).ok_or_else(||anyhow::anyhow!("device no longer exists"))?;
                    ensure!(list[index].host_key==identity,"device identity changed; reopen its details");
                    if forget {list.remove(index);}else{list[index].alias=if alias.is_empty()||alias==list[index].name{None}else{Some(alias)};}
                    c.save_devices(list)
                }).await??;Ok(Value::Null)
            }
            "connect"=>self.connect(r).await,
            "closeWindow"=>{self.close_window(r["window"].as_u64().unwrap_or(0));Ok(Value::Null)}
            "command"=>{ let cmd:Command=serde_json::from_value(r["command"].clone())?; self.service()?.command(cmd).map_err(|e|anyhow::anyhow!("{e:?}"))?;Ok(Value::Null) }
            "ack"=>{self.service()?.ack(r["sid"].as_u64().unwrap_or(0) as u32,r["stream"].as_u64().unwrap_or(0) as u8,r["seq"].as_u64().unwrap_or(0) as u32).map_err(|e|anyhow::anyhow!("{e:?}"))?;Ok(Value::Null)}
            "ackWindow"=>{
                let sid=self.window_sid(r["window"].as_u64().unwrap_or(0))?;
                self.service()?.ack(sid,r["stream"].as_u64().unwrap_or(0) as u8,r["seq"].as_u64().unwrap_or(0) as u32).map_err(|e|anyhow::anyhow!("{e:?}"))?;Ok(Value::Null)
            }
            "input"=>{
                let sid=self.window_sid(r["window"].as_u64().unwrap_or(0))?;
                let event:airhand_proto::session::InputEvent=serde_json::from_value(r["event"].clone())?;
                self.service()?.command(Command::Input { sid,events:vec![event] }).map_err(|e|anyhow::anyhow!("{e:?}"))?;Ok(Value::Null)
            }
            "kick"=>{
                match self.host.lock().unwrap().as_ref(){Some(Host::Local(host))=>host.send(crate::host::HostCmd::KickAll),Some(Host::Service(link))=>link.send(winsvc::ipc::ToAgent::KickAll),None=>bail!("host is stopped")};Ok(Value::Null)
            }
            "remoteTerminal"=>{
                ensure!(self.host.lock().unwrap().is_some(),"local host is not enabled in this runtime mode");
                let on=r["on"].as_bool().ok_or_else(||anyhow::anyhow!("missing terminal preference"))?;let c=self.clone();
                tokio::task::spawn_blocking(move||->Result<()> {
                    if c.service_mode {if let Some(Host::Service(link))=c.host.lock().unwrap().as_ref(){link.send(winsvc::ipc::ToAgent::SetRemoteTerminal {on});}}
                    else {config::save_remote_terminal(on)?;crate::host::terminal::set_allowed(on);c.hub.send_modify(|s|s.host.remote_terminal=Some(on));}
                    let until=Instant::now()+Duration::from_secs(5);while c.hub.borrow().host.remote_terminal!=Some(on){ensure!(Instant::now()<until,"terminal preference was not acknowledged");std::thread::sleep(Duration::from_millis(25));}Ok(())
                }).await??;Ok(Value::Null)
            }
            "exit"=>{
                let c=self.clone(); tokio::task::spawn_blocking(move||->Result<()> {
                    if c.service_mode {
                        winsvc::stop()?; let until=Instant::now()+Duration::from_secs(10);
                        while !matches!(winsvc::state(),winsvc::State::Missing|winsvc::State::Stopped) {
                            ensure!(Instant::now()<until,"Airhand service did not stop; the client remains open"); std::thread::sleep(Duration::from_millis(50));
                        }
                    }
                    c.close_console(); drop(c.saves.lock().unwrap()); c.host.lock().unwrap().take(); Ok(())
                }).await??; Ok(Value::Null)
            }
            _=>bail!("unsupported Windows client command"),
        }
    }
    fn window_sid(&self, window:u64)->Result<u32>{let windows=self.windows.lock().unwrap();let b=windows.get(&window).ok_or_else(||anyhow::anyhow!("window is closed"))?;let sid=b.sid.load(Ordering::Acquire);ensure!(sid!=0&&b.live.load(Ordering::Acquire),"session is not connected");Ok(sid)}
    fn clear_device_resume(&self, code: &str) {
        let _save = self.saves.lock().unwrap();
        let mut list = devices::load();
        let Some(device) = list.iter_mut().find(|d| d.code == code) else { return };
        if device.resume.is_none() { return; }
        device.resume = None;
        let _ = self.save_devices(list);
    }
    fn save_devices(&self, list: Vec<devices::Device>) -> Result<()> {
        let mut expected = devices::normalize(list);
        let stored = devices::for_file(expected.clone())?;
        if self.service_mode {
            ensure!(
                self.hub.borrow().service.is_some_and(|s| s.connected),
                "service is not reachable for saving devices"
            );
            normalize_device_save_readback(&mut expected);
            if let Some(Host::Service(link)) = self.host.lock().unwrap().as_ref() {
                link.send(winsvc::ipc::ToAgent::SaveDevices { devices: stored });
            }
            let until = Instant::now() + Duration::from_secs(6);
            while !devices::try_load().is_ok_and(|saved| saved == expected) {
                ensure!(Instant::now() < until, "device save was not acknowledged");
                std::thread::sleep(Duration::from_millis(25));
            }
        } else {
            config::save_devices(&stored)?;
        }
        Ok(())
    }
    fn check_outgoing_allowed(&self, target_code: &str) -> Result<()> {
        let s = self.hub.borrow();
        outgoing_connect_guard(self.isolated, &s, target_code)
    }
    async fn connect(self:&Arc<Self>, r:&Value) -> Result<Value> {
        let window=r["window"].as_u64().ok_or_else(||anyhow::anyhow!("missing window id"))?;
        let code=r["code"].as_str().unwrap_or("").to_string(); ensure!(devices::valid_code(&code),"invalid control code");
        let temporary=temporary_control(r)?;
        self.check_outgoing_allowed(&code)?;
        let service=self.service()?; let mut options:ConnectOptions=serde_json::from_value(r["options"].clone())?;
        options.force_relay=tokio::task::spawn_blocking(config::force_relay).await?;
        let saved=tokio::task::spawn_blocking(devices::load).await?;
        let auto_retry = r["autoRetry"].as_bool().unwrap_or(false);
        let fresh = r["fresh"].as_bool() == Some(true);
        let used_resume=restore_connection_credentials(
            &mut options,
            saved.iter().find(|d|d.code==code),
            fresh,
            temporary,
        );
        let quality=options.settings;
        let player=if self.isolated||options.terminal{None}else{let mailbox=self.mailbox.clone();Some(audio::AudioPlayer::new(options.audio,Arc::new(move|state|mailbox.event(window,state)))?)};
        let live=Arc::new(AtomicBool::new(true)); let sid=Arc::new(AtomicU32::new(0)); let cancel=Arc::new(tokio::sync::Notify::new());
        let microphone=if self.isolated||options.terminal{None}else{let mailbox=self.mailbox.clone();Some(audio::Microphone::new(Arc::downgrade(&service),sid.clone(),Arc::new(move|state|mailbox.event(window,state)))?)};
        {
            let mut windows=self.windows.lock().unwrap(); ensure!(!self.cancelled.lock().unwrap().contains(&window),"connection cancelled before startup"); ensure!(options.terminal||!windows.values().any(|b|b.code==code&&!b.terminal),"this device already has a desktop window");
            ensure!(!windows.contains_key(&window),"window id already exists");
            windows.insert(window,Binding { live:live.clone(),sid:sid.clone(),code:code.clone(),terminal:options.terminal,cancel:cancel.clone(),audio:player.clone(),mic:microphone.clone() });
        }
        let ended=Arc::new(Mutex::new(None));
        let cancel_reason=||{ended.lock().unwrap().as_ref().map(|(reason,retry)|format!("{} {reason:?}",if *retry {""}else{"nonRetryable"})).unwrap_or_else(||"connection cancelled by window close".into())};
        let terminal=options.terminal;
        let ui = Arc::new(Ui {
            window,
            code: code.clone(),
            temporary,
            client: Arc::downgrade(self),
            mailbox: self.mailbox.clone(),
            live: live.clone(),
            sid,
            service: Arc::downgrade(&service),
            ended: ended.clone(),
            audio: player,
            mic: microphone,
            awake: (!terminal).then(std::sync::OnceLock::new),
        });
        let retry_options=options.clone();
        let make_frontend=||Frontend::Desktop { clipboard:Box::new(crate::clipboard::ClipSync::new()),sync:!self.isolated&&!terminal };
        let result=tokio::select! { result=service.connect(&code,options,ui.clone(),make_frontend())=>result,
            _=cancel.notified()=>{bail!("connection cancelled by window close");} };
        let result=match result {
            Err(e) if used_resume && matches!(e, airhand_link::Problem::Kicked | airhand_link::Problem::CodeChanged) => {
                if !temporary {
                    let c=self.clone(); let device_code=code.clone();
                    let _=tokio::task::spawn_blocking(move||c.clear_device_resume(&device_code)).await;
                }
                if !auto_retry && matches!(e, airhand_link::Problem::Kicked) && live.load(Ordering::Acquire) {
                    let mut fallback=retry_options;
                    fallback.resume=None;
                    tokio::select! {
                        retry_res=service.connect(&code,fallback,ui,make_frontend())=>retry_res,
                        _=cancel.notified()=>{bail!("connection cancelled by window close");}
                    }
                } else {
                    Err(e)
                }
            }
            other => other,
        };
        match result {
            Ok(info)=>{
                if !live.load(Ordering::Acquire) { service.disconnect(info.sid);self.close_window(window);bail!("{}",cancel_reason()); }
                if let Err(err)=self.check_outgoing_allowed(&code) { service.disconnect(info.sid);self.close_window(window);return Err(err); }
                if let Some(update) = connected_device_update(temporary, &code, &info, (!terminal).then_some(quality)) {
                    let client = self.clone();
                    let save = tokio::task::spawn_blocking(move || -> Result<()> {
                        let _save = client.saves.lock().unwrap();
                        let mut list = devices::load();
                        let last_used = std::time::SystemTime::now()
                            .duration_since(std::time::UNIX_EPOCH)?.as_millis() as i64;
                        update(&mut list, last_used);
                        client.save_devices(list)
                    }).await?;
                    if let Err(error)=save {self.mailbox.event(window,json!({"type":"saveError","error":format!("{error:#}")}));}
                }
                if !live.load(Ordering::Acquire) {service.disconnect(info.sid);self.close_window(window);bail!("{}",cancel_reason());}
                let value=serde_json::to_value(&info)?; self.mailbox.event(window,json!({"type":"connected","info":value})); Ok(value)
            }
            Err(e)=>{self.close_window(window);bail!("{e:?}")}
        }
    }
}
impl Drop for WindowsClient { fn drop(&mut self) { self.close_console(); self.host.lock().unwrap().take(); } }

fn normalize_device_save_readback(expected: &mut [devices::Device]) {
    // Preserve the ordering sent to the service even when two timestamps
    // round down to the same second. The file also omits live cursor rendering.
    for device in expected {
        device.last_used = devices::from_millis(device.last_used)
            .as_ref()
            .and_then(devices::to_millis)
            .unwrap_or_default();
        if let Some(quality) = &mut device.quality {
            quality.draw_cursor = false;
            quality.codec = quality.codec.or_h264();
        }
    }
}

fn temporary_control(request: &Value) -> Result<bool> {
    match request.get("temporary") {
        None => Ok(false),
        Some(value) => value.as_bool().ok_or_else(|| anyhow::anyhow!("temporary must be a boolean")),
    }
}

fn connected_device_update(
    temporary: bool, code: &str, info: &SessionInfo, quality: Option<QualitySettings>,
) -> Option<impl FnOnce(&mut Vec<devices::Device>, i64) + use<>> {
    if temporary {
        return None;
    }
    // SessionInfo.code is formatted for display. Keep the validated request key.
    let code = code.to_owned();
    let (name, os, resume, host_key) =
        (info.host_name.clone(), info.host_os.clone(), info.resume, info.host_key.clone());
    Some(move |list: &mut Vec<devices::Device>, last_used| {
        let mut device = if let Some(index) = list.iter().position(|d| d.code == code) {
            let device = list.remove(index);
            list.retain(|d| d.code != code);
            device
        } else {
            devices::Device {
                code, alias: None, name: String::new(), os: String::new(), resume: None,
                host_key: None, last_used: 0, quality: None, mouse: None, swap_ctrl_command: false,
            }
        };
        device.name = name;
        device.os = os;
        device.resume = Some(resume);
        device.host_key = Some(host_key);
        device.last_used = last_used;
        if let Some(quality) = quality {
            device.quality = Some(quality);
        }
        list.push(device);
    })
}

fn restore_connection_credentials(
    options: &mut ConnectOptions, saved: Option<&devices::Device>, fresh: bool, temporary: bool,
) -> bool {
    // The temporary session may present its own in-memory token and host key.
    // A fresh request or an explicit pairing code takes precedence.
    if temporary {
        if let Some(saved_key) = saved.and_then(|d| d.host_key.as_ref())
            && options.host_key.as_ref() != Some(saved_key)
        {
            options.host_key = Some(saved_key.clone());
            options.resume = None;
        }
        if fresh || options.pairing.is_some() || options.host_key.is_none() {
            options.resume = None;
        }
        if options.resume.is_some() {
            return true;
        }
    }
    if let Some(device) = saved {
        if options.host_key.is_none() {
            options.host_key = device.host_key.clone();
        }
        if options.pairing.is_none() && !fresh && device.resume.is_some() {
            options.resume = device.resume;
            return true;
        }
    }
    false
}

fn outgoing_connect_guard(isolated: bool, s: &status::AppStatus, target_code: &str) -> Result<()> {
    if isolated {
        return Ok(());
    }
    let reachable = !s.service.is_some_and(|service| !service.connected);
    if !reachable {
        return Ok(());
    }
    ensure!(
        !s.host.controllers.iter().any(|c| !c.terminal),
        "nonRetryable incomingControlActive"
    );
    ensure!(
        !s.host.code.is_some_and(|local| format!("{local:06}") == target_code),
        "nonRetryable selfControl"
    );
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::{
        ConnectOptions, DIRECT_FRAME_META_LEN, Mailbox, QualitySettings, SessionInfo,
        connected_device_update, finish_direct_frame, normalize_device_save_readback,
        outgoing_connect_guard, restore_connection_credentials, temporary_control,
    };
    use crate::status::{AppStatus, Controller, ServiceStatus};
    use airhand_proto::signal::Peer;
    use serde_json::json;
    use std::net::{IpAddr, Ipv4Addr};
    use std::sync::atomic::AtomicBool;
    use std::time::Duration;

    #[test]
    fn temporary_control_is_explicit_and_defaults_to_regular_connection() {
        assert!(!temporary_control(&json!({"op":"connect"})).unwrap());
        assert!(!temporary_control(&json!({"temporary":false})).unwrap());
        assert!(temporary_control(&json!({"temporary":true})).unwrap());
        assert!(temporary_control(&json!({"temporary":"true"})).is_err());
        assert!(temporary_control(&json!({"temporary":null})).is_err());
    }

    #[test]
    fn temporary_connection_uses_session_resume_without_discarding_saved_trust() {
        let fingerprint = "a".repeat(64);
        let stored_resume = [1u8; 16];
        let saved = serde_json::from_value(json!({
            "code":"123456", "hostKey":fingerprint, "resume":stored_resume,
        })).unwrap();
        for terminal in [false, true] {
            let options = ConnectOptions { terminal, ..Default::default() };
            let mut first = options.clone();
            assert!(restore_connection_credentials(&mut first, Some(&saved), false, true));
            assert_eq!(first.host_key.as_deref(), Some(fingerprint.as_str()));
            assert_eq!(first.resume, Some(stored_resume));

            let session = ConnectOptions {
                host_key: Some(fingerprint.clone()), resume: Some([2; 16]), ..options.clone()
            };
            let mut resumed = session.clone();
            assert!(restore_connection_credentials(&mut resumed, Some(&saved), false, true));
            assert_eq!(resumed, session);
            assert!(restore_connection_credentials(&mut resumed, None, false, true));
            assert_eq!(resumed, session);

            let mut mismatched = ConnectOptions {
                host_key: Some("b".repeat(64)), ..session.clone()
            };
            assert!(restore_connection_credentials(&mut mismatched, Some(&saved), false, true));
            assert_eq!(mismatched.host_key, session.host_key);
            assert_eq!(mismatched.resume, Some(stored_resume));

            let mut fresh = session.clone();
            assert!(!restore_connection_credentials(&mut fresh, Some(&saved), true, true));
            assert_eq!(fresh.resume, None);
            assert_eq!(fresh.host_key, session.host_key);

            let mut pairing = ConnectOptions { pairing: Some("012345".into()), ..session.clone() };
            assert!(!restore_connection_credentials(&mut pairing, Some(&saved), false, true));
            assert_eq!(pairing.resume, None);

            let mut unpinned = ConnectOptions { resume: session.resume, ..options };
            assert!(!restore_connection_credentials(&mut unpinned, None, false, true));
            assert_eq!(unpinned.resume, None);
        }
    }

    #[test]
    fn temporary_desktop_and_terminal_connections_leave_device_records_untouched() {
        let info = SessionInfo {
            sid: 1, native_window: false, code: "123 456".into(), host_name: "Connected".into(),
            host_os: "Windows".into(), resume: [2; 16], host_key: "a".repeat(64), safety: "1234".into(),
        };
        let saved: crate::devices::Device = serde_json::from_value(json!({
            "code": "123456", "alias": "Saved alias", "name": "Original name", "lastUsed": 17,
        })).unwrap();
        for quality in [Some(QualitySettings::default()), None] {
            for existing in [Vec::new(), vec![saved.clone()]] {
                let mut list = existing.clone();
                if let Some(update) = connected_device_update(true, "123456", &info, quality) {
                    update(&mut list, 42);
                }
                assert_eq!(list, existing);

                connected_device_update(false, "123456", &info, quality).unwrap()(&mut list, 42);
                assert_eq!(list.len(), 1);
                assert_eq!(list[0].code, "123456");
                assert_eq!(list[0].alias, existing.first().and_then(|d| d.alias.clone()));
                assert_eq!(list[0].name, info.host_name);
                assert_eq!(list[0].resume, Some(info.resume));
                assert_eq!(list[0].host_key.as_deref(), Some(info.host_key.as_str()));
                assert_eq!(list[0].last_used, 42);
                assert_eq!(list[0].quality, quality);
            }
        }
    }

    #[test]
    fn device_save_confirmation_matches_toml_and_checks_bitrate_and_identity() {
        use crate::devices;
        use airhand_proto::session::Codec;
        use toml_edit::{ArrayOfTables, DocumentMut, Item};

        fn read_back(list: &[devices::Device]) -> Vec<devices::Device> {
            let mut entries = ArrayOfTables::new();
            for device in list {
                entries.push(devices::to_table(device).unwrap());
            }
            let mut document = DocumentMut::new();
            document["device"] = Item::ArrayOfTables(entries);
            let saved = document.to_string().parse().unwrap();
            devices::normalize(devices::entries(&saved))
        }

        let info = SessionInfo {
            sid: 1,
            native_window: false,
            code: "123 456".into(),
            host_name: "Remote".into(),
            host_os: "Windows".into(),
            resume: [2; 16],
            host_key: "a".repeat(64),
            safety: "1234".into(),
        };
        let original_quality = QualitySettings {
            draw_cursor: true,
            codec: Codec::Unknown(255),
            ..QualitySettings::default()
        };
        let mut devices = Vec::new();
        connected_device_update(false, "123456", &info, Some(original_quality)).unwrap()(
            &mut devices,
            1_762_597_230_123,
        );
        let read_on_connect = read_back(&devices);
        normalize_device_save_readback(&mut devices);
        assert_eq!(read_on_connect, devices);
        assert_eq!(devices[0].last_used, 1_762_597_230_000);
        assert_eq!(devices[0].quality, Some(QualitySettings::default()));

        devices[0].quality.as_mut().unwrap().bitrate_kbps = 12_000;
        let read_after_bitrate_change = read_back(&devices);
        normalize_device_save_readback(&mut devices);
        assert_eq!(read_after_bitrate_change, devices);
        assert_ne!(read_on_connect, devices);

        devices[0].host_key = Some("b".repeat(64));
        assert_ne!(read_after_bitrate_change, devices);
    }

    #[test]
    fn outgoing_guard_blocks_reverse_control_during_incoming_desktop_and_self_code() {
        let peer = Peer { name: "controller-pc".into(), ip: IpAddr::V4(Ipv4Addr::LOCALHOST) };
        let mut s = AppStatus::default();
        s.host.code = Some(123_456);
        assert!(outgoing_connect_guard(false, &s, "654321").is_ok());
        assert!(outgoing_connect_guard(false, &s, "123456").unwrap_err().to_string().contains("selfControl"));
        assert!(outgoing_connect_guard(true, &s, "123456").is_ok());

        // Terminal-only incoming session does not block outgoing remote control.
        s.host.controllers.push(Controller { session_id: 1, peer: peer.clone(), safety: None, terminal: true });
        assert!(outgoing_connect_guard(false, &s, "654321").is_ok());

        // Incoming desktop control blocks all outgoing connections unless isolated or service unreachable.
        s.host.controllers.push(Controller { session_id: 2, peer, safety: None, terminal: false });
        assert!(outgoing_connect_guard(false, &s, "654321").unwrap_err().to_string().contains("incomingControlActive"));
        assert!(outgoing_connect_guard(true, &s, "654321").is_ok());

        s.service = Some(ServiceStatus { connected: false, running: true, elsewhere: false, autostart: true });
        assert!(outgoing_connect_guard(false, &s, "654321").is_ok());
    }

    #[test]
    fn mailbox_overflow_gates_broken_deltas_and_lets_keyframe_preempt() {
        let mailbox = Mailbox::default();
        assert!(mailbox.frame(1, 0, true, vec![1; 32]));
        for i in 1..16u8 {
            assert!(mailbox.frame(1, 0, false, vec![i; 32]));
        }
        // 17th frame (delta) overflows and latches keyframe gating for (window=1, stream=0).
        assert!(!mailbox.frame(1, 0, false, vec![99; 32]));
        let mut out = [0u8; 64];
        assert_eq!(mailbox.read(&mut out), Some((1, 2, 32, true)));
        // Even with free capacity, unreferenced deltas must not enter after a drop.
        assert!(!mailbox.frame(1, 0, false, vec![100; 32]));
        // Another stream on the same window is unaffected while space exists.
        assert!(mailbox.frame(1, 1, true, vec![7; 32]));
        // Even while all 16 slots are full, a recovery keyframe for (1, 0) evicts stale (1, 0) frames and succeeds.
        assert!(mailbox.frame(1, 0, true, vec![42; 32]));
        assert!(mailbox.frame(1, 0, false, vec![43; 32]));
        mailbox.clear_window(1);
        assert!(mailbox.read(&mut out).is_none());
    }

    #[test]
    fn rejected_direct_frame_returns_credit_for_recovery_keyframe() {
        let flow = airhand_link::flow::Flow::default();
        let stop = AtomicBool::new(false);
        // A first keyframe can exceed the normal window while nothing is pending.
        let bytes = airhand_link::flow::MAX_INFLIGHT_BYTES;
        assert!(flow.wait_room(bytes, &stop, Duration::ZERO));
        let refused = flow.sent(bytes);
        assert!(!flow.wait_room(bytes, &stop, Duration::ZERO));
        let mut requested = false;
        finish_direct_frame(true, || flow.ack(refused, None), || {
            assert!(flow.wait_room(bytes, &stop, Duration::ZERO));
            requested = true;
        });
        assert!(requested);
    }

    #[test]
    fn frame_meta_coalesces_steady_state_deltas_and_preserves_keyframes() {
        let mailbox = Mailbox::default();
        let make_meta = |seq: u32, key: bool, bytes: u64, packets: u32, last_accepted: Option<u32>| {
            let mut m = [0u8; DIRECT_FRAME_META_LEN];
            m[0..4].copy_from_slice(&seq.to_le_bytes());
            m[4..6].copy_from_slice(&1920u16.to_le_bytes());
            m[6..8].copy_from_slice(&1080u16.to_le_bytes());
            m[10] = u8::from(key) | (u8::from(last_accepted == Some(seq)) << 1);
            m[16..24].copy_from_slice(&7u64.to_le_bytes());
            m[24..32].copy_from_slice(&bytes.to_le_bytes());
            m[32..36].copy_from_slice(&packets.to_le_bytes());
            m[36..40].copy_from_slice(&u32::from(key).to_le_bytes());
            let accepted = last_accepted.map_or(0, |last| packets - u32::from(last != seq));
            m[40..44].copy_from_slice(&accepted.to_le_bytes());
            m[44..48].copy_from_slice(&u32::from(key && accepted != 0).to_le_bytes());
            m[48..52].copy_from_slice(&last_accepted.unwrap_or_default().to_le_bytes());
            m
        };
        mailbox.frame_meta(1, 0, make_meta(10, false, 1000, 2, Some(10)));
        mailbox.frame_meta(1, 0, make_meta(12, false, 1500, 3, Some(12)));
        let mut out = [0u8; 64];
        assert_eq!(mailbox.read(&mut out), Some((1, 3, DIRECT_FRAME_META_LEN, true)));
        assert_eq!(u32::from_le_bytes(out[0..4].try_into().unwrap()), 12);
        assert_eq!(u64::from_le_bytes(out[24..32].try_into().unwrap()), 2500);
        assert_eq!(u32::from_le_bytes(out[32..36].try_into().unwrap()), 5);
        assert_eq!(u32::from_le_bytes(out[40..44].try_into().unwrap()), 5);
        assert_eq!(u32::from_le_bytes(out[48..52].try_into().unwrap()), 12);
        assert!(mailbox.read(&mut out).is_none());

        // There were two accepted deltas before the rejected tail. Coalescing
        // additional rejections must preserve both their count and sequence.
        mailbox.frame_meta(1, 0, make_meta(15, false, 900, 3, Some(14)));
        mailbox.frame_meta(1, 0, make_meta(17, false, 600, 2, None));
        assert_eq!(mailbox.read(&mut out), Some((1, 3, DIRECT_FRAME_META_LEN, true)));
        assert_eq!(out[10] & 2, 0);
        assert_eq!(u32::from_le_bytes(out[32..36].try_into().unwrap()), 5);
        assert_eq!(u32::from_le_bytes(out[40..44].try_into().unwrap()), 2);
        assert_eq!(u32::from_le_bytes(out[48..52].try_into().unwrap()), 14);

        // Keyframe meta is never overwritten by subsequent delta rollup:
        mailbox.frame_meta(1, 0, make_meta(20, true, 50_000, 1, Some(20)));
        mailbox.frame_meta(1, 0, make_meta(21, false, 2_000, 1, Some(21)));
        assert_eq!(mailbox.read(&mut out), Some((1, 3, DIRECT_FRAME_META_LEN, true)));
        assert_eq!(out[10] & 1, 1);
        assert_eq!(u32::from_le_bytes(out[44..48].try_into().unwrap()), 1);
        assert_eq!(mailbox.read(&mut out), Some((1, 3, DIRECT_FRAME_META_LEN, true)));
        assert_eq!(out[10] & 1, 0);
    }
}
