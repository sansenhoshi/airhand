//! 被控端的直连（见 [`super`] 的模块说明）。
//!
//! * [`DirectHub`]：被控端和服务器的一条连接上一个。在连中转的 endpoint 上接受控制端连过来的直连，按控制端证书的指纹
//!   交给那个会话（有会话在发候选地址时才接受：被控端不是一台随便能连的服务器）；
//! * [`run`]：每个会话一个任务。会话开始之后发一轮候选地址（[`HostMsg::Direct`]，带着本端证书的指纹），等控制端回答
//!   （带着它的指纹）、打洞、等它连过来（它可能从好几个地址都连上了：用它开了流的那一条，见 [`chosen`]）；
//!   通了之后接到会话的 [`Paths`] 上，每 [`PROBE_EVERY`] 在两条路上各探测一次（`HostDatagram::Probe`），
//!   按 [`Selector`] 换路；断了过一会儿再来一轮。

use std::collections::HashMap;
use std::net::{IpAddr, SocketAddr};
use std::sync::{Arc, Mutex, OnceLock};
use std::time::Duration;

use airhand_proto::SessionLane;
use airhand_proto::session::{DirectOffer, HostDatagram, HostMsg};
use anyhow::{Context, Result};
use quinn::{Connection, Endpoint, RecvStream};
use tokio::sync::{Notify, Semaphore, mpsc, watch};
use tokio::task::JoinSet;
use tokio::time::Instant;
use tracing::{debug, info, warn};

use super::select::{PROBE_EVERY, Selector, Switch};
use super::diagnostics::{self, Event, Trace};
use super::tls::{self, Cert, client_config};
use super::{Punch, Via, candidates, usable};
use crate::clock::now_us;
use crate::host::{Acks, Outbox, Request};
use crate::lanes::{Feed, accept_direct, open_lane};
use crate::paths::{DatagramSender, Paths};
use crate::tasks::OwnedTask;

/// 同时最多这么多条还没交给会话的直连（握手中、等控制端的回答到）
const MAX_ARRIVING: usize = 8;
/// 发了候选地址之后最多等控制端的回答这么久
const ANSWER_TIMEOUT: Duration = Duration::from_secs(10);
/// 收到控制端的回答之后最多等它连过来这么久；连过来的连接最多等它的回答这么久（回答和连接谁先到都可能）
const CONNECT_TIMEOUT: Duration = Duration::from_secs(8);
/// 前几轮快速遍历双向首发时序和备用/临时端口，满 30 轮打洞（3.0 秒）后留 0.5 秒握手余量即可进入下一组合
const INITIAL_CONNECT_TIMEOUT: Duration = Duration::from_millis(3500);
/// 直连断了之后过这么久再来一轮
const RETRY_AFTER_LOSS: Duration = Duration::from_secs(2);
/// 打不通时退避，之后保持最长间隔重试，网络恢复后还能切回直连。
const RETRY_AFTER_FAILURE: [Duration; 2] = [Duration::from_secs(10), Duration::from_secs(30)];

#[derive(Default)]
struct HubState {
    /// 正在发候选地址的会话有几个：只有这时才接受直连
    offering: usize,
    /// 控制端的证书指纹 → 等它连过来的会话
    expecting: HashMap<[u8; 32], mpsc::Sender<Connection>>,
}

/// 被控端和服务器的一条连接上的直连（见模块说明）
pub struct DirectHub {
    endpoint: Endpoint,
    punch: Punch,
    pub(crate) reverse: Arc<super::reverse::ReverseHub>,
    cert: Cert,
    state: Mutex<HubState>,
    /// 有会话开始等控制端了
    expected: Notify,
    peers: crate::net::PeerOrderCache,
}

/// 交给每个会话的直连（[`crate::host::Incoming::direct`]）
#[derive(Clone)]
pub struct HostLink {
    pub hub: Arc<DirectHub>,
    /// 服务器看到的本机地址（`ServerMsg::Incoming::observed`）
    pub observed: SocketAddr,
    role: Option<std::sync::Weak<crate::net::SharedEndpoint>>,
    cfg: Option<Arc<crate::net::LinkConfig>>,
    peer_ip: Option<IpAddr>,
}

impl HostLink {
    pub fn dedicated(hub: Arc<DirectHub>, observed: SocketAddr) -> Self {
        Self {
            hub,
            observed,
            role: None,
            cfg: None,
            peer_ip: None,
        }
    }

