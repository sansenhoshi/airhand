use super::*;
use airhand_link::presence::{Keys, registration};
use airhand_proto::presence::{Preview, State, Status, Watch};

async fn status(sig: &mut Signal) -> Status {
    let ServerMsg::DeviceStatuses { mut statuses } = next(sig).await else {
        panic!("expected device status")
    };
    assert_eq!(statuses.len(), 1);
    statuses.remove(0)
}
async fn publish(host: &mut Signal, registration: airhand_proto::presence::Registration) {
    write_msg(&mut host.send, &ClientMsg::PresencePublish { registration })
        .await
        .unwrap();
}
#[tokio::test]
async fn paired_presence_pushes_lifecycle_and_encrypted_preview_without_a_session() {
    let (broker, cfg) = start().await;
    let (mut host, reclaim) = register_with(&cfg, None, true).await;
    let controller = Identity::generate();
    let identity = Identity::generate();
    let keys = Keys::controller(&controller, identity.public(), reclaim.code).unwrap();
    let host_keys = Keys::host(&identity, controller.public(), reclaim.code).unwrap();
    let watch = Watch {
        code: reclaim.code,
        token: keys.token(),
        resume: Some(broker.resume_token(reclaim.code, &reclaim.secret)),
    };
    let mut ctrl = connect_signal(&cfg, Role::Controller, None).await.unwrap();
    assert_ne!(ctrl.capabilities & airhand_proto::presence::CAPABILITY, 0);
    write_msg(
        &mut ctrl.send,
        &ClientMsg::PresenceSubscribe {
            devices: vec![watch.clone()],
        },
    )
    .await
    .unwrap();
    assert_eq!(status(&mut ctrl).await.state, State::Unknown);
    let reg = registration(
        &identity,
        reclaim.code,
        [*controller.public()],
        [6; 16],
        true,
    );
    publish(&mut host, reg.clone()).await;
    let online = status(&mut ctrl).await;
    assert_eq!(online.state, State::Online);
    assert!(online.preview);
    assert!(online.last_seen_ms.is_some());
    assert_eq!(broker.stats().sessions, 0);
    assert_eq!(broker.stats().starting, 0);
    let request_id = 8675309;
    let cipher = keys
        .request(request_id, &online.challenge.unwrap())
        .unwrap();
    write_msg(
        &mut ctrl.send,
        &ClientMsg::PreviewRequest {
            request_id,
            device: watch.clone(),
            controller: *controller.public(),
            cipher: cipher.clone(),
        },
    )
    .await
    .unwrap();
    let ServerMsg::PreviewRequest {
        request_id: got,
        code,
        controller: peer,
        cipher: forwarded,
    } = next(&mut host).await
    else {
        panic!("expected authorized preview")
    };
    assert_eq!(got, request_id);
    assert_eq!(code, reclaim.code);
    assert_eq!(peer, *controller.public());
    assert_eq!(forwarded, cipher);
    host_keys
        .accept_request(got, &forwarded, &reg.challenge)
        .unwrap();
    let png = include_bytes!("../../../../crates/airhand-proto/tests/preview.png").to_vec();
    let expected = Preview {
        width: 1,
        height: 1,
        captured_ms: 123,
        png,
    };
    let encrypted = host_keys.reply(got, &expected).unwrap();
    write_msg(
        &mut host.send,
        &ClientMsg::PreviewReply {
            request_id: got,
            cipher: encrypted.clone(),
        },
    )
    .await
    .unwrap();
    let ServerMsg::PreviewReply {
        request_id: got,
        code,
        cipher,
    } = next(&mut ctrl).await
    else {
        panic!("expected preview reply")
    };
    assert_eq!(code, reclaim.code);
    assert_eq!(cipher, encrypted);
    assert_eq!(keys.open_reply(got, &cipher).unwrap().png, expected.png);
    assert_eq!(broker.stats().sessions, 0);
    host.conn
        .close(VarInt::from_u32(0), b"presence offline test");
    let offline = status(&mut ctrl).await;
    assert_eq!(offline.state, State::Offline);
    assert!(!offline.preview);
    assert!(offline.challenge.is_none());
    let (mut host, again) = register_with(&cfg, Some(reclaim), true).await;
    assert_eq!(again.code, reclaim.code);
    publish(&mut host, reg.clone()).await;
    assert_eq!(status(&mut ctrl).await.state, State::Online);
    let revoked = registration(&identity, reclaim.code, [], [7; 16], true);
    publish(&mut host, revoked).await;
    let revoked = status(&mut ctrl).await;
    assert_eq!(revoked.state, State::Unpaired);
    assert!(!revoked.preview);
    assert_eq!(revoked.last_seen_ms, None);
    // A raw code, forged token and previously valid preview capability cannot read it.
    let mut outsider = connect_signal(&cfg, Role::Controller, None).await.unwrap();
    write_msg(
        &mut outsider.send,
        &ClientMsg::PresenceSubscribe {
            devices: vec![Watch {
                token: [0; 32],
                resume: None,
                ..watch.clone()
            }],
        },
    )
    .await
    .unwrap();
    let hidden = status(&mut outsider).await;
    assert_eq!(hidden.state, State::Unknown);
    assert_eq!(hidden.last_seen_ms, None);
    write_msg(
        &mut ctrl.send,
        &ClientMsg::PreviewRequest {
            request_id: 10,
            device: watch,
            controller: *controller.public(),
            cipher: keys.request(10, &reg.challenge).unwrap(),
        },
    )
    .await
    .unwrap();
    assert!(
        matches!(next(&mut ctrl).await,ServerMsg::PreviewReply{cipher,..} if cipher.is_empty())
    );
    assert_eq!(broker.stats().sessions, 0);
}

