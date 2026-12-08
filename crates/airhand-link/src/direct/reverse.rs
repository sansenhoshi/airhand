//! 控制端接受被控端主动建立的直连。传输发起方向与控制方向独立。
//!
//! 一个控制端 endpoint 服务多个会话。同一个被控端的证书可以对应多个会话，
//! 所以 TLS 后还要读取一个短绑定流，按（已认证的证书指纹，会话 ID）分发。
//! 绑定流不进入端到端控制通道；真正的控制流仍由会话各自创建。

use std::collections::HashMap;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use airhand_proto::{SessionHeader, SessionLane};
use anyhow::{Context, Result, ensure};
use quinn::{Connection, Endpoint};
use tokio::sync::{Semaphore, mpsc};
use tracing::debug;

use super::tls::{self, Cert};
use super::diagnostics::{self, Trace};
use crate::lanes::open_lane;
use crate::tasks::OwnedTask;

type Key = ([u8; 32], u64);

pub(crate) struct ReverseHub {
    pub cert: [u8; 32],
    expected: Mutex<HashMap<Key, mpsc::Sender<Connection>>>,
}

pub(crate) struct Registration {
    hub: Arc<ReverseHub>,
    key: Key,
}

impl Drop for Registration {
    fn drop(&mut self) {
        self.hub.expected.lock().unwrap().remove(&self.key);
    }
}

impl ReverseHub {
    pub(super) fn new(cert: [u8; 32]) -> Arc<Self> {
        Arc::new(Self { cert, expected: Mutex::default() })
    }

    pub(super) fn expects_peer(&self, peer: &[u8; 32]) -> bool {
        self.expected.lock().unwrap().keys().any(|(fp, _)| fp == peer)
    }

    pub(super) fn listening(&self) -> bool {
        !self.expected.lock().unwrap().is_empty()
    }

    pub fn start(endpoint: &Endpoint) -> Result<(Arc<Self>, OwnedTask<()>)> {
        let cert = Cert::generate()?;
        endpoint.set_server_config(Some(tls::server_config(&cert)?));
        let hub = Self::new(cert.fingerprint);
        let task = OwnedTask(tokio::spawn(hub.clone().accept(endpoint.clone())));
        Ok((hub, task))
    }

    pub fn expect(
        self: &Arc<Self>,
        peer: [u8; 32],
        session_id: u64,
    ) -> (mpsc::Receiver<Connection>, Registration) {
        let key = (peer, session_id);
        let (tx, rx) = mpsc::channel(8);
        self.expected.lock().unwrap().insert(key, tx);
        (
            rx,
            Registration {
                hub: self.clone(),
                key,
            },
        )
    }

    async fn accept(self: Arc<Self>, endpoint: Endpoint) {
        let limit = Arc::new(Semaphore::new(8));
        let mut tasks = tokio::task::JoinSet::new();
        loop {
            tokio::select! {
                incoming = endpoint.accept() => {
                    let Some(incoming) = incoming else { return };
                    let permit = limit.clone().try_acquire_owned();
                    if self.expected.lock().unwrap().is_empty() || permit.is_err() {
                        incoming.refuse();
                        continue;
                    }
                    let hub = self.clone();
                    tasks.spawn(async move {
                        let _permit = permit;
                        let listener = Trace::new("controller-listener", 0, 0);
                        listener.stage("incoming-quic");
                        match tokio::time::timeout(Duration::from_secs(8), hub.arrive(incoming)).await {
                            Ok(Ok(())) => {},
                            Ok(Err(e)) => {
                                listener.stage(e.downcast_ref::<quinn::ConnectionError>()
                                    .map(diagnostics::failure).unwrap_or("reverse-rejected"));
                                debug!("refused a reverse direct connection: {e:#}");
                            },
                            Err(_) => {
                                listener.stage("handshake-or-binding-timeout");
                                debug!("a reverse direct connection timed out");
                            },
                        }
                    });
                }
                _ = tasks.join_next(), if !tasks.is_empty() => {},
            }
        }
    }