    pub(crate) fn from_role(role: &Arc<crate::net::SharedEndpoint>, observed: SocketAddr) -> Self {
        role.observe(observed);
        Self {
            hub: role.hub.clone(),
            observed,
            role: Some(Arc::downgrade(role)),
            cfg: None,
            peer_ip: None,
        }
    }

    pub fn with_config(mut self, cfg: Arc<crate::net::LinkConfig>) -> Self {
        self.cfg = Some(cfg);
        self
    }

    pub fn with_peer_ip(mut self, peer_ip: IpAddr) -> Self {
        self.peer_ip = Some(peer_ip);
        self
    }

    fn prefers_host_first(&self) -> bool {
        let Some(ip) = self.peer_ip else {
            return false;
        };
        if let Some(ports) = self.cfg.as_ref().and_then(|c| c.shared_ports.as_ref()) {
            return ports.prefers_host_first(ip);
        }
        self.hub.peers.prefers_host_first(ip)
    }

    fn record_host_first(&self, host_first: bool) {
        let Some(ip) = self.peer_ip else {
            return;
        };
        if let Some(ports) = self.cfg.as_ref().and_then(|c| c.shared_ports.as_ref()) {
            ports.record_host_first(ip, host_first);
        }
        self.hub.peers.record(ip, host_first);
    }
}

impl crate::net::Signal {
    /// Bind this authenticated incoming grant to its role's current endpoint.
    pub fn host_link(&self, observed: SocketAddr) -> Option<HostLink> {
        let cfg = self.link_config().clone();
        self.shared_endpoint()
            .map(|role| HostLink::from_role(&role, observed).with_config(cfg))
    }
}

/// 一个会话在发候选地址（[`DirectHub::offering`]），丢掉时不再算
struct Offering(Arc<DirectHub>);

impl Drop for Offering {
    fn drop(&mut self) {
        self.0.state.lock().unwrap().offering -= 1;
    }
}

/// 一个会话在等证书指纹是这个的控制端连过来（[`DirectHub::expect`]），丢掉时不再等
struct Expecting(Arc<DirectHub>, [u8; 32]);

impl Drop for Expecting {
    fn drop(&mut self) {
        self.0.state.lock().unwrap().expecting.remove(&self.1);
    }
}

impl DirectHub {
    /// 在被控端和服务器的连接上开始接受直连（`endpoint`、`punch`、`relay` 是 [`crate::net::Signal`] 里的）。
    /// 返回的任务丢掉时停止
    pub fn start(
        endpoint: &Endpoint,
        punch: &Punch,
        _relay: &Connection,
    ) -> Result<(Arc<Self>, OwnedTask<()>)> {
        Self::listen(endpoint, punch)
    }

    pub(crate) fn listen(endpoint: &Endpoint, punch: &Punch) -> Result<(Arc<Self>, OwnedTask<()>)> {
        let cert = Cert::generate()?;
        endpoint.set_server_config(Some(tls::server_config(&cert)?));
        let hub = Arc::new(Self {
            endpoint: endpoint.clone(),
            punch: punch.clone(),
            reverse: super::reverse::ReverseHub::new(cert.fingerprint),
            cert,
            state: Mutex::default(),
            expected: Notify::new(),
            peers: Default::default(),
        });
        let task = OwnedTask(tokio::spawn(hub.clone().accept()));
        Ok((hub, task))
    }

    fn offering(self: &Arc<Self>) -> Offering {
        self.state.lock().unwrap().offering += 1;
        Offering(self.clone())
    }

    fn expect(self: &Arc<Self>, controller: [u8; 32]) -> (mpsc::Receiver<Connection>, Expecting) {
        let (tx, rx) = mpsc::channel(1);
        self.state.lock().unwrap().expecting.insert(controller, tx);
        self.expected.notify_waiters();
        (rx, Expecting(self.clone(), controller))
    }

    async fn accept(self: Arc<Self>) {
        let arriving = Arc::new(Semaphore::new(MAX_ARRIVING));
        while let Some(incoming) = self.endpoint.accept().await {
            let wanted = self.state.lock().unwrap().offering > 0 || self.reverse.listening();
            let permit = arriving.clone().try_acquire_owned();
            let (true, Ok(permit)) = (wanted, permit) else {
                incoming.refuse();
                continue;
            };
            let hub = self.clone();
            tokio::spawn(async move {
                let _permit = permit;
                let from = incoming.remote_address();
                match tokio::time::timeout(CONNECT_TIMEOUT, hub.arrive(incoming)).await {
                    Ok(Ok(())) => {}
                    Ok(Err(e)) => debug!(%from, "refused a direct connection: {e:#}"),
                    Err(_) => debug!(%from, "a direct connection isn't expected by any session"),
                }
            });
        }
    }

