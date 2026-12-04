//! 被控端的端到端身份和授权（协议见 `airhand_proto::handshake`）：本机的身份密钥、配对码、配对过的控制端。
//!
//! * 都保存在 config.toml 里（`[host]`、`[[paired]]`，见 [`crate::config`]），身份密钥和配对码加密保存；
//! * 配对的规则（没配对过的都要配对码、连错几次暂停、换码之后旧握手作废）和 Android 共用，在
//!   [`airhand_link::host::pairing`]；这里只管保存到哪里、托盘里显示什么；
//! * 更换控制码时配对码也换一个、配对过的控制端全部忘掉（见 [`DesktopGate::reset`]）。

use std::sync::Arc;

use airhand_link::host::{Admitted, Gate, Pairing, PairingState, PairingStore};
use airhand_link::secure::{Identity, PairingAttempt, hex};
use airhand_proto::handshake::PublicKey;
use tracing::{info, warn};

use crate::config;
use crate::status::StatusHub;

pub struct DesktopGate {
    presence: std::sync::Mutex<PresenceCache>,
    identity: Identity,
    pairing: Pairing,
    hub: StatusHub,
}

/// 配对状态写进 config.toml，托盘里显示配对码、暂停了没有、配对过几个
struct ConfigStore(StatusHub);

#[derive(Default)]
struct PresenceCache {
    registration: Option<(
        u32,
        Vec<PublicKey>,
        std::time::Instant,
        airhand_proto::presence::Registration,
    )>,
    seen: std::collections::HashSet<(PublicKey, u64)>,
    snapshot: Option<(std::time::Instant, airhand_proto::presence::Preview)>,
}

impl PairingStore for ConfigStore {
    fn changed(&self, state: &PairingState) {
        if let Err(e) = config::save_pairing_state(state) {
            warn!("can't save the pairing state: {e:#}");
        }
        publish(&self.0, state);
    }
}

fn publish(hub: &StatusHub, state: &PairingState) {
    let pairing = Some(state.code.clone());
    let locked = state.locked;
    hub.send_if_modified(|s| {
        let changed = s.host.pairing != pairing
            || s.host.pairing_locked != locked
            || s.host.paired_controllers != state.paired;
        s.host.pairing = pairing;
        s.host.pairing_locked = locked;
        s.host.paired_controllers.clone_from(&state.paired);
        changed
    });
}

impl DesktopGate {
    pub fn presence_registration(&self, code: u32) -> airhand_proto::presence::Registration {
        let peers: Vec<_> = self
            .pairing
            .state()
            .paired
            .iter()
            .filter_map(|p| airhand_link::secure::unhex32(&p.key))
            .collect();
        let preview = super::preview::permitted();
        let mut cache = self.presence.lock().unwrap();
        let fresh = cache
            .registration
            .as_ref()
            .is_some_and(|(old, keys, at, r)| {
                *old == code
                    && *keys == peers
                    && at.elapsed() < std::time::Duration::from_secs(300)
                    && r.preview == preview
            });
        if !fresh {
            let registration = airhand_link::presence::registration(
                &self.identity,
                code,
                peers.clone(),
                rand::random(),
                preview,
            );
            cache.registration = Some((code, peers, std::time::Instant::now(), registration));
            cache.seen.clear();
        }
        cache.registration.as_ref().unwrap().3.clone()
    }
    pub fn device_preview(
        &self,
        code: u32,
        id: u64,
        controller: PublicKey,
        cipher: &[u8],
    ) -> Option<Vec<u8>> {
        if !self.pairing.is_known(&controller) || !super::preview::permitted() {
            return None;
        }
        let registration = self.presence_registration(code);
        let keys = airhand_link::presence::Keys::host(&self.identity, &controller, code).ok()?;
        keys.accept_request(id, cipher, &registration.challenge)
            .ok()?;
        let preview = {
            let mut cache = self.presence.lock().unwrap();
            if cache.seen.len() >= 4096 || !cache.seen.insert((controller, id)) {
                return None;
            }
            if let Some((_, preview)) = &cache.snapshot {
                preview.clone()
            } else {
                // Keep concurrent paired requests from decoding the same
                // wallpaper twice for this host connection.
                let preview = super::preview::capture().ok()?;
                cache.snapshot = Some((std::time::Instant::now(), preview.clone()));
                preview
            }
        };
        if !self.pairing.is_known(&controller) || !super::preview::permitted() {
            return None;
        }
        {
            let cache = self.presence.lock().unwrap();
            if !cache
                .registration
                .as_ref()
                .is_some_and(|(c, _, _, r)| *c == code && r.challenge == registration.challenge)
            {
                return None;
            }
        }
        keys.reply(id, &preview).ok()
    }
    pub fn reset_preview_snapshot(&self) {
        self.presence.lock().unwrap().snapshot = None;
    }
    /// 读出 config.toml 里的身份、配对码、配对过的控制端；没有的生成并保存（写不进去的只在这次运行里有效）
    pub fn load(hub: StatusHub) -> Arc<Self> {
        let saved = config::host_security();
        let identity = match saved.key {
            Some(k) => Identity::from_private(k),
            None => {
                let id = Identity::generate();
                if let Err(e) = config::save_host_key(id.private()) {
                    warn!(
                        "can't save this computer's identity ({e:#}); controllers will see a new one after a restart"
                    );
                }
                info!(key = %hex(id.public()), "created this computer's end-to-end identity");
                id
            }
        };
        let pairing = Pairing::new(Some(saved.pairing), ConfigStore(hub.clone()));
        let state = pairing.state();
        info!(key = %hex(identity.public()), paired = state.paired.len(), "host identity loaded");
        publish(&hub, &state);
        Arc::new(Self {
            presence: std::sync::Mutex::new(PresenceCache::default()),
            identity,
            pairing,
            hub,
        })
    }