#[tokio::test]
async fn fifty_device_initial_statuses_are_batched_and_unknown_codes_leak_nothing() {
    let (broker, cfg) = start().await;
    let mut ctrl = connect_signal(&cfg, Role::Controller, None).await.unwrap();
    let devices = (100_000..100_050)
        .map(|code| Watch {
            code,
            token: [0; 32],
            resume: None,
        })
        .collect();
    write_msg(&mut ctrl.send, &ClientMsg::PresenceSubscribe { devices })
        .await
        .unwrap();
    let ServerMsg::DeviceStatuses { statuses } = next(&mut ctrl).await else {
        panic!("expected initial batch")
    };
    assert_eq!(statuses.len(), 50);
    assert!(
        statuses
            .iter()
            .all(|s| s.state == State::Unknown && s.last_seen_ms.is_none() && !s.preview)
    );
    assert_eq!(broker.stats().sessions, 0);
}

#[tokio::test]
async fn controller_service_subscribes_at_start_and_resubscribes_with_saved_identity() {
    use airhand_link::controller::{DeviceEvent, WatchedDevice};
    let (broker, cfg) = start().await;
    let (mut host, reclaim) = register_with(&cfg, None, true).await;
    let host_id = Identity::generate();
    let controller = Identity::generate();
    let reg = registration(
        &host_id,
        reclaim.code,
        [*controller.public()],
        [3; 16],
        true,
    );
    publish(&mut host, reg.clone()).await;
    let watch = WatchedDevice {
        code: reclaim.code,
        host_key: secure::hex(host_id.public()),
        resume: Some(broker.resume_token(reclaim.code, &reclaim.secret)),
    };
    for _ in 0..2 {
        let (tx, mut rx) = tokio::sync::mpsc::unbounded_channel();
        let service = ControllerService::start(
            Arc::new(cfg.clone()),
            tokio::runtime::Handle::current(),
            Arc::new(|_| {}),
            Arc::new(|_| {}),
            controller.clone(),
        );
        service.set_device_events(Arc::new(move |event| {
            let _ = tx.send(event);
        }));
        service.watch_devices(vec![watch.clone()]).unwrap();
        tokio::time::timeout(Duration::from_secs(5), async {
            loop {
                if let Some(DeviceEvent::Status(status)) = rx.recv().await {
                    if status.state == State::Online {
                        break;
                    }
                }
            }
        })
        .await
        .unwrap();
        service.preview_device(reclaim.code).unwrap();
        let ServerMsg::PreviewRequest {
            request_id, cipher, ..
        } = next(&mut host).await
        else {
            panic!("controller did not route preview")
        };
        let keys = Keys::host(&host_id, controller.public(), reclaim.code).unwrap();
        keys.accept_request(request_id, &cipher, &reg.challenge)
            .unwrap();
        let expected = Preview {
            width: 1,
            height: 1,
            captured_ms: 42,
            png: include_bytes!("../../../../crates/airhand-proto/tests/preview.png").to_vec(),
        };
        write_msg(
            &mut host.send,
            &ClientMsg::PreviewReply {
                request_id,
                cipher: keys.reply(request_id, &expected).unwrap(),
            },
        )
        .await
        .unwrap();
        tokio::time::timeout(Duration::from_secs(5), async {
            loop {
                if let Some(DeviceEvent::Preview(code, preview)) = rx.recv().await {
                    assert_eq!(code, reclaim.code);
                    assert_eq!(preview.unwrap().png, expected.png);
                    break;
                }
            }
        })
        .await
        .unwrap();
        assert_eq!(broker.stats().sessions, 0);
        drop(service);
    }
}

