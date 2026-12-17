//! 控制端的直连（见 [`super`] 的模块说明）：被控端发来一轮候选地址和它的证书指纹（`HostMsg::Direct`），回答本端的
//! 地址和本端证书的指纹，从连中转的 endpoint 往它的每个地址发起 QUIC 连接（先连上的胜出，TLS 只认被控端给的指纹）；
//! 通了之后接到会话的 [`Paths`] 上（控制通道、Ping / 确认也从直连发一份），直连上被控端发来的流、数据报交给会话。
//! 被控端的探测由会话的接收端从同一条路弹回去（[`crate::controller::HostReceiver`]）。
//!
//! 好几个地址可能通到同一个被控端（同一台电脑的不同地址、局域网的 IPv4 和 IPv6……），两边都会连上好几条：
//! 用哪一条由这边决定，选中之后马上在上面开控制通道、其余的关掉，被控端认的是先开了流的那一条（见 [`super::host`]）。

use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;

use airhand_proto::SessionLane;
use airhand_proto::session::DirectOffer;
use anyhow::Result;
use quinn::{Connection, Endpoint};
use tokio::sync::{mpsc, watch};
use tokio::task::JoinSet;
use tracing::{debug, info, warn};

use super::reverse::ReverseHub;
use super::diagnostics::{self, Event, Trace};
use super::tls::{Cert, client_config};
use super::{Paths, Punch, candidates, usable};
use crate::lanes::{Feed, accept_direct, open_lane};

/// 控制端等待直连的上限。被控端提前换轮时，以新一轮的候选地址为准。
const CONNECT_TIMEOUT: Duration = Duration::from_secs(8);
/// 被控端首发轮（`host_first`）等待 `host_ready` 因果通知的兜底上限
const HOST_FIRST_RELEASE_TIMEOUT: Duration = Duration::from_millis(800);

/// 只有更高轮次的候选地址可以替换当前连接。host_ready 只用于放行本轮首发。
async fn next_round_offer(
    offers: &mut mpsc::Receiver<DirectOffer>,
    after: u32,
) -> Option<DirectOffer> {
    loop {
        match offers.recv().await {
            Some(o) if o.host_ready || o.round <= after => continue,
            other => return other,
        }
    }
}

/// 控制端会话的直连任务要的东西
pub(crate) struct Session {
    pub cfg: Option<Arc<crate::net::LinkConfig>>,
    pub role_endpoint: Option<Arc<crate::net::SharedEndpoint>>,
    pub endpoint: Endpoint,
    pub punch: Punch,
    pub session_id: u64,
    /// 服务器看到的本机地址（`SessionGrant::observed`）
    pub observed: SocketAddr,
    /// 会话的两条路：直连通了接上去、断了拿下来
    pub paths: Paths,
    /// 直连上来的流、数据报交给这个会话
    pub feed: Feed,
    /// 被控端发来的候选地址（会话的读任务转过来的）
    pub offers: mpsc::Receiver<DirectOffer>,
    /// 控制中心的选路开关；变化时通知被控端并停止或恢复直连。
    pub force_relay: watch::Receiver<bool>,
    pub reverse: Option<Arc<ReverseHub>>,
    #[cfg(feature = "test-hooks")]
    pub disable_outbound: bool,
    /// 回答被控端（`ControllerMsg::Direct`，排进命令队列）
    pub answer: Box<dyn Fn(DirectOffer) + Send + Sync>,
}