    /// 控制端连过来：握手，按它证书的指纹交给在等它的会话（会话可能还没收到它的回答：等一会儿）
    async fn arrive(&self, incoming: quinn::Incoming) -> Result<()> {
        let conn = incoming.accept()?.await?;
        let fp = tls::peer_fingerprint(&conn).context("no client certificate")?;
        // Reverse dials present the remote host certificate; forward dials
        // present a fresh per-session controller certificate. Never dispatch
        // on an address or an unauthenticated stream header.
        if self.reverse.expects_peer(&fp) {
            Trace::new("shared-listener", 0, 0).stage("incoming-reverse-quic");
            return self.reverse.bind_incoming(conn, fp).await;
        }
        anyhow::ensure!(self.state.lock().unwrap().offering > 0, "no host session is offering");
        loop {
            let expected = self.expected.notified();
            let to = self.state.lock().unwrap().expecting.get(&fp).cloned();
            if let Some(to) = to {
                return to.send(conn).await.ok().context("the session ended");
            }
            expected.await;
        }
    }
}

/// 会话的直连任务要的东西（[`crate::host::HostStreams`] 给）
pub(crate) struct Session {
    pub link: HostLink,
    pub session_id: u64,
    /// 会话的两条路：直连通了接上去、断了拿下来，画面、声音走哪条由这里决定
    pub paths: Paths,
    /// 发探测（控制数据报，每条路各一个）
    pub datagrams: DatagramSender,
    /// 弹回来的探测：从哪条路来、发出的时刻（`ControllerDatagram::Echo`，读任务转过来的）
    pub echoes: mpsc::Receiver<(Via, u64)>,
    /// 直连上来的流、数据报交给会话
    pub feed: Feed,
    /// 发 [`HostMsg::Direct`]
    pub out: Outbox,
    /// 控制端的回答（[`airhand_proto::session::ControllerMsg::Direct`]，读任务转过来的）
    pub answers: watch::Receiver<Option<DirectOffer>>,
    /// 画面的确认交给谁（平台的，会话开始时才有）：换路时告诉它
    pub acks: Arc<OnceLock<Arc<dyn Acks>>>,
    /// 直连断了要一个关键帧：交给会话
    pub keyframe: mpsc::WeakSender<Request>,
    /// 会话开始了（发了 Hello）才开始：之前不把本机的地址告诉控制端
    pub started: Arc<Notify>,
}

