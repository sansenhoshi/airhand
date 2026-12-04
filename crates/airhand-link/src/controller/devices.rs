//! Paired-device metadata uses the existing signal connection, never a control session.
use super::*;
use crate::presence::Keys;
use airhand_proto::presence::{self, Preview, State, Status, Watch};
use std::time::Instant;

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WatchedDevice {
    pub code: u32,
    pub host_key: String,
    pub resume: Option<ResumeToken>,
}
pub enum DeviceEvent {
    Status(Status),
    Preview(u32, Option<Preview>),
}
pub type DeviceEvents = Arc<dyn Fn(DeviceEvent) + Send + Sync>;
struct Device {
    watch: Watch,
    keys: Keys,
    status: Status,
}
struct Request {
    code: u32,
    challenge: Option<[u8; 16]>,
    at: Instant,
}
#[derive(Default)]
struct StateData {
    devices: HashMap<u32, Device>,
    pending: HashMap<u64, Request>,
    events: Option<DeviceEvents>,
    supported: bool,
}
#[derive(Default)]
pub(super) struct Devices {
    state: Mutex<StateData>,
}
fn unknown(code: u32) -> Status {
    Status {
        code,
        state: State::Unknown,
        last_seen_ms: None,
        preview: false,
        challenge: None,
    }
}
impl Devices {
    fn emit(&self, event: DeviceEvent) {
        let callback = self.state.lock().unwrap().events.clone();
        if let Some(callback) = callback {
            callback(event);
        }
    }
    pub fn disconnected(&self) {
        let statuses = {
            let mut state = self.state.lock().unwrap();
            state.supported = false;
            state.pending.clear();
            state
                .devices
                .values_mut()
                .map(|d| {
                    d.status.state = State::Unknown;
                    d.status.preview = false;
                    d.status.challenge = None;
                    d.status.clone()
                })
                .collect::<Vec<_>>()
        };
        for status in statuses {
            self.emit(DeviceEvent::Status(status));
        }
    }
    pub fn connected(&self, supported: bool) -> Option<ClientMsg> {
        let mut state = self.state.lock().unwrap();
        state.supported = supported;
        supported.then(|| ClientMsg::PresenceSubscribe {
            devices: state.devices.values().map(|d| d.watch.clone()).collect(),
        })
    }
    pub fn statuses(&self, statuses: Vec<Status>) {
        if statuses.len() > presence::MAX_WATCHES {
            return;
        }
        for status in statuses {
            let accepted = {
                let mut state = self.state.lock().unwrap();
                if let Some(device) = state.devices.get_mut(&status.code) {
                    device.status = status.clone();
                    true
                } else {
                    false
                }
            };
            if accepted {
                self.emit(DeviceEvent::Status(status));
            }
        }
    }
    pub fn reply(&self, id: u64, code: u32, cipher: Vec<u8>) {
        let preview = {
            let mut state = self.state.lock().unwrap();
            let Some(request) = state.pending.remove(&id) else {
                return;
            };
            if request.code != code || request.at.elapsed() > Duration::from_secs(12) {
                return;
            }
            state
                .devices
                .get(&code)
                .filter(|d| {
                    d.status.state == State::Online && d.status.challenge == request.challenge
                })
                .and_then(|d| d.keys.open_reply(id, &cipher).ok())
        };
        self.emit(DeviceEvent::Preview(code, preview));
    }
}
impl ControllerService {
    pub fn set_device_events(&self, events: DeviceEvents) {
        self.inner.devices.state.lock().unwrap().events = Some(events);
    }
    pub fn watch_devices(&self, devices: Vec<WatchedDevice>) -> Result<(), Problem> {
        if devices.len() > presence::MAX_WATCHES {
            return Err(Problem::failed("too many saved devices"));
        }
        let mut next = HashMap::new();
        for device in devices {
            if !(airhand_proto::CODE_MIN..=airhand_proto::CODE_MAX).contains(&device.code) {
                return Err(Problem::InvalidCode);
            }
            let host = secure::unhex32(&device.host_key)
                .ok_or_else(|| Problem::failed("invalid paired identity"))?;
            let keys = Keys::controller(&self.inner.identity, &host, device.code)
                .map_err(Problem::failed)?;
            let watch = Watch {
                code: device.code,
                token: keys.token(),
                resume: device.resume,
            };
            next.insert(
                device.code,
                Device {
                    watch,
                    keys,
                    status: unknown(device.code),
                },
            );
        }
        let msg = {
            let mut state = self.inner.devices.state.lock().unwrap();
            for (code, device) in &mut next {
                if let Some(previous) = state
                    .devices
                    .get(code)
                    .filter(|p| p.watch.token == device.watch.token)
                {
                    device.status = previous.status.clone();
                }
            }
            state.devices = next;
            state.pending.clear();
            state.supported.then(|| ClientMsg::PresenceSubscribe {
                devices: state.devices.values().map(|d| d.watch.clone()).collect(),
            })
        };
        if let Some(msg) = msg {
            if let Some(live) = self.inner.live.lock().unwrap().as_ref() {
                live.tx.try_send(msg).map_err(|_| Problem::NotConnected)?;
            }
        }
        Ok(())
    }
    pub fn preview_device(&self, code: u32) -> Result<(), Problem> {
        let id = rand::random::<u64>();
        let msg = {
            let mut state = self.inner.devices.state.lock().unwrap();
            state
                .pending
                .retain(|_, r| r.at.elapsed() < Duration::from_secs(12));
            if !state.supported {
                return Err(Problem::NotConnected);
            }
            if state.pending.len() >= 4 || state.pending.values().any(|r| r.code == code) {
                return Ok(());
            }
            let device = state
                .devices
                .get(&code)
                .filter(|d| d.status.state == State::Online && d.status.preview)
                .ok_or(Problem::HostOffline)?;
            let challenge = device.status.challenge.ok_or(Problem::HostOffline)?;
            let cipher = device
                .keys
                .request(id, &challenge)
                .map_err(Problem::failed)?;
            let msg = ClientMsg::PreviewRequest {
                request_id: id,
                device: device.watch.clone(),
                controller: *self.inner.identity.public(),
                cipher,
            };
            state.pending.insert(
                id,
                Request {
                    code,
                    challenge: Some(challenge),
                    at: Instant::now(),
                },
            );
            msg
        };
        let sent = self
            .inner
            .live
            .lock()
            .unwrap()
            .as_ref()
            .is_some_and(|live| live.tx.try_send(msg).is_ok());
        if !sent {
            self.inner.devices.state.lock().unwrap().pending.remove(&id);
            return Err(Problem::NotConnected);
        }
        let inner = self.inner.clone();
        self.inner.rt.spawn(async move {
            tokio::time::sleep(Duration::from_secs(12)).await;
            let expired = inner
                .devices
                .state
                .lock()
                .unwrap()
                .pending
                .remove(&id)
                .is_some();
            if expired {
                inner.devices.emit(DeviceEvent::Preview(code, None));
            }
        });
        Ok(())
    }
}