/// 会话的直连任务（见模块说明）。被控端不再发候选地址（会话结束）时返回
pub(crate) async fn run(s: Session) {
    let Session {
        cfg,
        role_endpoint,
        endpoint,
        punch,
        session_id,
        observed,
        paths,
        feed,
        mut offers,
        mut force_relay,
        reverse,
        #[cfg(feature = "test-hooks")]
        disable_outbound,
        answer,
    } = s;
    let startup = Trace::new("controller", session_id, 0);
    startup.emit(|| Event::Waiting);
    let cert = match Cert::generate() {
        Ok(c) => c,
        Err(e) => {
            startup.stage("certificate-unavailable");
            warn!(session_id, "direct paths are unavailable: {e:#}");
            return;
        }
    };
    let mut next: Option<DirectOffer> = None;
    let mut last_answer: Option<DirectOffer> = None;
    let mut reports = diagnostics::RoundReports::default();
    let mut cycle_swapped = false;
    loop {
        let forced = *force_relay.borrow_and_update();
        if let Some(last) = &mut last_answer {
            if last.force_relay != forced {
                last.force_relay = forced;
                last.punch_reports = None; // Policy-only update, not a new round.
                answer(last.clone());
            }
        }
        let last_round = last_answer.as_ref().map_or(0, |a| a.round);
        let offer = match next.take() {
            Some(o) => o,
            None => tokio::select! {
                o = next_round_offer(&mut offers, last_round) => match o {
                    Some(o) => o,
                    None => return,
                },
                r = force_relay.changed() => {
                    if r.is_err() { return; }
                    continue;
                }
            },
        };
        let forced = *force_relay.borrow_and_update();
        let slot_socket =
            super::controller_socket_for_round(offer.round, offer.host_first, &mut cycle_swapped);
        let (alternate, mut ephemeral) = if forced {
            (None, None)
        } else {
            match slot_socket {
                super::SlotSocket::Primary => (None, None),
                super::SlotSocket::AlternateOrEphemeral => {
                    if let Some(alt) = super::available_alternate(role_endpoint.as_deref()) {
                        (Some(alt), None)
                    } else if let Some(cfg) = cfg.as_deref() {
                        (None, super::ControllerEphemeral::open(cfg).await)
                    } else {
                        (None, None)
                    }
                }
                super::SlotSocket::FreshEphemeral => {
                    let eph = match cfg.as_deref() {
                        Some(cfg) => super::ControllerEphemeral::open(cfg).await,
                        None => None,
                    };
                    if eph.is_some() {
                        (None, eph)
                    } else {
                        (super::available_alternate(role_endpoint.as_deref()), None)
                    }
                }
            }
        };
        let (round_endpoint, round_punch, round_reverse, ours, endpoint_stage) =
            if let Some(eph) = &ephemeral {
                let addrs =
                    candidates(&eph.probe.endpoint, &eph.probe.relay, eph.probe.observed, offer.round).await;
                (
                    eph.probe.endpoint.clone(),
                    eph.probe.punch.clone(),
                    Some(eph.reverse.clone()),
                    addrs,
                    "endpoint-ephemeral",
                )
            } else if let Some(alt) = &alternate {
                let addrs = candidates(&alt.socket.endpoint, &alt.relay, alt.observed, offer.round).await;
                (
                    alt.socket.endpoint.clone(),
                    alt.socket.punch.clone(),
                    Some(alt.socket.hub.reverse.clone()),
                    addrs,
                    "endpoint-alternate",
                )
            } else {
                let addrs = candidates(&endpoint, paths.relay(), observed, offer.round).await;
                (
                    endpoint.clone(),
                    punch.clone(),
                    reverse.clone(),
                    addrs,
                    "endpoint-primary",
                )
            };
        let trace = Trace::new("controller", session_id, offer.round);
        trace.stage(endpoint_stage);
        let addrs = usable(&offer.addrs, &round_endpoint);
        let forced = *force_relay.borrow_and_update();
        // 先登记再回答，避免被控端的反向连接比信令处理更快。
        let (punch_reports, expected) = reports.begin(offer.round, !forced);
        trace.peer_punch(expected, offer.punch_reports);
        let mut incoming = if !forced && offer.reverse_cert.as_ref().is_some_and(|c| c.len() == 32)
        {
            round_reverse.as_ref().map(|hub| hub.expect(offer.cert, session_id))
        } else {
            None
        };
        debug!(session_id, round = offer.round, host_first = offer.host_first, ?ours, theirs = ?offer.addrs, "the host offers a direct path");
        trace.emit(|| Event::Answer { local: diagnostics::candidates(&ours), usable_remote: diagnostics::candidates(&addrs), reverse: incoming.is_some(), forced });
        let mut observation = (!forced).then(|| round_punch.observe(trace));
        let response = DirectOffer {
            round: offer.round,
            addrs: ours,
            cert: cert.fingerprint,
            force_relay: forced,
            punch_reports,
            punch_cookie: observation.as_ref().and_then(|o| offer.punch_cookie.map(|_| o.cookie())),
            reverse_cert: incoming
                .as_ref()
                .and(round_reverse.as_ref())
                .map(|hub| hub.cert.to_vec()),
            host_first: offer.host_first && !forced,
            host_ready: false,
        };
        answer(response.clone());
        last_answer = Some(response);
        if forced {
            continue;
        }
        let mut observation = observation.take().expect("registered before answering");
        observation.share_counts(offer.round, reports.slot_for(offer.punch_reports));
        if offer.punch_cookie.is_some() { observation.negotiated(&addrs); }
        let mut observed_sources = observation.take_sources();
        let accepting_reverse = incoming.is_some();

        let mut early_selected: Option<(Connection, bool)> = None;
        if offer.host_first {
            trace.stage("waiting-host-first");
            let release_deadline = tokio::time::sleep(HOST_FIRST_RELEASE_TIMEOUT);
            tokio::pin!(release_deadline);
            let mut released = false;
            let mut abort_round = false;
            while !released {
                tokio::select! {
                    c = async {
                        if let Some((rx, _)) = &mut incoming {
                            if let Some(conn) = rx.recv().await { return conn; }
                        }
                        std::future::pending::<Connection>().await
                    } => {
                        early_selected = Some((c, true));
                        break;
                    }
                    () = &mut release_deadline => {
                        trace.stage("host-first-timeout-release");
                        released = true;
                    }
                    r = force_relay.changed() => {
                        if r.is_err() { return; }
                        abort_round = true;
                        break;
                    }
                    o = offers.recv() => match o {
                        Some(o) if o.round == offer.round && o.host_ready => {
                            trace.stage("host-first-released");
                            released = true;
                        }
                        Some(o) if o.host_ready || o.round <= offer.round => {}
                        other => {
                            next = other;
                            if next.is_none() { return; }
                            abort_round = true;
                            break;
                        }
                    },
                }
            }
            if abort_round {
                continue;
            }
        }

        let (conn, from_host) = match early_selected {
            Some(selected) => selected,
            None => tokio::select! {
                () = observation.burst(&addrs, offer.punch_cookie), if accepting_reverse => unreachable!(),
                c = async {
                    #[cfg(feature = "test-hooks")]
                    if disable_outbound { return std::future::pending::<Connection>().await; }
                    match connect(&round_endpoint, &cert, offer.cert, &addrs, &mut observed_sources, trace).await {
                        Ok(c) => c,
                        Err(e) => {
                            debug!(session_id, "forward direct attempts failed: {e:#}");
                            // 一边失败不能取消另一边正在进行的连接。
                            std::future::pending::<Connection>().await
                        }
                    }
                } => (c, false),
                c = async {
                    if let Some((rx, _)) = &mut incoming {
                        if let Some(conn) = rx.recv().await { return conn; }
                    }
                    std::future::pending::<Connection>().await
                } => (c, true),
                () = tokio::time::sleep(CONNECT_TIMEOUT) => {
                    trace.stage("round-timeout");
                    debug!(session_id, "no direct path this round");
                    continue;
                }
                r = force_relay.changed() => {
                    if r.is_err() { return; }
                    continue;
                }
                // 被控端已经开始下一轮了
                o = next_round_offer(&mut offers, offer.round) => {
                    next = o;
                    if next.is_none() { return; }
                    continue;
                }
            },
        };
        drop(observation);
        drop(incoming);
        if let Some(eph) = &mut ephemeral {
            eph.probe.close_relay();
        }
        trace.stage(if from_host { "reverse-selected" } else { "forward-selected" });
        // 只在选中的连接上开控制流。换轮或强制中转优先于同时就绪的建流结果。
        // 写头可能只完成了一部分，取消时先关掉这条直连，再释放建流任务。
        let opened = {
            let opening = open_lane(&conn, session_id, SessionLane::Control);
            tokio::pin!(opening);
            tokio::select! {
                biased;
                forced = force_relay.wait_for(|forced| *forced) => {
                    conn.close(0u32.into(), b"relay only");
                    if forced.is_err() { return; }
                    continue;
                }
                newer = next_round_offer(&mut offers, offer.round) => {
                    conn.close(0u32.into(), b"round ended");
                    let Some(newer) = newer else { return };
                    next = Some(newer);
                    continue;
                }
                result = &mut opening => result,
            }
        };
        let send = match opened {
            Ok(s) => s,
            Err(e) => {
                debug!(session_id, "can't open the direct lanes: {e:#}");
                trace.stage("control-lane-failed");
                conn.close(0u32.into(), b"lanes");
                continue;
            }
        };
        if *force_relay.borrow() {
            conn.close(0u32.into(), b"relay only");
            continue;
        }
        info!(session_id, peer = %conn.remote_address(), initiated_by = if from_host { "host" } else { "controller" }, "direct path established");
        if endpoint_stage == "endpoint-primary"
            && !offer.host_first
            && let Some(ports) = cfg.as_ref().and_then(|c| c.shared_ports.as_ref())
        {
            ports.record_host_first_if_absent(conn.remote_address().ip(), true);
            if let Some(relay_observed) = offer.addrs.first() {
                ports.record_host_first_if_absent(relay_observed.ip(), true);
            }
        }
        let mut tasks = JoinSet::new();
        trace.stage("direct-attached");
        tasks.spawn(accept_direct(conn.clone(), session_id, feed.clone(), None));
        tasks.spawn(paths.attach(conn.clone(), send));
        tokio::select! {
            e = conn.closed() => info!(session_id, "direct path closed: {e}"),
            o = next_round_offer(&mut offers, offer.round) => next = o,
            _ = force_relay.changed() => {},
        }
        trace.stage("direct-detached");
        paths.detach();
        drop(tasks);
        conn.close(0u32.into(), b"closed");
        drop(ephemeral);
        if next.is_none() && offers.is_closed() {
            return;
        }
    }
}

/// 往被控端的每个地址发起直连，先连上的胜出：其余的随之取消，已经连上的随之关掉（它们上面一条流也没开过，
/// 被控端不会选它们）。TLS 握手完成时两边就确认了对方（见 [`super::tls`]）
async fn connect(
    endpoint: &Endpoint,
    cert: &Cert,
    host: [u8; 32],
    addrs: &[SocketAddr],
    observed: &mut mpsc::Receiver<SocketAddr>,
    trace: Trace,
) -> Result<Connection> {
    let config = client_config(cert, host)?;
    super::dial::race(endpoint, config, addrs, observed, trace, |_, _, conn| async move {
        Ok(conn)
    }).await
}

#[cfg(test)]
mod tests;
