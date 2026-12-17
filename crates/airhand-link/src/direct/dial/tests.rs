use std::net::{Ipv4Addr, SocketAddr, UdpSocket};
use std::sync::Arc;
use std::time::Duration;

use quinn::{Endpoint, EndpointConfig, ServerConfig};
use tokio::sync::{Barrier, Notify, mpsc};

use crate::direct::diagnostics::Trace;
use crate::direct::tls::{self, Cert};
use crate::direct::{self, Punch};

fn loopback_endpoint(config: Option<ServerConfig>) -> (Endpoint, Punch, SocketAddr) {
    let (socket, punch, runtime) = direct::bind((Ipv4Addr::LOCALHOST, 0).into()).unwrap();
    let endpoint =
        Endpoint::new_with_abstract_socket(EndpointConfig::default(), config, socket, runtime)
            .unwrap();
    let local = SocketAddr::from((Ipv4Addr::LOCALHOST, endpoint.local_addr().unwrap().port()));
    (endpoint, punch, local)
}

#[tokio::test]
async fn tagged_punch_from_remapped_port_reaches_pinned_peer() {
    let client_cert = Cert::generate().unwrap();
    let server_cert = Cert::generate().unwrap();
    let config = tls::client_config(&client_cert, server_cert.fingerprint).unwrap();
    let (dialer, local_punch, local) = loopback_endpoint(None);
    let (peer, peer_punch, actual) = loopback_endpoint(Some(tls::server_config(&server_cert).unwrap()));

    // Keep the advertised address bound, with no QUIC listener: the advertised
    // handshake can never win. The source-port observation must supply the path.
    let stale = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
    let advertised = [stale.local_addr().unwrap()];
    assert_ne!(advertised[0], actual);
    let trace = Trace::new("controller", 19, 2);
    let mut observation = local_punch.observe(trace);
    observation.negotiated(&advertised);
    let mut sources = observation.take_sources();
    let cookie = observation.cookie();
    let local_candidate = [local];
    let message = b"authenticated remapped path";

    let client = async {
        let conn = super::race(&dialer, config, &advertised, &mut sources, trace,
            |_index, _addr, conn| async move { anyhow::Ok(conn) },
        ).await.expect("no direct path via the learned port");
        assert_eq!(direct::canonical(conn.remote_address()), actual);
        assert_eq!(tls::peer_fingerprint(&conn), Some(server_cert.fingerprint));
        let mut stream = conn.open_uni().await.unwrap();
        stream.write_all(message).await.unwrap();
        stream.finish().unwrap();
        conn
    };
    let server = async {
        let conn = peer.accept().await.unwrap().await.unwrap();
        assert_eq!(tls::peer_fingerprint(&conn), Some(client_cert.fingerprint));
        let received = conn.accept_uni().await.unwrap().read_to_end(128).await.unwrap();
        assert_eq!(received, message);
        conn
    };
    let exchange = async { tokio::join!(client, server) };
    tokio::time::timeout(Duration::from_secs(4), async {
        tokio::select! {
            conns = exchange => drop(conns),
            () = peer_punch.burst(&local_candidate, Trace::new("host", 19, 2), Some(cookie)) => {
                panic!("the punch task ended before a connection was established")
            }
        }
    }).await.expect("timed out waiting for the pinned payload");
}

#[tokio::test]
async fn a_winning_candidate_cancels_other_in_flight_candidate_finishers() {
    let client_cert = Cert::generate().unwrap();
    let server_cert = Cert::generate().unwrap();
    let config = tls::client_config(&client_cert, server_cert.fingerprint).unwrap();
    let (dialer, _local_punch, _) = loopback_endpoint(None);
    let (peer, _peer_punch, actual) =
        loopback_endpoint(Some(tls::server_config(&server_cert).unwrap()));

    let accepting = {
        let peer = peer.clone();
        tokio::spawn(async move {
            let mut accepted = Vec::new();
            for _ in 0..2 {
                let incoming = peer.accept().await.expect("peer endpoint closed");
                accepted.push(incoming.await.expect("candidate handshake failed"));
            }
            accepted
        })
    };

    // Both QUIC handshakes complete. Candidate zero then remains in its
    // candidate-specific finish step while candidate one wins. Dropping the
    // race must cancel the unfinished loser instead of leaving it detached.
    let finish_barrier = Arc::new(Barrier::new(2));
    let loser_cancelled = Arc::new(Notify::new());
    let finish = {
        let finish_barrier = finish_barrier.clone();
        let loser_cancelled = loser_cancelled.clone();
        move |index, _addr, conn| {
            let finish_barrier = finish_barrier.clone();
            let loser_cancelled = loser_cancelled.clone();
            async move {
                finish_barrier.wait().await;
                if index == 0 {
                    struct CancelNotice(Arc<Notify>);
                    impl Drop for CancelNotice {
                        fn drop(&mut self) {
                            self.0.notify_one();
                        }
                    }
                    let _notice = CancelNotice(loser_cancelled);
                    std::future::pending::<anyhow::Result<quinn::Connection>>().await
                } else {
                    Ok(conn)
                }
            }
        }
    };
    let (_source_tx, mut observed) = mpsc::channel(1);
    let winner = tokio::time::timeout(
        Duration::from_secs(5),
        super::race(
            &dialer,
            config,
            &[actual, actual],
            &mut observed,
            Trace::new("controller", 21, 1),
            finish,
        ),
    )
    .await
    .expect("candidate race timed out")
    .expect("candidate race failed");

    assert!(
        tokio::time::timeout(Duration::from_secs(2), loser_cancelled.notified())
            .await
            .is_ok()
    );
    assert_eq!(
        tls::peer_fingerprint(&winner),
        Some(server_cert.fingerprint)
    );
    winner.close(0u32.into(), b"test complete");
    drop(accepting.await.unwrap());
}
