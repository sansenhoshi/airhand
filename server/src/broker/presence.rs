//! Metadata-only subscription hub. No control sessions or plaintext snapshots.
//! Lock order is hosts -> this hub; hub code never acquires a broker lock.
use super::{Broker, SignalTx};
use airhand_proto::{
    CODE_MAX, CODE_MIN,
    minicbor::{self, Decode, Encode},
    presence::{self, Registration, State, Status, Watch},
    signal::ServerMsg,
};
use anyhow::{Result, bail};
use sha2::{Digest, Sha256};
use std::{
    collections::{HashMap, HashSet},
    path::PathBuf,
    sync::Mutex,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |d| d.as_millis() as u64)
}
fn hash(token: &[u8; 32]) -> [u8; 32] {
    Sha256::digest(token).into()
}
#[derive(Clone, Encode, Decode)]
struct Saved {
    #[n(0)]
    code: u32,
    #[n(1)]
    registration: Registration,
    #[n(2)]
    last_seen: u64,
}
struct Record {
    saved: Saved,
    connection: Option<u64>,
}
struct Subscription {
    watch: Watch,
    vouched: bool,
}
struct Subscriber {
    tx: SignalTx,
    devices: Vec<Subscription>,
    updated: Instant,
    preview_at: Option<Instant>,
}
struct Pending {
    controller: u64,
    tx: SignalTx,
    code: u32,
    expires: Instant,
}
#[derive(Default)]
struct Inner {
    records: HashMap<u32, Record>,
    subscribers: HashMap<u64, Subscriber>,
    pending: HashMap<(u64, u64), Pending>,
}
pub(super) struct Hub {
    state: Mutex<Inner>,
    path: Option<PathBuf>,
    disk: Mutex<()>,
}

impl Hub {
    pub fn new(path: Option<PathBuf>) -> Self {
        let mut inner = Inner::default();
        if let Some(path) = &path {
            if let Ok(bytes) = std::fs::read(path) {
                if bytes.len() <= 64 * 1024 * 1024 {
                    match minicbor::decode::<Vec<Saved>>(&bytes) {
                        Ok(saved) => {
                            for saved in saved.into_iter().take(50_000) {
                                if valid(&saved.registration)
                                    && (CODE_MIN..=CODE_MAX).contains(&saved.code)
                                {
                                    inner.records.insert(
                                        saved.code,
                                        Record {
                                            saved,
                                            connection: None,
                                        },
                                    );
                                }
                            }
                        }
                        Err(error) => {
                            tracing::warn!(?error, "presence metadata could not be loaded")
                        }
                    }
                }
            }
        }
        Self {
            state: Mutex::new(inner),
            path,
            disk: Mutex::new(()),
        }
    }
    fn persist(&self) {
        let Some(path) = &self.path else {
            return;
        };
        let _disk = self.disk.lock().unwrap();
        let saved: Vec<_> = self
            .state
            .lock()
            .unwrap()
            .records
            .values()
            .map(|r| r.saved.clone())
            .collect();
        let result = (|| -> Result<()> {
            if let Some(parent) = path.parent() {
                std::fs::create_dir_all(parent)?;
            }
            let data = minicbor::to_vec(saved)?;
            let temporary = path.with_extension("presence.tmp");
            std::fs::write(&temporary, data)?;
            std::fs::rename(temporary, path)?;
            Ok(())
        })();
        if let Err(error) = result {
            tracing::warn!(?error, "presence metadata could not be persisted");
        }
    }
    pub fn cleanup(&self) {
        self.state
            .lock()
            .unwrap()
            .pending
            .retain(|_, p| p.expires > Instant::now());
    }
    pub fn unsubscribe(&self, id: u64) {
        let mut state = self.state.lock().unwrap();
        state.subscribers.remove(&id);
        state.pending.retain(|_, pending| pending.controller != id);
    }
    pub fn offline(&self, code: u32, connection: u64) {
        {
            let mut state = self.state.lock().unwrap();
            let Some(record) = state
                .records
                .get_mut(&code)
                .filter(|r| r.connection == Some(connection))
            else {
                return;
            };
            record.connection = None;
            record.saved.last_seen = now_ms();
            notify(&state, code);
            state.pending.retain(|(host, _), _| *host != connection);
        }
        self.persist();
    }
    pub fn forget(&self, code: u32) {
        {
            let mut state = self.state.lock().unwrap();
            if let Some(record) = state.records.get_mut(&code) {
                record.saved.registration.grants.clear();
                record.connection = None;
            }
            notify(&state, code);
        }
        self.persist();
    }
}
fn valid(registration: &Registration) -> bool {
    registration.host_key != [0; 32] && registration.grants.len() <= presence::MAX_GRANTS
}
fn authorized(record: &Record, watch: &Watch) -> bool {
    let candidate = hash(&watch.token);
    record
        .saved
        .registration
        .grants
        .iter()
        .fold(false, |found, grant| {
            super::tokens::ct_eq(&candidate, &grant.hash) | found
        })
}
fn status(state: &Inner, subscription: &Subscription) -> Status {
    let code = subscription.watch.code;
    let Some(record) = state.records.get(&code) else {
        return Status {
            code,
            state: State::Unknown,
            last_seen_ms: None,
            preview: false,
            challenge: None,
        };
    };
    if !authorized(record, &subscription.watch) {
        return Status {
            code,
            state: if subscription.vouched {
                State::Unpaired
            } else {
                State::Unknown
            },
            last_seen_ms: None,
            preview: false,
            challenge: None,
        };
    }
    let online = record.connection.is_some();
    Status {
        code,
        state: if online {
            State::Online
        } else {
            State::Offline
        },
        last_seen_ms: Some(record.saved.last_seen),
        preview: online && record.saved.registration.preview,
        challenge: online.then_some(record.saved.registration.challenge),
    }
}
fn notify(state: &Inner, code: u32) {
    for subscriber in state.subscribers.values() {
        if let Some(watch) = subscriber.devices.iter().find(|w| w.watch.code == code) {
            let _ = subscriber.tx.send(ServerMsg::DeviceStatuses {
                statuses: vec![status(state, watch)],
            });
        }
    }
}