#[tokio::test]
async fn production_host_and_controller_loops_publish_and_answer_previews_without_connect() {
    use airhand_link::{
        controller::{DeviceEvent, WatchedDevice},
        host::{HostCmd, HostEvents},
    };
    struct Events {
        identity: Identity,
        controller: PublicKey,
        registered: mpsc::UnboundedSender<Reclaim>,
    }
    impl HostEvents for Events {
        fn server(&self, _: airhand_link::ServerState) {}
        async fn registered(&self, code: Reclaim, _: bool) {
            let _ = self.registered.send(code);
        }
        async fn released(&self) {}
        fn ended(&self, _: u64) {}
        fn offline(&self) {}
        fn presence(&self, code: u32) -> Option<airhand_proto::presence::Registration> {
            Some(registration(
                &self.identity,
                code,
                [self.controller],
                [5; 16],
                true,
            ))
        }
        fn preview(
            &self,
            code: u32,
            id: u64,
            controller: PublicKey,
            cipher: Vec<u8>,
        ) -> impl std::future::Future<Output = Option<Vec<u8>>> + Send + 'static {
            let identity = self.identity.clone();
            let expected = self.controller;
            async move {
                if controller != expected {
                    return None;
                }
                let keys = Keys::host(&identity, &controller, code).ok()?;
                keys.accept_request(id, &cipher, &[5; 16]).ok()?;
                keys.reply(
                    id,
                    &Preview {
                        width: 1,
                        height: 1,
                        captured_ms: 333,
                        png: include_bytes!("../../../../crates/airhand-proto/tests/preview.png")
                            .to_vec(),
                    },
                )
                .ok()
            }
        }
    }
    let (broker, cfg) = start().await;
    let controller = Identity::generate();
    let host_id = Identity::generate();
    let (registered, mut codes) = mpsc::unbounded_channel();
    let (_commands, rx) = mpsc::unbounded_channel::<HostCmd>();
    let host = tokio::spawn(airhand_link::host::run(
        Arc::new(cfg.clone()),
        true,
        None,
        Arc::new(Events {
            identity: host_id.clone(),
            controller: *controller.public(),
            registered,
        }),
        |_| async { panic!("presence must never create a control session") },
        rx,
    ));
    let reclaim = tokio::time::timeout(Duration::from_secs(5), codes.recv())
        .await
        .unwrap()
        .unwrap();
    let (events, mut output) = mpsc::unbounded_channel();
    let service = ControllerService::start(
        Arc::new(cfg),
        tokio::runtime::Handle::current(),
        Arc::new(|_| {}),
        Arc::new(|_| {}),
        controller,
    );
    service.set_device_events(Arc::new(move |event| {
        let _ = events.send(event);
    }));
    service
        .watch_devices(vec![WatchedDevice {
            code: reclaim.code,
            host_key: secure::hex(host_id.public()),
            resume: None,
        }])
        .unwrap();
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let Some(DeviceEvent::Status(s)) = output.recv().await {
                if s.state == State::Online {
                    break;
                }
            }
        }
    })
    .await
    .unwrap();
    service.preview_device(reclaim.code).unwrap();
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let Some(DeviceEvent::Preview(code, preview)) = output.recv().await {
                assert_eq!(code, reclaim.code);
                assert_eq!(preview.unwrap().captured_ms, 333);
                break;
            }
        }
    })
    .await
    .unwrap();
    assert_eq!(broker.stats().sessions, 0);
    assert_eq!(broker.stats().starting, 0);
    host.abort();
    tokio::time::timeout(Duration::from_secs(5), async {
        loop {
            if let Some(DeviceEvent::Status(s)) = output.recv().await {
                if s.state == State::Offline {
                    break;
                }
            }
        }
    })
    .await
    .unwrap();
}