/// 会话的直连任务（见模块说明）。会话结束时被丢掉
pub(crate) async fn run(mut s: Session) {
    Trace::new("host", s.session_id, 0).emit(|| Event::Waiting);
    s.started.notified().await;
    let mut round = 0;
    let mut failures = 0;
    let mut reports = diagnostics::RoundReports::default();
    let mut prefer_host_first = s.link.prefers_host_first();
    loop {
        // 强制中转时暂停建链；控制中心关闭开关后，马上发新一轮候选地址。
        if s.answers
            .wait_for(|a| !a.as_ref().is_some_and(|a| a.force_relay))
            .await
            .is_err()
        {
            return;
        }
        round += 1;
        if (round - 1) % super::EXPLORATION_ROUNDS == 0 {
            prefer_host_first = s.link.prefers_host_first();
        }
        let plan = super::host_plan(round, prefer_host_first);
        let role = s.link.role.as_ref().and_then(|r| r.upgrade());
        let (alternate, mut ephemeral) = match plan.host_socket {
            super::SlotSocket::Primary => (None, None),
            super::SlotSocket::AlternateOrEphemeral => {
                if let Some(alt) = super::available_alternate(role.as_deref()) {
                    (Some(alt), None)
                } else if let Some(cfg) = s.link.cfg.as_deref() {
                    (None, super::HostEphemeral::open(cfg).await)
                } else {
                    (None, None)
                }
            }
            super::SlotSocket::FreshEphemeral => {
                let eph = match s.link.cfg.as_deref() {
                    Some(cfg) => super::HostEphemeral::open(cfg).await,
                    None => None,
                };
                if eph.is_some() {
                    (None, eph)
                } else {
                    (super::available_alternate(role.as_deref()), None)
                }
            }
        };
        let (hub, ours, endpoint_stage) = if let Some(eph) = &ephemeral {
            let addrs = candidates(&eph.hub.endpoint, &eph.probe.relay, eph.probe.observed, round).await;
            (eph.hub.clone(), addrs, "endpoint-ephemeral")
        } else if let Some(alt) = &alternate {
            let addrs = candidates(&alt.socket.hub.endpoint, &alt.relay, alt.observed, round).await;
            (alt.socket.hub.clone(), addrs, "endpoint-alternate")
        } else {
            let addrs = candidates(&s.link.hub.endpoint, s.paths.relay(), s.link.observed, round).await;
            (s.link.hub.clone(), addrs, "endpoint-primary")
        };
        let trace = Trace::new("host", s.session_id, round);
        trace.stage(endpoint_stage);
        trace.emit(|| Event::Offer { candidates: diagnostics::candidates(&ours) });
        debug!(
            session_id = s.session_id,
            round,
            host_first = plan.host_first,
            ?ours,
            "offering a direct path"
        );
        // 先开始接受再发：控制端一收到就会连过来
        let offering = hub.offering();
        let mut observation = hub.punch.observe(trace);
        let (punch_reports, expected) = reports.begin(round, true);
        let offer = DirectOffer {
            round,
            addrs: ours,
            cert: hub.cert.fingerprint,
            force_relay: false,
            reverse_cert: Some(hub.cert.fingerprint.to_vec()),
            punch_cookie: Some(observation.cookie()),
            punch_reports,
            host_first: plan.host_first,
            host_ready: false,
        };
        if s.out.send(&HostMsg::Direct(offer)).is_err() {
            return;
        }
        let conn = establish(&mut s, round, plan.host_first, &hub, &mut observation, &reports, expected).await;
        drop(observation);
        drop(offering);
        if let Some(eph) = &mut ephemeral {
            eph.probe.close_relay();
        }
        let used = match conn {
            Some((conn, first)) => {
                s.link.record_host_first(plan.host_first);
                info!(
                    session_id = s.session_id,
                    peer = %conn.remote_address(),
                    "direct path established"
                );
                trace.stage("direct-selected");
                serve(&mut s, conn, first, trace).await
            }
            None => false,
        };
        drop(ephemeral);
        if s.answers.borrow().as_ref().is_some_and(|a| a.force_relay) {
            continue;
        }
        if used {
            failures = 0;
            tokio::time::sleep(RETRY_AFTER_LOSS).await;
            continue;
        }
        // 没连上，或者连上了却用不了：都算没打通，间隔越来越长（不能每轮都当成"通过又断了"，那样会一直重来）
        // 遍历完整一轮双向首发时序和备用/临时端口之后再退避。
        let cycle_len = if s.link.cfg.is_some() || role.is_some() {
            super::EXPLORATION_ROUNDS
        } else {
            2
        };
        let try_next_pair = round % cycle_len != 0;
        let wait = if try_next_pair { Duration::ZERO } else { RETRY_AFTER_FAILURE[failures] };
        trace.emit(|| Event::Retry { seconds: wait.as_secs() });
        if !try_next_pair {
            failures = (failures + 1).min(RETRY_AFTER_FAILURE.len() - 1);
        }
        debug!(
            session_id = s.session_id,
            round, "no direct path this round"
        );
        tokio::select! {
            () = tokio::time::sleep(wait) => {},
            _ = s.answers.wait_for(|a| a.as_ref().is_some_and(|a| a.force_relay)) => {},
        }
    }
}