impl Broker {
    pub(super) fn presence_publish(
        &self,
        connection: u64,
        code: u32,
        registration: Registration,
    ) -> Result<()> {
        if !valid(&registration) {
            bail!("invalid presence registration");
        }
        let hosts = self.hosts.lock();
        if !hosts
            .get(&code)
            .is_some_and(|host| host.ready && host.conn_id == connection && !host.released)
        {
            bail!("unregistered presence publisher");
        }
        {
            let mut state = self.presence.state.lock().unwrap();
            if state.records.len() >= 50_000 && !state.records.contains_key(&code) {
                bail!("presence registry capacity");
            }
            state.records.insert(
                code,
                Record {
                    saved: Saved {
                        code,
                        registration,
                        last_seen: now_ms(),
                    },
                    connection: Some(connection),
                },
            );
            notify(&state, code);
        }
        drop(hosts);
        self.presence.persist();
        Ok(())
    }
    pub(super) fn presence_subscribe(
        &self,
        connection: u64,
        tx: &SignalTx,
        devices: Vec<Watch>,
    ) -> Result<()> {
        if devices.len() > presence::MAX_WATCHES {
            bail!("too many watched devices");
        }
        let mut codes = HashSet::new();
        let mut subscriptions = Vec::new();
        for watch in devices {
            if !(CODE_MIN..=CODE_MAX).contains(&watch.code) || !codes.insert(watch.code) {
                bail!("invalid watched device");
            }
            let vouched = watch
                .resume
                .as_ref()
                .is_some_and(|token| self.vouches(watch.code, token));
            subscriptions.push(Subscription { watch, vouched });
        }
        let mut state = self.presence.state.lock().unwrap();
        if state.subscribers.len() >= 4096 && !state.subscribers.contains_key(&connection) {
            bail!("presence subscriber capacity");
        }
        if state
            .subscribers
            .get(&connection)
            .is_some_and(|old| old.updated.elapsed() < Duration::from_millis(250))
        {
            bail!("presence subscription rate exceeded");
        }
        let statuses = subscriptions
            .iter()
            .map(|watch| status(&state, watch))
            .collect();
        let previous = state
            .subscribers
            .get(&connection)
            .and_then(|s| s.preview_at);
        state.subscribers.insert(
            connection,
            Subscriber {
                tx: tx.clone(),
                devices: subscriptions,
                updated: Instant::now(),
                preview_at: previous,
            },
        );
        let _ = tx.send(ServerMsg::DeviceStatuses { statuses });
        Ok(())
    }
    pub(super) fn presence_request(
        &self,
        connection: u64,
        tx: &SignalTx,
        id: u64,
        watch: Watch,
        controller: [u8; 32],
        cipher: Vec<u8>,
    ) -> Result<()> {
        if cipher.is_empty() || cipher.len() > presence::MAX_REQUEST {
            bail!("preview request budget exceeded");
        }
        let target = {
            let hosts = self.hosts.lock();
            let mut state = self.presence.state.lock().unwrap();
            let allowed = state
                .subscribers
                .get(&connection)
                .is_some_and(|subscriber| {
                    subscriber.devices.iter().any(|device| {
                        device.watch.code == watch.code
                            && super::tokens::ct_eq(&device.watch.token, &watch.token)
                    })
                });
            let authorized = state.records.get(&watch.code).is_some_and(|record| {
                authorized(record, &watch)
                    && record.saved.registration.preview
                    && record.connection.is_some()
            });
            let host = hosts
                .get(&watch.code)
                .filter(|host| host.ready && !host.released);
            let same_host = host.is_some_and(|host| {
                state
                    .records
                    .get(&watch.code)
                    .is_some_and(|r| r.connection == Some(host.conn_id))
            });
            if !allowed || !authorized || !same_host {
                let _ = tx.send(ServerMsg::PreviewReply {
                    request_id: id,
                    code: watch.code,
                    cipher: Vec::new(),
                });
                return Ok(());
            }
            let subscriber = state.subscribers.get_mut(&connection).unwrap();
            if subscriber
                .preview_at
                .is_some_and(|at| at.elapsed() < Duration::from_secs(5))
            {
                let _ = tx.send(ServerMsg::PreviewReply {
                    request_id: id,
                    code: watch.code,
                    cipher: Vec::new(),
                });
                return Ok(());
            }
            subscriber.preview_at = Some(Instant::now());
            let host = host.unwrap();
            if state.pending.len() >= 512 || state.pending.contains_key(&(host.conn_id, id)) {
                bail!("preview request capacity");
            }
            state.pending.insert(
                (host.conn_id, id),
                Pending {
                    controller: connection,
                    tx: tx.clone(),
                    code: watch.code,
                    expires: Instant::now() + Duration::from_secs(15),
                },
            );
            host.tx.clone()
        };
        let _ = target.send(ServerMsg::PreviewRequest {
            request_id: id,
            code: watch.code,
            controller,
            cipher,
        });
        Ok(())
    }
    pub(super) fn presence_reply(&self, host: u64, id: u64, cipher: Vec<u8>) {
        if cipher.len() > presence::MAX_PREVIEW + 256 {
            return;
        }
        let mut state = self.presence.state.lock().unwrap();
        let Some(pending) = state
            .pending
            .remove(&(host, id))
            .filter(|p| p.expires > Instant::now())
        else {
            return;
        };
        let still_allowed = state
            .subscribers
            .get(&pending.controller)
            .is_some_and(|subscriber| {
                subscriber.devices.iter().any(|subscription| {
                    subscription.watch.code == pending.code
                        && state.records.get(&pending.code).is_some_and(|record| {
                            record.connection == Some(host)
                                && authorized(record, &subscription.watch)
                        })
                })
            });
        if still_allowed {
            let _ = pending.tx.send(ServerMsg::PreviewReply {
                request_id: id,
                code: pending.code,
                cipher,
            });
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn persisted_presence_restarts_offline_keeps_last_seen_and_old_disconnect_cannot_remove_new_host()
     {
        let path =
            std::env::temp_dir().join(format!("airhand-presence-{}.cbor", rand::random::<u64>()));
        let registration = Registration {
            host_key: [1; 32],
            grants: vec![presence::Grant {
                hash: hash(&[2; 32]),
            }],
            challenge: [3; 16],
            preview: true,
        };
        let hub = Hub::new(Some(path.clone()));
        hub.state.lock().unwrap().records.insert(
            123456,
            Record {
                saved: Saved {
                    code: 123456,
                    registration,
                    last_seen: 1234,
                },
                connection: Some(99),
            },
        );
        hub.persist();
        let restarted = Hub::new(Some(path.clone()));
        let subscription = Subscription {
            watch: Watch {
                code: 123456,
                token: [2; 32],
                resume: None,
            },
            vouched: false,
        };
        let offline = status(&restarted.state.lock().unwrap(), &subscription);
        assert_eq!(offline.state, State::Offline);
        assert_eq!(offline.last_seen_ms, Some(1234));
        assert!(!offline.preview);
        hub.offline(123456, 98);
        assert_eq!(
            hub.state.lock().unwrap().records[&123456].connection,
            Some(99)
        );
        hub.offline(123456, 99);
        let after = Hub::new(Some(path.clone()));
        assert!(
            status(&after.state.lock().unwrap(), &subscription)
                .last_seen_ms
                .unwrap()
                > 1234
        );
        hub.forget(123456);
        let revoked = Hub::new(Some(path.clone()));
        assert_eq!(
            status(&revoked.state.lock().unwrap(), &subscription).state,
            State::Unknown
        );
        std::fs::remove_file(path).unwrap();
    }
}
