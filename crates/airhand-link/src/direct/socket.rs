//! 连中转用的 UDP socket：quinn 照常用它收发；打洞时从**同一个** socket 发几个字节（同一个本地端口，
//! 也就是服务器看到的那个 NAT 映射），对方的 NAT 才认得出来、放行之后的直连。
//!
//! socket 是双栈的（IPv6，同时收发 IPv4）：中转走哪种地址都行，直连也能两种地址都试（见 [`super::candidates`]）。
//! 系统不让开双栈的（关掉了 IPv6）退回按中转的地址族开。收发缓冲区调大了（见 [`crate::udp`]）。

use std::collections::HashMap;
use std::io::{self, IoSliceMut};
use std::net::{Ipv4Addr, Ipv6Addr, SocketAddr};
use std::pin::Pin;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::task::{Context, Poll};
use std::time::Duration;

use quinn::udp::{RecvMeta, Transmit};
use quinn::{AsyncUdpSocket, Runtime, UdpPoller};
use tokio::sync::mpsc;

use super::diagnostics::{Event, PunchSource, Trace};

/// 打洞包：几个字节，第一个字节是 0。不是 QUIC 包（QUIC 的短包头后面至少还有 8 字节的连接 ID），
/// 对方的 quinn 收到了直接丢掉，也不会回一个无状态重置
const PUNCH: [u8; 4] = [0, b'a', b'h', b'p'];
const TAGGED_LEN: usize = PUNCH.len() + 16;
// Preserve enough distinct punch sources for every advertised candidate plus
// the full bounded set of remapped ports learned by `dial::race`.
const MAX_SOURCES: usize = airhand_proto::session::MAX_DIRECT_ADDRS * 2;

fn tagged_packet(cookie: [u8; 16]) -> [u8; TAGGED_LEN] {
    let mut bytes = [0; TAGGED_LEN];
    bytes[..PUNCH.len()].copy_from_slice(&PUNCH);
    bytes[PUNCH.len()..].copy_from_slice(&cookie);
    bytes
}

#[derive(Default)]
struct Observers {
    table: Mutex<HashMap<[u8; 16], Arrivals>>,
    active: AtomicUsize,
}

// Avoid accidentally formatting endpoint addresses or round cookies through PunchSocket.
impl std::fmt::Debug for Observers {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("Observers")
    }
}

struct Arrivals {
    sources: Vec<(SocketAddr, u32)>,
    total: u32,
    notify: mpsc::Sender<SocketAddr>,
}

impl Observers {
    fn has_active(&self) -> bool {
        self.active.load(Ordering::Relaxed) != 0
    }

    fn register(&self) -> ([u8; 16], mpsc::Receiver<SocketAddr>) {
        let (notify, rx) = mpsc::channel(MAX_SOURCES);
        let mut table = self.table.lock().unwrap();
        loop {
            let cookie = rand::random();
            if let std::collections::hash_map::Entry::Vacant(slot) = table.entry(cookie) {
                slot.insert(Arrivals {
                    sources: Vec::new(),
                    total: 0,
                    notify,
                });
                self.active.store(table.len(), Ordering::Release);
                return (cookie, rx);
            }
        }
    }

    fn unregister(&self, cookie: &[u8; 16]) -> Option<Arrivals> {
        let mut table = self.table.lock().unwrap();
        let removed = table.remove(cookie);
        self.active.store(table.len(), Ordering::Release);
        removed
    }

    fn received(&self, data: &[u8], source: SocketAddr) {
        if !self.has_active() || data.len() != TAGGED_LEN || !data.starts_with(&PUNCH) {
            return;
        }
        let cookie: &[u8; 16] = (&data[PUNCH.len()..]).try_into().unwrap();
        let mut table = self.table.lock().unwrap();
        let Some(arrivals) = table.get_mut(cookie) else {
            return;
        };
        arrivals.total = arrivals.total.saturating_add(1);
        let source = super::canonical(source);
        if let Some((_, count)) = arrivals.sources.iter_mut().find(|(a, _)| *a == source) {
            *count = count.saturating_add(1);
        } else if arrivals.sources.len() < MAX_SOURCES {
            arrivals.sources.push((source, 1));
            let _ = arrivals.notify.try_send(source);
        }
    }