    /// 本机用户换一个配对码（托盘菜单）：暂停的配对也随之恢复。配对过的控制端不受影响
    pub fn new_pairing_code(&self) {
        self.pairing.new_code();
    }

    /// 撤销选中的配对：该控制端下次要重新输入配对码。
    pub fn revoke_pairing(&self, key: PublicKey, since: i64) -> anyhow::Result<bool> {
        self.pairing.forget_one(&key, since, |state| {
            config::save_pairing_state(state)?;
            publish(&self.hub, state);
            Ok(())
        })
    }

    /// 更换控制码：配对码也换一个，配对过的控制端全部忘掉
    pub fn reset(&self) {
        self.pairing.reset();
    }

    /// 会话已经通过认证并开始：只显示加密握手中确认过的名称。服务器的 Incoming 不发布到列表。
    pub fn admitted(&self, session_id: u64, ip: std::net::IpAddr, a: &Admitted) {
        self.hub.send_modify(|s| {
            s.host.controllers.push(crate::status::Controller {
                session_id,
                peer: airhand_proto::signal::Peer {
                    name: a.name.clone(),
                    ip,
                },
                safety: Some(a.safety.clone()),
                terminal: a.terminal,
            });
        });
    }
}

impl Gate for DesktopGate {
    fn identity(&self) -> Identity {
        self.identity.clone()
    }