/// 等控制端回答这一轮、打洞、等它连过来。返回它用的那条连接和它在上面开的第一条流（见 [`chosen`]）
async fn establish(
    s: &mut Session,
    round: u32,
    host_first: bool,
    hub: &Arc<DirectHub>,
    observation: &mut super::socket::PunchObservation,
    reports: &diagnostics::RoundReports,
    expected: Option<u32>,
) -> Option<(Connection, RecvStream)> {
    let trace = Trace::new("host", s.session_id, round);
    let answer = tokio::time::timeout(ANSWER_TIMEOUT, async {
        loop {
            let answer = s.answers.borrow_and_update().clone();
            if let Some(a) = answer {
                if a.round == round && !a.host_ready {
                    trace.peer_punch(expected, a.punch_reports);
                }
                if a.force_relay {
                    trace.stage("forced-relay");
                    return None;
                }
                if a.round == round && !a.host_ready {
                    return Some(a);
                }
            }
            s.answers.changed().await.ok()?;
        }
    })
    .await
    .inspect_err(|_| trace.stage("answer-timeout")).ok()
    .flatten()?;
    observation.share_counts(round, reports.slot_for(answer.punch_reports));
    let (mut arrived, _expecting) = hub.expect(answer.cert);
    let addrs = usable(&answer.addrs, &hub.endpoint);
    if answer.punch_cookie.is_some() { observation.negotiated(&addrs); }
    let mut observed_sources = observation.take_sources();
    let host_leads = host_first && answer.host_first;
    trace.emit(|| Event::Stage {
        outcome: if host_leads {
            "answer-host-first"
        } else if answer.reverse_cert.as_ref().is_some_and(|c| c.len() == 32) {
            "answer-reverse-enabled"
        } else {
            "answer-forward-only"
        },
    });
    trace.stage("punch-start");
    debug!(session_id = s.session_id, host_leads, ?addrs, "punching");
    if host_leads {
        // 先把本端第一轮打洞包同步发出去，在本地 NAT 建立出站映射，再通知控制端放行出站包。
        observation.prime(&addrs, answer.punch_cookie);
    }
    let round_timeout = if round <= super::EXPLORATION_ROUNDS {
        INITIAL_CONNECT_TIMEOUT
    } else {
        CONNECT_TIMEOUT
    };
    let out = s.out.clone();
    let cert_fp = hub.cert.fingerprint;
    // 往控制端的地址发打洞包（打开本端 NAT 上的映射，控制端的握手包才进得来），同时等它连过来
    tokio::time::timeout(round_timeout, async {
        tokio::select! {
            () = observation.burst(&addrs, answer.punch_cookie) => None,
            () = async {
                tokio::time::sleep(Duration::from_millis(8)).await;
                let ready = DirectOffer {
                    round,
                    addrs: Vec::new(),
                    cert: cert_fp,
                    force_relay: false,
                    reverse_cert: None,
                    punch_cookie: None,
                    punch_reports: None,
                    host_first: true,
                    host_ready: true,
                };
                let _ = out.send(&HostMsg::Direct(ready));
                trace.stage("host-first-ready-sent");
                std::future::pending::<()>().await
            }, if host_leads => unreachable!(),
            c = chosen(&mut arrived) => { if c.is_some() {trace.stage("forward-selected");} c },
            Some(c) = reverse_connect(hub, &answer, &addrs, &mut observed_sources, s.session_id) => Some(c),
            _ = s.answers.wait_for(|a| a.as_ref().is_some_and(|a| a.force_relay)) => None,
        }
    })
    .await
    .inspect_err(|_| trace.stage("round-timeout")).ok()
    .flatten()
}

/// 被控端也主动连接控制端：先发送短绑定流，再等控制端在胜出的连接上开控制通道。
/// 没有协商能力、或所有反向尝试都失败时返回 None，不影响原方向的打洞。
async fn reverse_connect(
    hub: &DirectHub,
    answer: &DirectOffer,
    addrs: &[SocketAddr],
    observed: &mut mpsc::Receiver<SocketAddr>,
    session_id: u64,
) -> Option<(Connection, RecvStream)> {
    let fingerprint: [u8; 32] = answer.reverse_cert.as_ref()?.as_slice().try_into().ok()?;
    let trace = Trace::new("host", session_id, answer.round);
    let config = client_config(&hub.cert, fingerprint).inspect_err(|_| trace.stage("reverse-tls-setup-failed")).ok()?;
    super::dial::race(&hub.endpoint, config, addrs, observed, trace, move |index, addr, conn| async move {
        super::reverse::bind(&conn, session_id).await.inspect_err(|_| trace.dial(index, addr, "binding-failed"))?;
        trace.dial(index, addr, "binding-sent");
        let first = conn.accept_uni().await.inspect_err(|_| trace.dial(index, addr, "control-lane-not-received"))?;
        trace.dial(index, addr, "reverse-selected");
        Ok((conn, first))
    }).await.ok()
}