    /// GRO may include several datagrams in a buffer, including a short tail.
    /// Strip only our non-QUIC markers and preserve all QUIC segments in order.
    fn filter(&self, buf: &mut [u8], packet: &mut RecvMeta) {
        let len = packet.len;
        if len < TAGGED_LEN {
            return;
        }
        let stride = if packet.stride == 0 {
            len
        } else {
            packet.stride
        };
        if stride != TAGGED_LEN && len % stride != TAGGED_LEN && len != TAGGED_LEN {
            return;
        }
        let mut kept = 0;
        for start in (0..len).step_by(stride) {
            let end = start.saturating_add(stride).min(len);
            let data = &buf[start..end];
            if data.len() == TAGGED_LEN && data.starts_with(&PUNCH) {
                self.received(data, packet.addr);
            } else {
                if kept != start {
                    buf.copy_within(start..end, kept);
                }
                kept += end - start;
            }
        }
        packet.len = kept;
    }
}

pub(super) struct PunchObservation {
    punch: Punch,
    cookie: [u8; 16],
    sources: Option<mpsc::Receiver<SocketAddr>>,
    advertised: Option<Vec<SocketAddr>>,
    trace: Trace,
    report: Option<(u32, super::diagnostics::ReportSlot)>,
    sends: Mutex<Option<(u32, u32)>>,
    primed: bool,
}

impl PunchObservation {
    pub(super) fn share_counts(&mut self, round: u32, slot: Option<super::diagnostics::ReportSlot>) {
        self.report = slot.map(|slot| (round, slot));
    }

    /// Synchronously transmit the first sweep of punch markers so our local NAT
    /// creates an outbound mapping before signaling `host_ready` to the peer.
    pub(super) fn prime(&mut self, addrs: &[SocketAddr], cookie: Option<[u8; 16]>) {
        if self.primed {
            return;
        }
        let counts = self.report.as_ref().map(|_| &self.sends);
        self.punch.prime_counted(addrs, self.trace, cookie, counts);
        self.primed = true;
    }

    pub(super) async fn burst(&self, addrs: &[SocketAddr], cookie: Option<[u8; 16]>) {
        let counts = self.report.as_ref().map(|_| &self.sends);
        self.punch
            .burst_counted(addrs, self.trace, cookie, counts, self.primed)
            .await
    }

    pub(super) fn cookie(&self) -> [u8; 16] {
        self.cookie
    }

    pub(super) fn negotiated(&mut self, addrs: &[SocketAddr]) {
        self.advertised = Some(
            addrs
                .iter()
                .take(MAX_SOURCES)
                .copied()
                .map(super::canonical)
                .collect(),
        );
    }

    pub(super) fn take_sources(&mut self) -> mpsc::Receiver<SocketAddr> {
        self.sources.take().expect("one consumer per direct round")
    }
}

impl Drop for PunchObservation {
    fn drop(&mut self) {
        let Some(arrivals) = self.punch.0.observers.unregister(&self.cookie) else {
            return;
        };
        let received = self.advertised.as_ref().map(|_| arrivals.total);
        if let Some((round, slot)) = self.report.take() {
            let sent = *self.sends.lock().unwrap();
            slot.save(airhand_proto::session::PunchRoundReport {
                round,
                received,
                submitted: sent.map(|(n, _)| n),
                local_errors: sent.map(|(_, n)| n),
            });
        }
        self.trace.emit(|| Event::InboundPunch {
            received,
            sources: arrivals
                .sources
                .into_iter()
                .map(|(addr, packets)| PunchSource {
                    source: addr.into(),
                    packets,
                    advertised: self
                        .advertised
                        .as_ref()
                        .is_some_and(|offered| offered.contains(&addr)),
                })
                .collect(),
        });
    }
}

/// 包了一层的 socket：除了打洞，什么都原样交给 quinn 自己的实现
#[derive(Debug)]
struct PunchSocket {
    inner: Arc<dyn AsyncUdpSocket>,
    // A second handle to the same bound socket; never receives or registers
    // with the runtime. Quinn's send path deliberately masks many OS errors.
    marker_sender: std::net::UdpSocket,
    observers: Observers,
    /// Test-only destination allowlist. A disallowed transmission is silently dropped.
    #[cfg(feature = "test-hooks")]
    only_to: std::sync::Mutex<Option<Vec<SocketAddr>>>,
    /// Test-only address-and-port filtering: accept packets only from contacted peers.
    #[cfg(feature = "test-hooks")]
    contacted: std::sync::Mutex<Option<std::collections::HashSet<SocketAddr>>>,
    /// Test-only `nf_conntrack` early-inbound port collision simulator: if a peer sends
    /// to this socket before this socket has sent to that peer, the 4-tuple is poisoned.
    #[cfg(feature = "test-hooks")]
    early_poison: std::sync::Mutex<
        Option<(
            std::collections::HashSet<SocketAddr>,
            std::collections::HashSet<SocketAddr>,
        )>,
    >,
}