    fn begin_pairing(&self) -> Option<Box<dyn PairingAttempt + '_>> {
        self.pairing.begin()
    }

    fn is_known(&self, key: &PublicKey) -> bool {
        self.pairing.is_known(key)
    }

    /// 远程终端：本机用户没关掉就提供（见 `host::terminal`）
    fn terminal(&self) -> bool {
        super::terminal::allowed()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use airhand_link::host::pairing::MAX_FAILURES;

    fn preview_gate(controller: PublicKey) -> DesktopGate {
        struct Store;
        impl PairingStore for Store {
            fn changed(&self, _: &PairingState) {}
        }
        DesktopGate {
            identity: Identity::generate(),
            pairing: Pairing::new(
                Some(PairingState {
                    code: "123456".into(),
                    locked: false,
                    paired: vec![airhand_link::host::Paired {
                        key: hex(&controller),
                        name: "preview test".into(),
                        since: 1,
                    }],
                }),
                Store,
            ),
            hub: crate::status::new_hub(),
            presence: Default::default(),
        }
    }
    #[test]
    fn preview_registration_is_stable_and_rotation_or_revocation_invalidates_requests() {
        let controller = Identity::generate();
        let gate = preview_gate(*controller.public());
        let a = gate.presence_registration(123456);
        assert_eq!(a, gate.presence_registration(123456));
        assert_eq!(a.grants.len(), 1);
        let b = gate.presence_registration(654321);
        assert_ne!(a.challenge, b.challenge);
        assert_ne!(a.grants, b.grants);
        let outsider = Identity::generate();
        assert!(
            gate.device_preview(654321, 1, *outsider.public(), &[0; 44])
                .is_none()
        );
        gate.reset();
        let c = gate.presence_registration(654321);
        assert!(c.grants.is_empty());
        assert_ne!(b.challenge, c.challenge);
        assert!(
            gate.device_preview(654321, 1, *controller.public(), &[0; 44])
                .is_none()
        );
    }
    #[test]
    #[ignore = "reads a real user desktop; run explicitly on an unlocked Windows test host"]
    fn paired_preview_captures_real_desktop_without_session_and_rejects_replay() {
        let controller = Identity::generate();
        let gate = preview_gate(*controller.public());
        let registration = gate.presence_registration(123456);
        assert!(registration.preview, "test desktop is locked or private");
        let keys =
            airhand_link::presence::Keys::controller(&controller, gate.identity.public(), 123456)
                .unwrap();
        let request = keys.request(73, &registration.challenge).unwrap();
        let cipher = gate
            .device_preview(123456, 73, *controller.public(), &request)
            .expect("real desktop preview");
        let preview = keys.open_reply(73, &cipher).unwrap();
        let decoded = image::load_from_memory(&preview.png).unwrap();
        assert_eq!(decoded.width(), u32::from(preview.width));
        assert_eq!(decoded.height(), u32::from(preview.height));
        assert!(decoded.width() <= 320 && decoded.height() <= 180);
        assert!(preview.png.len() <= airhand_proto::presence::MAX_PREVIEW);
        assert!(
            gate.device_preview(123456, 73, *controller.public(), &request)
                .is_none()
        );
        assert!(gate.hub.borrow().host.controllers.is_empty());
        // The same connection keeps its wallpaper cached even after the old
        // 15-second screen-capture TTL would have elapsed.
        gate.presence.lock().unwrap().snapshot.as_mut().unwrap().0 =
            std::time::Instant::now() - std::time::Duration::from_secs(60);
        let next = keys.request(74, &registration.challenge).unwrap();
        let cached = gate.device_preview(123456, 74, *controller.public(), &next).unwrap();
        let cached = keys.open_reply(74, &cached).unwrap();
        assert_eq!(cached.captured_ms, preview.captured_ms);
        assert_eq!(cached.png, preview.png);
        gate.reset_preview_snapshot();
        assert!(gate.presence.lock().unwrap().snapshot.is_none());
        eprintln!(
            "paired desktop preview: {}x{}, {} PNG bytes; authenticated encryption roundtrip and replay rejection passed",
            preview.width,
            preview.height,
            preview.png.len()
        );
    }

    /// 名额被占满时，真的握手也被拒绝，控制端不会出现在托盘的列表里；名额放掉之后暂停配对，托盘里看得到
    #[tokio::test]
    async fn reserved_pairing_budget_rejects_a_real_handshake_without_publishing_a_controller() {
        use airhand_link::secure::{
            InitiatorParams, ResponderParams, controller_intro, initiate, respond,
        };
        let hub = crate::status::new_hub();
        let gate = DesktopGate::load(hub.clone());
        let reserved: Vec<_> = (0..MAX_FAILURES)
            .map(|_| gate.begin_pairing().unwrap())
            .collect();
        let code = reserved[0].code().to_string();
        assert_eq!(hub.borrow().host.pairing.as_deref(), Some(code.as_str()));
        let me = Identity::generate();
        let intro = controller_intro(
            "unverified",
            "test",
            Default::default(),
            false,
            Vec::new(),
            false,
        );
        let (a, b) = tokio::io::duplex(65536);
        let (mut ar, mut aw) = tokio::io::split(a);
        let (br, mut bw) = tokio::io::split(b);
        let (initiator, init) = initiate(InitiatorParams {
            code: 123456,
            me: &me,
            host_key: None,
            pairing: Some(&code),
            intro: &intro,
        })
        .unwrap();
        let (controller, host) = tokio::join!(
            initiator.finish(&mut ar, &mut aw),
            respond(
                &init,
                &mut bw,
                async { Ok(br) },
                ResponderParams {
                    code: 123456,
                    gate: &*gate
                }
            ),
        );
        let error = controller
            .err()
            .expect("a sixth concurrent attempt must be refused");
        assert_eq!(
            error.downcast_ref::<airhand_link::Problem>(),
            Some(&airhand_link::Problem::PairingUnavailable)
        );
        assert!(host.is_err());
        assert!(hub.borrow().host.controllers.is_empty());
        drop(reserved);
        assert!(hub.borrow().host.pairing_locked);
        gate.new_pairing_code();
        assert!(!hub.borrow().host.pairing_locked);
        assert_ne!(hub.borrow().host.pairing.as_deref(), Some(code.as_str()));
    }

    /// 托盘里的配对过几个跟着变；更换控制码时全部忘掉
    #[test]
    fn the_tray_follows_the_pairing_state() {
        let hub = crate::status::new_hub();
        let gate = DesktopGate::load(hub.clone());
        let key = *Identity::generate().public();
        assert!(gate.begin_pairing().unwrap().complete(key, "PC"));
        assert!(gate.is_known(&key));
        assert_eq!(hub.borrow().host.paired_controllers[0].key, hex(&key));
        gate.reset();
        assert!(!gate.is_known(&key));
        assert!(hub.borrow().host.paired_controllers.is_empty());
    }
}
