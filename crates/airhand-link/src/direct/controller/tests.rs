use super::*;
use crate::{direct, lanes::Inbox, tasks::OwnedTask, tests::quic_pair};
use airhand_proto::SessionHeader;
use tokio::time::timeout;

const SESSION_ID: u64 = 42;
// Shorter than open_lane's 5 s header timeout. The peer never grants more
// credit in the cancellation tests, so timing out the write cannot pass them.
const WAIT: Duration = Duration::from_secs(2);

struct BlockedLane {
    host: Endpoint,
    conn: Connection,
    stream: quinn::RecvStream,
    offer: DirectOffer,
    offers: mpsc::Sender<DirectOffer>,
    answers: mpsc::UnboundedReceiver<DirectOffer>,
    force_relay: watch::Sender<bool>,
    paths: Paths,
    _relay_peer: Connection,
    task: OwnedTask<()>,
}

async fn blocked_lane() -> BlockedLane {
    let local: SocketAddr = "127.0.0.1:0".parse().unwrap();
    let cert = Cert::generate().unwrap();
    let mut config = direct::tls::server_config(&cert).unwrap();
    let mut transport = direct::tls::transport();
    transport.stream_receive_window(1u32.into());
    config.transport_config(Arc::new(transport));
    let host = Endpoint::server(config, local).unwrap();
    let offer = DirectOffer {
        round: 3,
        addrs: vec![host.local_addr().unwrap()],
        cert: cert.fingerprint,
        reverse_cert: None,
        force_relay: false,
        punch_cookie: None,
        punch_reports: None,
        host_first: false,
        host_ready: false,
    };
    let (socket, punch, runtime) = direct::bind(local).unwrap();
    let endpoint =
        Endpoint::new_with_abstract_socket(Default::default(), None, socket, runtime).unwrap();
    let (relay, relay_peer) = quic_pair().await;
    let paths = Paths::new(relay);
    let (offers, rx) = mpsc::channel(8);
    let (tx, mut answers) = mpsc::unbounded_channel();
    let (force_relay, policy) = watch::channel(false);
    let task = OwnedTask(tokio::spawn(run(Session {
        cfg: None,
        role_endpoint: None,
        observed: endpoint.local_addr().unwrap(),
        endpoint,
        punch,
        session_id: SESSION_ID,
        paths: paths.clone(),
        feed: Inbox::new().feed,
        offers: rx,
        force_relay: policy,
        reverse: None,
        #[cfg(feature = "test-hooks")]
        disable_outbound: false,
        answer: Box::new(move |answer| tx.send(answer).unwrap()),
    })));
    offers.send(offer.clone()).await.unwrap();
    let (conn, stream) = timeout(Duration::from_secs(5), async {
        assert_eq!(answers.recv().await.unwrap().round, offer.round);
        let conn = host.accept().await.unwrap().await.unwrap();
        // Receiving the stream proves the controller has selected this connection
        // and started writing. Leave the first byte unread to stall the header.
        let stream = conn.accept_uni().await.unwrap();
        (conn, stream)
    })
    .await
    .unwrap();
    assert!(paths.direct().is_none());
    BlockedLane {
        host,
        conn,
        stream,
        offer,
        offers,
        answers,
        force_relay,
        paths,
        _relay_peer: relay_peer,
        task,
    }
}

#[tokio::test]
async fn newer_offer_interrupts_a_partial_header_and_starts_the_next_round() {
    let mut s = blocked_lane().await;
    s.offer.round += 1;
    s.offers.send(s.offer.clone()).await.unwrap();
    timeout(WAIT, async {
        assert_eq!(s.answers.recv().await.unwrap().round, s.offer.round);
        s.conn.closed().await;
        let next = s.host.accept().await.unwrap().await.unwrap();
        let mut stream = next.accept_uni().await.unwrap();
        let mut header = [0; SessionHeader::LEN];
        stream.read_exact(&mut header).await.unwrap();
        assert_eq!(
            header,
            SessionHeader::new(SESSION_ID, SessionLane::Control).encode()
        );
        assert!(s.paths.direct().is_some());
        assert!(s.paths.relay().close_reason().is_none());
    })
    .await
    .expect("the previous round blocked the next control lane");
}

#[tokio::test]
async fn force_relay_interrupts_a_partial_header_and_updates_the_host() {
    let mut s = blocked_lane().await;
    s.force_relay.send(true).unwrap();
    timeout(WAIT, async {
        let answer = s.answers.recv().await.unwrap();
        assert!(answer.force_relay);
        assert_eq!(answer.round, s.offer.round);
        s.conn.closed().await;
        assert!(s.paths.direct().is_none());
        assert!(s.paths.relay().close_reason().is_none());
    })
    .await
    .expect("relay policy was delayed by the control lane");
}

#[tokio::test]
async fn ending_the_session_interrupts_a_partial_header() {
    let mut s = blocked_lane().await;
    drop(s.offers);
    timeout(WAIT, async {
        (&mut s.task.0).await.unwrap();
        s.conn.closed().await;
        assert!(s.paths.direct().is_none());
    })
    .await
    .expect("session end was delayed by the control lane");
}

#[tokio::test]
async fn stale_and_ready_signals_leave_the_original_control_lane_intact() {
    let mut s = blocked_lane().await;
    for (round, host_ready) in [(2, false), (3, false), (3, true), (4, true)] {
        s.offers
            .send(DirectOffer {
                round,
                host_ready,
                ..s.offer.clone()
            })
            .await
            .unwrap();
    }
    timeout(WAIT, async {
        let mut header = [0; SessionHeader::LEN];
        s.stream.read_exact(&mut header).await.unwrap();
        assert_eq!(
            header,
            SessionHeader::new(SESSION_ID, SessionLane::Control).encode()
        );
        assert!(s.paths.direct().is_some());
        assert!(s.answers.try_recv().is_err());
    })
    .await
    .unwrap();
}
