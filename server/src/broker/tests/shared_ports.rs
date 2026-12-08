use super::*;
use airhand_proto::media::{self, VideoHeader};
use airhand_proto::session::Codec;

// A and B are separate application profiles. Each has both a host and a
// controller connection to the same relay.
#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn direct_path_preserves_independent_ports_for_simultaneous_opposite_sessions() {
    let (broker, cfg) = start().await;
    let mut a = cfg.clone();
    let mut b = cfg;
    a.shared_ports = Some(Default::default());
    b.shared_ports = Some(Default::default());

    let ((host_a, id_a), (host_b, id_b)) = tokio::join!(register(&a, None), register(&b, None));
    let port_a = host_a.endpoint.local_addr().unwrap().port();
    let port_b = host_b.endpoint.local_addr().unwrap().port();
    assert_ne!(port_a, port_b);

    let (ca, cb) = tokio::join!(
        connect_signal(&a, Role::Controller, None),
        connect_signal(&b, Role::Controller, None),
    );
    let (ca, cb) = (ca.unwrap(), cb.unwrap());
    for (ctrl, host) in [(&ca, &host_a), (&cb, &host_b)] {
        assert_ne!(
            ctrl.endpoint.local_addr().unwrap().port(),
            host.endpoint.local_addr().unwrap().port()
        );
        assert_ne!(ctrl.conn.stable_id(), host.conn.stable_id());
    }
    // Dropping controller signal connections must not kill the hosts' ports or listeners.
    ca.conn.close(0u32.into(), b"replace controller");
    cb.conn.close(0u32.into(), b"replace controller");
    drop((ca, cb));

    let controller = |cfg| {
        ControllerService::start(
            Arc::new(cfg),
            tokio::runtime::Handle::current(),
            Arc::new(|_| {}),
            Arc::new(|_| {}),
            Identity::generate(),
        )
    };
    let (service_a, service_b) = (controller(a), controller(b));
    let serve_a = tokio::spawn(serve_video(host_a, id_a.code, port_a, 0xaa));
    let serve_b = tokio::spawn(serve_video(host_b, id_b.code, port_b, 0xbb));

    let (a_controls_b, b_controls_a) = tokio::join!(
        connect_and_watch(&service_a, id_b.code, 0xbb, true),
        connect_and_watch(&service_b, id_a.code, 0xaa, false),
    );
    let (sid_ab, _updates_ab) = a_controls_b;
    let (sid_ba, mut updates_ba) = b_controls_a;
    assert_eq!(broker.stats().sessions, 2);
    service_a.disconnect(sid_ab);
    wait_until("only the opposite session remains", || {
        broker.stats().sessions == 1
    })
    .await;
    // Require a fresh report, not the last value from before disconnect().
    updates_ba.borrow_and_update();
    timeout(Duration::from_secs(5), updates_ba.changed())
        .await
        .unwrap()
        .unwrap();
    assert!(*updates_ba.borrow());
    service_b.disconnect(sid_ba);
    serve_a.abort();
    serve_b.abort();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn direct_path_cold_start_uses_the_other_pair_when_primary_is_unreachable() {
    assert_only_pair_reaches_direct(SocketPair::BothAlternate).await;
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn direct_path_reaches_host_alternate_from_controller_primary() {
    assert_only_pair_reaches_direct(SocketPair::HostAlternateOnly).await;
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn direct_path_reaches_host_primary_from_controller_alternate() {
    assert_only_pair_reaches_direct(SocketPair::ControllerAlternateOnly).await;
}

enum SocketPair {
    BothAlternate,
    HostAlternateOnly,
    ControllerAlternateOnly,
}

async fn assert_only_pair_reaches_direct(pair: SocketPair) {
    let (broker, cfg) = start().await;
    let relay: SocketAddr = cfg.server.parse().unwrap();
    let mut a = cfg.clone();
    let mut b = cfg;
    a.shared_ports = Some(Default::default());
    b.shared_ports = Some(Default::default());

    // A controls B. Both spare roles signal, but never open a desktop session.
    // Silence one B socket entirely (except relay); restrict the other B
    // socket or A's spare so exactly the requested pair can complete TLS.
    let ((a_host, _), (b_host, id_b)) = tokio::join!(register(&a, None), register(&b, None));
    let b_controller = connect_signal(&b, Role::Controller, None).await.unwrap();
    let loopback =
        |signal: &Signal| SocketAddr::new(relay.ip(), signal.endpoint.local_addr().unwrap().port());
    let (allowed_b, blocked_b) = match pair {
        SocketPair::BothAlternate | SocketPair::HostAlternateOnly => (&b_controller, &b_host),
        SocketPair::ControllerAlternateOnly => (&b_host, &b_controller),
    };
    blocked_b.punch.only_to(Some(relay));
    match pair {
        SocketPair::BothAlternate | SocketPair::ControllerAlternateOnly => {
            a_host.punch.only_to_relay_and_peer(relay, loopback(allowed_b));
            allowed_b.punch.only_to_relay_and_peer(relay, loopback(&a_host));
        }
        SocketPair::HostAlternateOnly => a_host.punch.only_to(Some(relay)),
    }
    assert_eq!(
        broker.stats().sessions,
        0,
        "cold start cannot depend on a preexisting session"
    );

    let service_a = ControllerService::start(
        Arc::new(a),
        tokio::runtime::Handle::current(),
        Arc::new(|_| {}),
        Arc::new(|_| {}),
        Identity::generate(),
    );
    let port_b = b_host.endpoint.local_addr().unwrap().port();
    let serve_b = tokio::spawn(serve_video(b_host, id_b.code, port_b, 0xbb));
    let (sid, _updates) = connect_and_watch(&service_a, id_b.code, 0xbb, false).await;
    assert_eq!(
        broker.stats().sessions,
        1,
        "fallback cannot start an opposite control session"
    );
    service_a.disconnect(sid);
    serve_b.abort();
}

struct VideoObserver {
    marker: u8,
    path: watch::Sender<bool>,
}

impl SessionUi for VideoObserver {
    fn packet(&self, packet: Vec<u8>) -> Result<(), UiClosed> {
        if VideoHeader::decode(&packet).is_some() {
            assert_eq!(packet.last(), Some(&self.marker), "frames crossed sessions");
        }
        Ok(())
    }
    fn event(&self, e: SessionEvent) -> Result<(), UiClosed> {
        if let SessionEvent::Stats { frames, direct, .. } = e
            && frames > 0
        {
            self.path.send_replace(direct);
        }
        Ok(())
    }
}

async fn connect_and_watch(
    svc: &ControllerService,
    code: u32,
    marker: u8,
    reverse_only: bool,
) -> (u32, watch::Receiver<bool>) {
    let (path, mut rx) = watch::channel(false);
    let ui = Arc::new(VideoObserver { marker, path });
    let code = code.to_string();
    let info = timeout(Duration::from_secs(8), async {
        loop {
            let opts = ConnectOptions {
                disable_direct_outbound: reverse_only,
                ..Default::default()
            };
            match svc
                .connect(&code, opts, ui.clone(), Frontend::Browser)
                .await
            {
                Err(Problem::NotConnected) => tokio::time::sleep(Duration::from_millis(20)).await,
                result => break result.unwrap(),
            }
        }
    })
    .await
    .unwrap();
    timeout(Duration::from_secs(40), rx.wait_for(|d| *d))
        .await
        .expect("video never switched to direct")
        .unwrap();
    (info.sid, rx)
}

async fn serve_video(mut signal: Signal, code: u32, port: u16, marker: u8) {
    let (router, _router_task) = Router::start(&signal.conn);
    let msg = next(&mut signal).await;
    let ServerMsg::Incoming { observed, .. } = msg else {
        panic!("expected incoming session");
    };
    assert_eq!(observed.port(), port);
    let (mut inc, _kick) = incoming(&signal, &router, code, msg);
    inc.direct = Some(
        signal
            .host_link(observed)
            .expect("registered host has direct endpoints"),
    );
    let (mut io, _) = HostStreams::open(&inc, 4, 16, &KnownGate(Identity::generate()))
        .await
        .unwrap();
    io.started().notify_one();
    let mut seq = 0;
    let mut tick = tokio::time::interval(Duration::from_millis(40));
    loop {
        tokio::select! {
            req = io.incoming.recv() => if req.is_none() { break; },
            _ = tick.tick() => {
                seq += 1;
                let header = VideoHeader { seq, stream: 0, key: true, codec: Codec::H264, width: 8,
                    height: 8, capture_us: 0, reference: None }.encode();
                if io.video[0].send(media::frame(&header, &[&[marker; 128]]).into()).await.is_err() { break; }
            }
        }
    }
}

struct NullHostEvents(tokio::sync::watch::Sender<Option<u32>>);

impl airhand_link::host::HostEvents for NullHostEvents {
    fn server(&self, _state: airhand_link::ServerState) {}
    async fn registered(&self, code: airhand_proto::signal::Reclaim, _changed: bool) {
        let _ = self.0.send(Some(code.code));
    }
    async fn released(&self) {}
    fn ended(&self, _session_id: u64) {}
    fn offline(&self) {}
}

async fn spawn_streaming_host(
    cfg: Arc<LinkConfig>,
    marker: u8,
) -> (u32, tokio::task::JoinHandle<()>) {
    let (code_tx, mut code_rx) = watch::channel(None);
    let (_cmd_tx, cmd_rx) = tokio::sync::mpsc::unbounded_channel();
    let task = tokio::spawn(airhand_link::host::run(
        cfg,
        false,
        None,
        Arc::new(NullHostEvents(code_tx)),
        move |inc| async move {
            let Ok((mut io, _)) =
                HostStreams::open(&inc, 4, 16, &KnownGate(Identity::generate())).await
            else {
                return;
            };
            io.started().notify_one();
            let mut seq = 0;
            let mut tick = tokio::time::interval(Duration::from_millis(40));
            loop {
                tokio::select! {
                    req = io.incoming.recv() => if req.is_none() { break; },
                    _ = tick.tick() => {
                        seq += 1;
                        let header = VideoHeader {
                            seq,
                            stream: 0,
                            key: true,
                            codec: Codec::H264,
                            width: 8,
                            height: 8,
                            capture_us: 0,
                            reference: None,
                        }
                        .encode();
                        if io.video[0]
                            .send(media::frame(&header, &[&[marker; 128]]).into())
                            .await
                            .is_err()
                        {
                            break;
                        }
                    }
                }
            }
        },
        cmd_rx,
    ));
    let code = timeout(Duration::from_secs(8), code_rx.wait_for(|c| c.is_some()))
        .await
        .unwrap()
        .unwrap()
        .unwrap();
    (code, task)
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn asymmetric_early_inbound_collision_reaches_direct_in_both_directions_and_learns_order() {
    run_asymmetric_collision_case("shared-a", "shared-b", true).await;
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn unattended_service_mode_without_shared_ports_reaches_direct_via_ephemeral_host_first() {
    run_asymmetric_collision_case("svc-a", "svc-b", false).await;
}

async fn run_asymmetric_collision_case(tag_a: &str, tag_b: &str, with_shared_ports: bool) {
    struct HookGuard<'a>(&'a str, &'a str);
    impl Drop for HookGuard<'_> {
        fn drop(&mut self) {
            airhand_link::net::set_test_socket_hook(self.0, None);
            airhand_link::net::set_test_socket_hook(self.1, None);
        }
    }
    let _guard = HookGuard(tag_a, tag_b);
    airhand_link::net::set_test_socket_hook(
        tag_a,
        Some(Arc::new(|punch, relay| punch.poison_on_early_inbound(relay))),
    );
    airhand_link::net::set_test_socket_hook(
        tag_b,
        Some(Arc::new(|punch, relay| punch.restrict_inbound(relay))),
    );

    let (_broker, cfg) = start().await;
    let mut a = cfg.clone();
    let mut b = cfg;
    a.name = tag_a.to_string();
    b.name = tag_b.to_string();
    if with_shared_ports {
        a.shared_ports = Some(Default::default());
        b.shared_ports = Some(Default::default());
    } else {
        a.shared_ports = None;
        b.shared_ports = None;
    }
    let (a, b) = (Arc::new(a), Arc::new(b));

    let (code_a, host_a) = spawn_streaming_host(a.clone(), 0xaa).await;
    let (code_b, host_b) = spawn_streaming_host(b.clone(), 0xbb).await;
    let controller = |cfg| {
        ControllerService::start(
            cfg,
            tokio::runtime::Handle::current(),
            Arc::new(|_| {}),
            Arc::new(|_| {}),
            Identity::generate(),
        )
    };
    let service_a = controller(a);
    let service_b = controller(b);

    // 1. Cold start in the previously broken direction: B controls A!
    // Round 1 (Controller-first) poisons primary, Round 2 (Host-first on clean socket) must win.
    let (sid_ba_1, _) = connect_and_watch(&service_b, code_a, 0xaa, false).await;
    service_b.disconnect(sid_ba_1);

    // 2. Reconnect B -> A: A learned `prefer_host_first` for B's IP, so Round 1 itself
    // uses Host-first on a clean socket without waiting for a 3.5s Round 1 timeout.
    let started = std::time::Instant::now();
    let (sid_ba_2, _) = connect_and_watch(&service_b, code_a, 0xaa, false).await;
    assert!(
        started.elapsed() < Duration::from_millis(3000),
        "expected learned host-first preference to connect on round 1, took {:?}",
        started.elapsed()
    );

    // 3. Simultaneous / reverse control: A controls B while B is controlling A.
    let (sid_ab, _) = connect_and_watch(&service_a, code_b, 0xbb, false).await;

    service_a.disconnect(sid_ab);
    service_b.disconnect(sid_ba_2);
    host_a.abort();
    host_b.abort();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn a_to_b_direct_channel_immediately_accelerates_subsequent_b_to_a_on_round_one() {
    let (tag_a, tag_b) = ("warm-a", "warm-b");
    struct HookGuard<'a>(&'a str, &'a str);
    impl Drop for HookGuard<'_> {
        fn drop(&mut self) {
            airhand_link::net::set_test_socket_hook(self.0, None);
            airhand_link::net::set_test_socket_hook(self.1, None);
        }
    }
    let _guard = HookGuard(tag_a, tag_b);
    airhand_link::net::set_test_socket_hook(
        tag_a,
        Some(Arc::new(|punch, relay| punch.poison_on_early_inbound(relay))),
    );
    airhand_link::net::set_test_socket_hook(
        tag_b,
        Some(Arc::new(|punch, relay| punch.restrict_inbound(relay))),
    );

    let (_broker, cfg) = start().await;
    let mut a = cfg.clone();
    let mut b = cfg;
    a.name = tag_a.to_string();
    b.name = tag_b.to_string();
    a.shared_ports = Some(Default::default());
    b.shared_ports = Some(Default::default());
    let (a, b) = (Arc::new(a), Arc::new(b));

    let (code_a, host_a) = spawn_streaming_host(a.clone(), 0xaa).await;
    let (code_b, host_b) = spawn_streaming_host(b.clone(), 0xbb).await;
    let service_a = ControllerService::start(
        a,
        tokio::runtime::Handle::current(),
        Arc::new(|_| {}),
        Arc::new(|_| {}),
        Identity::generate(),
    );
    let service_b = ControllerService::start(
        b,
        tokio::runtime::Handle::current(),
        Arc::new(|_| {}),
        Arc::new(|_| {}),
        Identity::generate(),
    );

    // A controls B first (succeeds on Round 1).
    let (sid_ab, _) = connect_and_watch(&service_a, code_b, 0xbb, false).await;

    // Now B controls A for the first time: A immediately reuses the proven
    // (A_ctrl <-> B_host, A-first) channel on Round 1 without a 3.5s Round 1 failure.
    let started = std::time::Instant::now();
    let (sid_ba, _) = connect_and_watch(&service_b, code_a, 0xaa, false).await;
    assert!(
        started.elapsed() < Duration::from_millis(3000),
        "expected B->A after A->B to switch to direct on round 1, took {:?}",
        started.elapsed()
    );

    service_a.disconnect(sid_ab);
    service_b.disconnect(sid_ba);
    host_a.abort();
    host_b.abort();
}
