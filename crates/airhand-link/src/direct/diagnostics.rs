//! Session-scoped transport diagnostics. No addresses, certificates or message bodies.
use std::{net::SocketAddr, sync::OnceLock};
use serde::Serialize;
use airhand_proto::session::{PunchReports, PunchRoundReport};
use std::sync::{Arc, Mutex};

#[derive(Clone, Copy, Serialize)]
pub struct Candidate {
    kind: &'static str,
    port: u16,
}

impl From<SocketAddr> for Candidate {
    fn from(addr: SocketAddr) -> Self {
        use std::net::IpAddr::*;
        let kind = match addr.ip().to_canonical() {
            ip if ip.is_loopback() => "loopback",
            V4(ip) if ip.is_private() => "v4-private",
            V4(ip) if ip.is_link_local() => "v4-link-local",
            V4(ip) if ip.octets()[0] == 100 && (64..128).contains(&ip.octets()[1]) => "v4-shared",
            V4(_) => "v4-other",
            V6(ip) if ip.is_unique_local() => "v6-private",
            V6(_) => "v6-other",
        };
        Self { kind, port: addr.port() }
    }
}

#[derive(Serialize)]
pub struct PunchSource {
    pub source: Candidate,
    pub advertised: bool,
    pub packets: u32,
}

#[derive(Serialize)]
#[serde(tag = "phase", rename_all = "kebab-case")]
pub enum Event {
    Waiting,
    Offer { candidates: Vec<Candidate> },
    Answer { local: Vec<Candidate>, usable_remote: Vec<Candidate>, reverse: bool, forced: bool },
    Dial { index: usize, candidate: Candidate, outcome: &'static str },
    Punch { sweeps: u32, submitted: u32, local_errors: u32 },
    /// None means the peer did not negotiate tagged probes. Some(0) is
    /// a measured lack of arrivals during this round.
    InboundPunch { received: Option<u32>, sources: Vec<PunchSource> },
    /// These counts were reported by the peer via authenticated session signaling.
    /// A missing report is not evidence of zero packets.
    PeerPunch { reported: bool, received: Option<u32>, submitted: Option<u32>, local_errors: Option<u32> },
    Stage { outcome: &'static str },
    Retry { seconds: u64 },
    Path { direct: bool, reason: &'static str },
    Probes { relay_echoes: u32, direct_echoes: u32, direct: bool },
}

#[derive(Serialize)]
pub struct Record {
    pub role: &'static str,
    // The same broker session ID at both ends; it is not a device control code.
    pub session: String,
    pub round: u32,
    #[serde(flatten)]
    pub event: Event,
}

type Sink = Box<dyn Fn(Record) + Send + Sync>;
static SINK: OnceLock<Sink> = OnceLock::new();

#[derive(Default)]
pub(super) struct RoundReports {
    round: Option<u32>,
    requested: Option<u32>,
    outgoing: ReportSlot,
}

#[derive(Default, Clone)]
pub(super) struct ReportSlot(Arc<Mutex<Option<PunchRoundReport>>>);

impl ReportSlot {
    pub(super) fn save(&self, report: PunchRoundReport) {
        *self.0.lock().unwrap() = Some(report);
    }
}

impl RoundReports {
    /// Each session owns a separate book. Never replay a skipped, duplicated,
    /// or wrapped round's counters, even during policy changes or reconnection.
    pub(super) fn begin(&mut self, round: u32, active: bool) -> (Option<PunchReports>, Option<u32>) {
        self.begin_requested(round, active && SINK.get().is_some())
    }

    fn begin_requested(&mut self, round: u32, request: bool) -> (Option<PunchReports>, Option<u32>) {
        let prior = round.checked_sub(1).filter(|r| *r != 0);
        let expected = self.requested.take().filter(|r| Some(*r) == prior && self.round == prior);
        let previous = self.outgoing.0.lock().unwrap().take().filter(|r| Some(r.round) == prior && self.round == prior);
        self.round = Some(round);
        self.requested = request.then_some(round);
        ((request || previous.is_some()).then_some(PunchReports { request, previous }), expected)
    }

    pub(super) fn slot_for(&self, peer: Option<PunchReports>) -> Option<ReportSlot> {
        peer.filter(|r| r.request && SINK.get().is_some()).map(|_| self.outgoing.clone())
    }
}

pub fn install(sink: impl Fn(Record) + Send + Sync + 'static) -> bool {
    SINK.set(Box::new(sink)).is_ok()
}

#[derive(Clone, Copy)]
pub(crate) struct Trace {
    role: &'static str,
    session: u64,
    round: u32,
}

impl Trace {
    pub(crate) fn new(role: &'static str, session: u64, round: u32) -> Self {
        Self { role, session, round }
    }
    pub(crate) fn emit(self, event: impl FnOnce() -> Event) {
        if let Some(sink) = SINK.get() {
            sink(Record { role: self.role, session: format!("{:016x}", self.session), round: self.round, event: event() });
        }
    }
    pub(crate) fn stage(self, outcome: &'static str) {
        self.emit(|| Event::Stage { outcome });
    }
    pub(super) fn peer_punch(self, expected: Option<u32>, response: Option<PunchReports>) {
        let Some(round) = expected else { return };
        let report = response.and_then(|r| r.previous).filter(|r| r.round == round
            && r.submitted.is_some() == r.local_errors.is_some());
        Self { round, ..self }.emit(|| Event::PeerPunch {
            reported: report.is_some(),
            received: report.and_then(|r| r.received),
            submitted: report.and_then(|r| r.submitted),
            local_errors: report.and_then(|r| r.local_errors),
        });
    }
    pub(crate) fn dial(self, index: usize, addr: SocketAddr, outcome: &'static str) {
        self.emit(|| Event::Dial { index, candidate: addr.into(), outcome });
    }
}

#[cfg(test)]
mod round_report_tests {
    use super::*;

    #[test]
    fn a_report_is_shared_only_for_the_next_round_of_this_session() {
        let mut session = RoundReports::default();
        let mut other = RoundReports::default();
        assert_eq!(session.begin_requested(1, true), (Some(PunchReports { request: true, previous: None }), None));
        let counters = PunchRoundReport { round: 1, received: Some(0), submitted: Some(60), local_errors: Some(0) };
        session.outgoing.save(counters);
        assert_eq!(other.begin_requested(2, false), (None, None));
        assert_eq!(session.begin_requested(2, false), (Some(PunchReports { request: false, previous: Some(counters) }), Some(1)));
        assert_eq!(session.begin_requested(2, false), (None, None));
        session.begin_requested(3, true);
        session.outgoing.save(PunchRoundReport { round: 3, ..counters });
        assert_eq!(session.begin_requested(5, false), (None, None));
        assert_eq!(session.begin_requested(1, false), (None, None));
    }
}
pub(crate) fn candidates(addrs: &[SocketAddr]) -> Vec<Candidate> {
    addrs.iter().copied().map(Into::into).collect()
}

pub(crate) fn failure(e: &quinn::ConnectionError) -> &'static str {
    use quinn::ConnectionError::*;
    match e {
        TimedOut => "handshake-timeout",
        Reset => "peer-reset",
        TransportError(_) => "transport-or-tls-error",
        ConnectionClosed(_) => "peer-transport-close",
        ApplicationClosed(_) => "peer-application-close",
        LocallyClosed => "local-close",
        VersionMismatch => "version-mismatch",
        CidsExhausted => "connection-ids-exhausted",
    }
}