    async fn arrive(&self, incoming: quinn::Incoming) -> Result<()> {
        let conn = incoming.accept()?.await?;
        let peer = tls::peer_fingerprint(&conn).context("no peer certificate")?;
        self.bind_incoming(conn, peer).await
    }

    pub(super) async fn bind_incoming(&self, conn: Connection, peer: [u8; 32]) -> Result<()> {
        ensure!(
            self.expected
                .lock()
                .unwrap()
                .keys()
                .any(|(fp, _)| *fp == peer),
            "unexpected peer certificate"
        );
        let mut marker = conn.accept_uni().await?;
        let bytes = marker.read_to_end(SessionHeader::LEN).await?;
        let header: [u8; SessionHeader::LEN] =
            bytes.as_slice().try_into().context("bad session binding")?;
        let header = SessionHeader::decode(&header).context("bad session binding")?;
        ensure!(
            header.lane == SessionLane::Control,
            "bad session binding lane"
        );
        let to = self
            .expected
            .lock()
            .unwrap()
            .get(&(peer, header.session_id))
            .cloned()
            .context("no authorized session for this connection")?;
        Trace::new("controller", header.session_id, 0).stage("reverse-binding-verified");
        to.try_send(conn)
            .map_err(|_| anyhow::anyhow!("the session no longer needs this connection"))
    }
}

/// 反向连接的第一条短流仅用来绑定会话；不承载控制消息，不消耗端到端计数。
pub(super) async fn bind(conn: &Connection, session_id: u64) -> Result<()> {
    let mut marker = open_lane(conn, session_id, SessionLane::Control).await?;
    marker.finish()?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::super::tls::{SERVER_NAME, client_config};
    use super::*;

    async fn dial(
        endpoint: &Endpoint,
        hub: &ReverseHub,
        addr: std::net::SocketAddr,
        cert: &Cert,
    ) -> Connection {
        endpoint
            .connect_with(client_config(cert, hub.cert).unwrap(), addr, SERVER_NAME)
            .unwrap()
            .await
            .unwrap()
    }

    #[tokio::test]
    async fn sessions_with_the_same_peer_certificate_are_routed_separately() {
        let endpoint = Endpoint::client("127.0.0.1:0".parse().unwrap()).unwrap();
        let (hub, _task) = ReverseHub::start(&endpoint).unwrap();
        let peer = Endpoint::client("127.0.0.1:0".parse().unwrap()).unwrap();
        let cert = Cert::generate().unwrap();
        let (mut first, _first) = hub.expect(cert.fingerprint, 7);
        let (mut second, _second) = hub.expect(cert.fingerprint, 8);
        for (id, rx) in [(8, &mut second), (7, &mut first)] {
            let conn = dial(&peer, &hub, endpoint.local_addr().unwrap(), &cert).await;
            bind(&conn, id).await.unwrap();
            let accepted = tokio::time::timeout(Duration::from_secs(2), rx.recv())
                .await
                .unwrap()
                .unwrap();
            assert_eq!(accepted.remote_address(), peer.local_addr().unwrap());
        }
        assert!(first.try_recv().is_err());
        assert!(second.try_recv().is_err());
    }

    #[tokio::test]
    async fn another_certificate_or_session_cannot_claim_an_authorized_connection() {
        let endpoint = Endpoint::client("127.0.0.1:0".parse().unwrap()).unwrap();
        let (hub, _task) = ReverseHub::start(&endpoint).unwrap();
        let peer = Endpoint::client("127.0.0.1:0".parse().unwrap()).unwrap();
        let expected = Cert::generate().unwrap();
        let other = Cert::generate().unwrap();
        let (mut rx, _registration) = hub.expect(expected.fingerprint, 7);
        for (cert, id) in [(&other, 7), (&expected, 8)] {
            let conn = dial(&peer, &hub, endpoint.local_addr().unwrap(), cert).await;
            let _ = bind(&conn, id).await;
            tokio::time::timeout(Duration::from_secs(2), conn.closed())
                .await
                .unwrap();
            assert!(rx.try_recv().is_err());
        }
    }
}