impl PunchSocket {
    #[inline]
    fn filtered_send(&self, _to: SocketAddr, send: impl FnOnce() -> io::Result<()>) -> io::Result<()> {
        #[cfg(feature = "test-hooks")]
        if self
            .only_to
            .lock()
            .unwrap()
            .as_ref()
            .is_some_and(|allowed| !allowed.contains(&super::canonical(_to)))
        {
            return Ok(());
        }
        #[cfg(feature = "test-hooks")]
        if let Some((outbound, poisoned)) = self.early_poison.lock().unwrap().as_mut() {
            let dst = super::canonical(_to);
            if poisoned.contains(&dst) {
                return Ok(());
            }
            outbound.insert(dst);
        }
        let result = send();
        #[cfg(feature = "test-hooks")]
        if result.is_ok()
            && let Some(contacted) = self.contacted.lock().unwrap().as_mut()
        {
            contacted.insert(super::canonical(_to));
        }
        result
    }
}

impl AsyncUdpSocket for PunchSocket {
    fn create_io_poller(self: Arc<Self>) -> Pin<Box<dyn UdpPoller>> {
        self.inner.clone().create_io_poller()
    }

    fn try_send(&self, transmit: &Transmit) -> io::Result<()> {
        self.filtered_send(transmit.destination, || self.inner.try_send(transmit))
    }

    fn poll_recv(
        &self,
        cx: &mut Context,
        bufs: &mut [IoSliceMut<'_>],
        meta: &mut [RecvMeta],
    ) -> Poll<io::Result<usize>> {
        let result = self.inner.poll_recv(cx, bufs, meta);
        #[cfg(feature = "test-hooks")]
        if let Poll::Ready(Ok(count)) = &result
            && let Some((outbound, poisoned)) = self.early_poison.lock().unwrap().as_mut()
        {
            for packet in &mut meta[..*count] {
                let src = super::canonical(packet.addr);
                if !outbound.contains(&src) {
                    poisoned.insert(src);
                    packet.len = 0;
                } else if poisoned.contains(&src) {
                    packet.len = 0;
                }
            }
        }
        #[cfg(feature = "test-hooks")]
        if let Poll::Ready(Ok(count)) = &result
            && let Some(contacted) = self.contacted.lock().unwrap().as_ref()
        {
            for packet in &mut meta[..*count] {
                if !contacted.contains(&super::canonical(packet.addr)) {
                    packet.len = 0;
                }
            }
        }
        if let Poll::Ready(Ok(count)) = &result {
            for (packet, buf) in meta[..*count].iter_mut().zip(bufs.iter_mut()) {
                self.observers.filter(buf, packet);
            }
        }
        result
    }

    fn local_addr(&self) -> io::Result<SocketAddr> {
        self.inner.local_addr()
    }

    fn max_transmit_segments(&self) -> usize {
        self.inner.max_transmit_segments()
    }

    fn max_receive_segments(&self) -> usize {
        self.inner.max_receive_segments()
    }

    fn may_fragment(&self) -> bool {
        self.inner.may_fragment()
    }
}

/// 从连中转的那个 socket 发打洞包
#[derive(Clone, Debug)]
pub struct Punch(Arc<PunchSocket>);

impl Punch {
    pub(super) fn observe(&self, trace: Trace) -> PunchObservation {
        let (cookie, rx) = self.0.observers.register();
        PunchObservation {
            punch: self.clone(),
            cookie,
            sources: Some(rx),
            advertised: None,
            trace,
            report: None,
            sends: Mutex::default(),
            primed: false,
        }
    }

    /// Open the return path from each candidate, regardless of who dials QUIC.
    /// The caller races this with both handshakes; finishing the burst is not a failure.
    #[cfg(test)]
    pub(super) async fn burst(&self, addrs: &[SocketAddr], trace: Trace, cookie: Option<[u8; 16]>) {
        self.burst_counted(addrs, trace, cookie, None, false).await
    }