/// 控制端连过来的直连里它用的那一条，和它在上面开的第一条流。
///
/// 它往本端的每个地址都发起连接，好几个地址通到这里时（同一台电脑的不同地址、局域网的 IPv4 和 IPv6……）会连上好几条。
/// 它用它那边先连上的那条，马上在上面开控制通道，其余的关掉；这边要是也拿先连上的那条，两边的"先"不一定是同一条：
/// 这边用着它已经关掉的那条，它用着这边不要的那条，直连通了却用不上。所以这边等的是第一条开了流的连接。
/// 其余的连接随之丢掉（关掉）。`arrived` 没有连接要来了时返回 `None`
async fn chosen(arrived: &mut mpsc::Receiver<Connection>) -> Option<(Connection, RecvStream)> {
    let mut opened = JoinSet::new();
    loop {
        tokio::select! {
            Some(conn) = arrived.recv() => {
                opened.spawn(async move {
                    let first = conn.accept_uni().await;
                    (conn, first)
                });
            }
            // 只匹配 `Some(_)`：没被选中、被关掉的连接不能让这个分支在这一轮 select 里停用（见 lanes 的 Router::run）
            Some(r) = opened.join_next() => {
                if let Ok((conn, Ok(first))) = r {
                    return Some((conn, first));
                }
            }
            else => return None,
        }
    }
}

/// 直连通着的时候：两条路上探测，按 [`Selector`] 换路，直到直连断了。`first`：控制端在它上面开的第一条流。
/// 本端的通道开不了（直连没用上）时返回 false
async fn serve(s: &mut Session, conn: Connection, first: RecvStream, trace: Trace) -> bool {
    let mut tasks = JoinSet::new();
    tasks.spawn(accept_direct(
        conn.clone(),
        s.session_id,
        s.feed.clone(),
        Some(first),
    ));
    match open_lane(&conn, s.session_id, SessionLane::Control).await {
        Ok(send) => {
            tasks.spawn(s.paths.attach(conn.clone(), send));
            trace.stage("direct-attached");
        }
        Err(e) => {
            warn!(
                session_id = s.session_id,
                "can't open the direct lanes: {e:#}"
            );
            trace.stage("control-lane-failed");
            conn.close(0u32.into(), b"lanes");
            return false;
        }
    }
    let mut sel = Selector::default();
    let mut relay_echoes = 0u32;
    let mut direct_echoes = 0u32;
    let mut next_report = Instant::now() + Duration::from_secs(5);
    let mut broken = s.paths.broken();
    let mut fast_probes = 0u8;
    let mut next_probe = Instant::now();
    let mut next_relay_probe = Instant::now();
    loop {
        let switch = tokio::select! {
            _ = tokio::time::sleep_until(next_probe) => {
                let now = Instant::now();
                let probe = HostDatagram::Probe { t: now_us() };
                s.datagrams.send_on(Via::Direct, &probe);
                sel.probed(Via::Direct);
                let relay_interval = if sel.media() == Via::Direct {
                    if sel.rtt(Via::Direct).is_some_and(|r| r < 10.0) {
                        Duration::from_secs(5)
                    } else {
                        Duration::from_secs(2)
                    }
                } else {
                    PROBE_EVERY
                };
                if now >= next_relay_probe || sel.media() != Via::Direct {
                    s.datagrams.send_on(Via::Relay, &probe);
                    sel.probed(Via::Relay);
                    next_relay_probe = now + relay_interval;
                }
                if fast_probes < 3 && sel.media() != Via::Direct {
                    fast_probes += 1;
                    next_probe = now + Duration::from_millis(20);
                } else {
                    next_probe = now + PROBE_EVERY;
                }
                if now >= next_report {
                    trace.emit(|| Event::Probes { relay_echoes, direct_echoes, direct: sel.media() == Via::Direct });
                    relay_echoes = 0;
                    direct_echoes = 0;
                    next_report = now + Duration::from_secs(10);
                }
                sel.decide(now)
            }
            e = s.echoes.recv() => {
                let Some((via, t)) = e else { break };
                match via { Via::Relay => relay_echoes += 1, Via::Direct => direct_echoes += 1 }
                let rtt = now_us().saturating_sub(t) as f64 / 1000.0;
                let now = Instant::now();
                sel.sample(via, rtt, now);
                if sel.media() != Via::Direct {
                    sel.decide(now)
                } else {
                    None
                }
            }
            r = broken.changed() => {
                if r.is_err() {
                    break;
                }
                Some(sel.broken(Instant::now()))
            }
            e = conn.closed() => {
                info!(session_id = s.session_id, "direct path closed: {e}");
                break;
            }
            r = s.answers.changed() => {
                if r.is_err() || s.answers.borrow().as_ref().is_some_and(|a| a.force_relay) {
                    break;
                }
                None
            }
        };
        if let Some(sw) = switch {
            trace.emit(|| Event::Path { direct: sw.to == Via::Direct, reason: if sw.lost { "direct-unhealthy" } else { "healthy-direct" } });
            info!(
                session_id = s.session_id,
                to = ?sw.to,
                lost = sw.lost,
                relay_ms = ?sel.rtt(Via::Relay),
                direct_ms = ?sel.rtt(Via::Direct),
                "video and audio switch paths"
            );
            apply(s, sw);
        }
    }
    if sel.media() == Via::Direct {
        trace.emit(|| Event::Path { direct: false, reason: "direct-detached" });
        apply(
            s,
            Switch {
                to: Via::Relay,
                lost: true,
            },
        );
    }
    s.paths.detach();
    trace.stage("direct-detached");
    conn.close(0u32.into(), b"closed");
    true
}

/// 换路：画面、声音的写任务下一帧走新的路，告诉平台的码率控制（新的路时延不一样；断了的话在途的帧不会确认了），
/// 断了的话要一个关键帧（接收端不再等断在直连上的帧）
fn apply(s: &Session, sw: Switch) {
    s.paths.set_media(sw.to);
    if let Some(acks) = s.acks.get() {
        acks.path_changed(sw.lost);
    }
    if sw.lost
        && let Some(tx) = s.keyframe.upgrade()
    {
        let _ = tx.try_send(Request::Keyframe(None));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::tests::quic_pair;

    /// 控制端从两个地址都连上了：先到这边的那条它没选（还没来得及关），它在后到的那条上开了控制通道。
    /// 这边要用后那条，而不是先连上的那条（那样两边用的不是同一条，直连通了却用不上）
    #[tokio::test]
    async fn the_host_uses_the_connection_the_controller_chose() {
        let (_ignored, first) = quic_pair().await;
        let (picked, second) = quic_pair().await;
        let want = second.stable_id();
        let (tx, mut arrived) = mpsc::channel(1);
        tokio::spawn(async move {
            tx.send(first).await.unwrap();
            tx.send(second).await.unwrap();
        });
        let controller = async {
            tokio::time::sleep(Duration::from_millis(50)).await;
            let mut lane = picked.open_uni().await.unwrap();
            lane.write_all(b"lane").await.unwrap();
            lane
        };
        let (got, _lane) = tokio::join!(
            tokio::time::timeout(Duration::from_secs(5), chosen(&mut arrived)),
            controller
        );
        let (conn, mut stream) = got.unwrap().unwrap();
        assert_eq!(conn.stable_id(), want);
        let mut b = [0u8; 4];
        stream.read_exact(&mut b).await.unwrap();
        assert_eq!(&b, b"lane");
    }

    /// A QUIC connection can arrive before the peer's control lane is ready.
    /// If that connection closes without opening a lane, a later candidate that
    /// does open one must still be eligible to win this round.
    #[tokio::test]
    async fn a_connection_without_a_control_lane_does_not_block_a_later_candidate() {
        let (_first_peer, first) = quic_pair().await;
        first.close(0u32.into(), b"candidate has no control lane");
        let (controller, second) = quic_pair().await;
        let want = second.stable_id();
        let (tx, mut arrived) = mpsc::channel(2);
        tx.send(first).await.unwrap();
        tx.send(second).await.unwrap();

        let controller_lane = async {
            let mut lane = controller.open_uni().await.unwrap();
            lane.write_all(b"control").await.unwrap();
            lane
        };
        let (chosen, _lane) = tokio::join!(
            tokio::time::timeout(Duration::from_secs(5), chosen(&mut arrived)),
            controller_lane,
        );
        let (conn, mut stream) = chosen
            .unwrap()
            .expect("the later usable candidate was ignored");
        assert_eq!(conn.stable_id(), want);
        let mut header = [0u8; 7];
        stream.read_exact(&mut header).await.unwrap();
        assert_eq!(&header, b"control");
    }

    /// 一条连接也没来、也不会再来了：不等
    #[tokio::test]
    async fn no_connection_no_choice() {
        let (tx, mut arrived) = mpsc::channel::<Connection>(1);
        drop(tx);
        assert!(chosen(&mut arrived).await.is_none());
    }
}