    fn prime_counted(
        &self,
        addrs: &[SocketAddr],
        trace: Trace,
        cookie: Option<[u8; 16]>,
        counts: Option<&Mutex<Option<(u32, u32)>>>,
    ) {
        let tagged = cookie.map(tagged_packet);
        let data = tagged.as_ref().map_or(PUNCH.as_slice(), |p| p.as_slice());
        let (mut submitted, mut local_errors) = (0, 0);
        for &addr in addrs {
            if self.send(addr, data).is_ok() {
                submitted += 1;
            } else {
                local_errors += 1;
            }
        }
        if let Some(counts) = counts {
            *counts.lock().unwrap() = Some((submitted, local_errors));
        }
        trace.emit(|| super::diagnostics::Event::Punch {
            sweeps: 1,
            submitted,
            local_errors,
        });
    }

    async fn burst_counted(
        &self,
        addrs: &[SocketAddr],
        trace: Trace,
        cookie: Option<[u8; 16]>,
        counts: Option<&Mutex<Option<(u32, u32)>>>,
        primed: bool,
    ) {
        let tagged = cookie.map(tagged_packet);
        let data = tagged.as_ref().map_or(PUNCH.as_slice(), |p| p.as_slice());
        let (mut submitted, mut local_errors) = counts
            .and_then(|c| *c.lock().unwrap())
            .filter(|_| primed)
            .unwrap_or((0, 0));
        if primed {
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
        let first = if primed { 2 } else { 1 };
        for sweeps in first..=30 {
            for &addr in addrs {
                if self.send(addr, data).is_ok() {
                    submitted += 1;
                } else {
                    local_errors += 1;
                }
            }
            if let Some(counts) = counts {
                *counts.lock().unwrap() = Some((submitted, local_errors));
            }
            if sweeps == 1 || sweeps == 30 {
                trace.emit(|| super::diagnostics::Event::Punch {
                    sweeps,
                    submitted,
                    local_errors,
                });
            }
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
        std::future::pending::<()>().await;
    }

    /// 往 `to` 发一个打洞包（打开本端 NAT 上通往它的映射）。发不出去就算了：过一会儿还会再发
    fn send(&self, to: SocketAddr, data: &[u8]) -> io::Result<()> {
        // 双栈的 socket 只认 IPv6 的地址（IPv4 写成映射地址），quinn 自己发的包也是这样
        let to = match (to, self.0.local_addr()) {
            (SocketAddr::V4(v4), Ok(SocketAddr::V6(_))) => {
                SocketAddr::new(v4.ip().to_ipv6_mapped().into(), v4.port())
            }
            _ => to,
        };
        self.0.filtered_send(to, || {
            let n = self.0.marker_sender.send_to(data, to)?;
            if n != data.len() {
                return Err(io::Error::new(io::ErrorKind::WriteZero, "partial UDP marker send"));
            }
            Ok(())
        })
    }

    /// 测试用：这个 socket 只往 `addr` 发包（`None`：恢复正常），发给别处的悄悄丢掉。
    /// 让被控端只能和中转说话，就模拟出直连突然断了
    #[cfg(feature = "test-hooks")]
    pub fn only_to(&self, addr: Option<SocketAddr>) {
        *self.0.only_to.lock().unwrap() = addr.map(|addr| vec![super::canonical(addr)]);
    }

    /// Keep relay signaling alive but permit direct traffic to only one peer port.
    #[cfg(feature = "test-hooks")]
    pub fn only_to_relay_and_peer(&self, relay: SocketAddr, peer: SocketAddr) {
        *self.0.only_to.lock().unwrap() =
            Some(vec![super::canonical(relay), super::canonical(peer)]);
    }

    #[cfg(feature = "test-hooks")]
    pub fn restrict_inbound(&self, relay: SocketAddr) {
        *self.0.contacted.lock().unwrap() = Some([super::canonical(relay)].into());
    }

    #[cfg(feature = "test-hooks")]
    pub fn poison_on_early_inbound(&self, relay: SocketAddr) {
        *self.0.early_poison.lock().unwrap() =
            Some(([super::canonical(relay)].into(), Default::default()));
    }
}

/// [`bind`] 的结果：交给 quinn 的 socket、打洞用的句柄、quinn 的运行时
pub(crate) type Bound = (Arc<dyn AsyncUdpSocket>, Punch, Arc<dyn Runtime>);

/// 绑定一个给 quinn 用、也能打洞的 UDP socket：双栈的；开不了双栈时按 `peer`（要连的服务器）的地址族开
pub(crate) fn bind(peer: SocketAddr) -> io::Result<Bound> {
    let runtime =
        quinn::default_runtime().ok_or_else(|| io::Error::other("no async runtime found"))?;
    let socket = crate::udp::bind((Ipv6Addr::UNSPECIFIED, 0).into(), true).or_else(|_| {
        let any: SocketAddr = if peer.is_ipv6() {
            (Ipv6Addr::UNSPECIFIED, 0).into()
        } else {
            (Ipv4Addr::UNSPECIFIED, 0).into()
        };
        crate::udp::bind(any, false)
    })?;
    let marker_sender = socket.try_clone()?;
    marker_sender.set_nonblocking(true)?;
    let socket = Arc::new(PunchSocket {
        inner: runtime.wrap_udp_socket(socket)?,
        marker_sender,
        observers: Observers::default(),
        #[cfg(feature = "test-hooks")]
        only_to: Default::default(),
        #[cfg(feature = "test-hooks")]
        contacted: Default::default(),
        #[cfg(feature = "test-hooks")]
        early_poison: Default::default(),
    });
    Ok((socket.clone(), Punch(socket), runtime))
}

#[cfg(test)]
mod marker_tests {
    use super::*;

    #[tokio::test]
    async fn marker_send_uses_bound_quic_port_and_returns_actual_os_errors() {
        let receiver = tokio::net::UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).await.unwrap();
        let target = receiver.local_addr().unwrap();
        let (quic_socket, punch, _runtime) = bind(target).unwrap();
        let local_port = quic_socket.local_addr().unwrap().port();
        punch.send(target, &PUNCH).unwrap();
        let mut bytes = [0u8; 64];
        let (length, from) = tokio::time::timeout(Duration::from_secs(2), receiver.recv_from(&mut bytes))
            .await.unwrap().unwrap();
        assert_eq!(from.port(), local_port);
        assert_eq!(&bytes[..length], &PUNCH);

        // One datagram larger than the UDP length field must be rejected by
        // the OS. Quinn's ordinary send path would mask that as success.
        let err = punch.send(target, &vec![0u8; 65_536]).unwrap_err();
        assert!(err.raw_os_error().is_some(), "expected a socket error, got {err}");
        assert_ne!(err.kind(), io::ErrorKind::WouldBlock);
    }

    #[test]
    fn markers_are_scoped_bounded_and_never_replace_quic_data() {
        let observers = Observers::default();
        let (cookie, mut sources) = observers.register();
        let (other, mut unrelated) = observers.register();
        assert_ne!(cookie, other);
        let marker = tagged_packet(cookie);
        let from: SocketAddr = "127.0.0.1:9000".parse().unwrap();
        let mut meta = RecvMeta {
            addr: from,
            stride: TAGGED_LEN,
            ..Default::default()
        };
        // One GRO batch: marker, QUIC segment, marker, short QUIC tail.
        let quic = [0x42; TAGGED_LEN];
        let mut mixed = [marker.as_slice(), &quic, &marker, &[0x43; 7]].concat();
        meta.len = mixed.len();
        observers.filter(&mut mixed, &mut meta);
        assert_eq!(&mixed[..meta.len], [&quic[..], &[0x43; 7]].concat());
        assert_eq!(sources.try_recv().unwrap(), from);
        assert!(sources.try_recv().is_err()); // Duplicate datagrams count, but do not redial.
        assert!(unrelated.try_recv().is_err());

        let mut bad = marker;
        bad[0] = 0x42;
        observers.received(&bad, from);
        observers.received(&marker[1..], from);
        observers.received(&PUNCH, from);
        observers.received(&tagged_packet([0; 16]), from);
        let table = observers.table.lock().unwrap();
        assert_eq!(table[&cookie].total, 2);
        assert_eq!(table[&other].total, 0);
        drop(table);
        observers.unregister(&cookie);
        observers.received(&marker, from);
        assert!(sources.try_recv().is_err());

        // The final GRO segment can be a marker shorter than stride.
        let large = [0x44; 120];
        let mut tail = [&large[..], &tagged_packet(other)].concat();
        meta.len = tail.len();
        meta.stride = large.len();
        observers.filter(&mut tail, &mut meta);
        assert_eq!(&tail[..meta.len], &large);
        assert_eq!(unrelated.try_recv().unwrap(), from);
        for i in 1..=MAX_SOURCES + 4 {
            observers.received(
                &tagged_packet(other),
                SocketAddr::new(from.ip(), from.port() + i as u16),
            );
        }
        let table = observers.table.lock().unwrap();
        assert_eq!(table[&other].sources.len(), MAX_SOURCES);
        assert_eq!(table[&other].total as usize, MAX_SOURCES + 5);
    }

    #[test]
    fn source_quota_keeps_room_for_remapped_ports_after_advertised_sources() {
        let observers = Observers::default();
        let (cookie, mut sources) = observers.register();
        let marker = tagged_packet(cookie);
        let ip = Ipv4Addr::LOCALHOST;

        // The peer may first appear at every advertised port, followed by a
        // source port remapped by its NAT. Do not let the advertised set consume
        // the entire observation budget before the remapped source arrives.
        for port in 10_000..10_000 + airhand_proto::session::MAX_DIRECT_ADDRS as u16 {
            observers.received(&marker, SocketAddr::from((ip, port)));
        }
        let remapped = SocketAddr::from((ip, 20_000));
        observers.received(&marker, remapped);

        let mut observed: Vec<_> = std::iter::from_fn(|| sources.try_recv().ok()).collect();
        assert_eq!(observed.len(), airhand_proto::session::MAX_DIRECT_ADDRS + 1);
        assert_eq!(observed.pop(), Some(remapped));
        assert_eq!(
            observers.table.lock().unwrap()[&cookie].sources.len(),
            airhand_proto::session::MAX_DIRECT_ADDRS + 1,
        );
    }

    #[tokio::test]
    async fn loopback_correlates_both_directions_and_discards_legacy() {
        let addr = "127.0.0.1:0".parse().unwrap();
        let (sa, a, ra) = bind(addr).unwrap();
        let (sb, b, rb) = bind(addr).unwrap();
        let _ea =
            quinn::Endpoint::new_with_abstract_socket(Default::default(), None, sa, ra).unwrap();
        let _eb =
            quinn::Endpoint::new_with_abstract_socket(Default::default(), None, sb, rb).unwrap();
        let a_addr = SocketAddr::new(Ipv4Addr::LOCALHOST.into(), a.0.local_addr().unwrap().port());
        let b_addr = SocketAddr::new(Ipv4Addr::LOCALHOST.into(), b.0.local_addr().unwrap().port());
        let mut at_a = a.observe(Trace::new("controller", 12, 1));
        let mut at_b = b.observe(Trace::new("host", 12, 1));
        at_a.negotiated(&[b_addr]);
        at_b.negotiated(&[a_addr]);
        async fn send_ready(punch: &Punch, to: SocketAddr, bytes: &[u8]) {
            tokio::time::timeout(Duration::from_secs(2), async {
                loop {
                    match punch.send(to, bytes) {
                        Ok(()) => break,
                        Err(e) if e.kind() == io::ErrorKind::WouldBlock => {
                            tokio::time::sleep(Duration::from_millis(5)).await;
                        }
                        Err(e) => panic!("send failed: {e}"),
                    }
                }
            })
            .await
            .unwrap();
        }
        send_ready(&a, b_addr, &PUNCH).await;
        send_ready(&a, b_addr, &tagged_packet(at_a.cookie())).await; // Wrong direction.
        send_ready(&a, b_addr, &tagged_packet(at_b.cookie())).await;
        send_ready(&b, a_addr, &tagged_packet(at_a.cookie())).await;
        let mut seen_a = at_a.take_sources();
        let mut seen_b = at_b.take_sources();
        assert_eq!(
            tokio::time::timeout(Duration::from_secs(2), seen_a.recv())
                .await
                .unwrap(),
            Some(b_addr)
        );
        assert_eq!(
            tokio::time::timeout(Duration::from_secs(2), seen_b.recv())
                .await
                .unwrap(),
            Some(a_addr)
        );
        assert_eq!(b.0.observers.table.lock().unwrap()[&at_b.cookie()].total, 1);
        drop((at_a, at_b));
        assert!(a.0.observers.table.lock().unwrap().is_empty());
        assert!(b.0.observers.table.lock().unwrap().is_empty());
    }
}
