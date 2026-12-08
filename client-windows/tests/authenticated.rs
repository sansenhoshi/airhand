//! Opt-in harness only. Existing HostService/ControllerService authenticate and
//! capture a real local desktop. A private named pipe sends compressed packets
//! to the WinUI experiment; this is not the production process/ABI decision.
use super::*;
use airhand_link::controller::{
    Command, ConnectOptions, ControllerService, Frontend, SessionEvent, SessionUi, UiClosed,
};
use std::sync::{
    Mutex,
    atomic::{AtomicU32, Ordering},
};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::windows::named_pipe::ServerOptions;
use tokio::sync::mpsc;

struct ProbeUi {
    video: mpsc::Sender<Vec<u8>>,
    sid: AtomicU32,
    encoders: Mutex<Vec<Codec>>,
}
impl SessionUi for ProbeUi {
    fn connected(&self, sid: u32) {
        self.sid.store(sid, Ordering::Release);
    }
    fn packet(&self, packet: Vec<u8>) -> Result<(), UiClosed> {
        if media::VideoHeader::decode_any(&packet).is_some() {
            // Bounded by the existing session's flow control and this queue.
            self.video.try_send(packet).map_err(|_| UiClosed)?;
        }
        Ok(())
    }
    fn event(&self, event: SessionEvent) -> Result<(), UiClosed> {
        if let SessionEvent::Encoder { codec, .. } = event {
            self.encoders.lock().unwrap().push(codec);
        }
        Ok(())
    }
}

struct Child(std::process::Child);
impl Drop for Child {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

#[tokio::test(flavor = "multi_thread")]
#[ignore = "requires WinUI build, explicit AIRHAND_WINUI_PROBE_EXE/EVIDENCE, local test relay, interactive desktop"]
async fn e2e_winui_composition_authenticated_stream() {
    let exe = std::env::var_os("AIRHAND_WINUI_PROBE_EXE").expect("set AIRHAND_WINUI_PROBE_EXE");
    let evidence =
        std::env::var_os("AIRHAND_WINUI_PROBE_EVIDENCE").expect("set AIRHAND_WINUI_PROBE_EVIDENCE");
    assert!(
        crate::config::path().is_none(),
        "probe must not use a production config"
    );
    // In-memory test policy: never lock this workstation at probe shutdown.
    crate::host::ending::set_lock_on_end(false);
    let hub = status::new_hub();
    let host = HostService::start(hub.clone(), HostCode::default());
    let (code, pairing) = wait_host(&hub).await;
    let (status_tx, mut status_rx) = tokio::sync::watch::channel(ServerState::Connecting);
    let service = Arc::new(ControllerService::start(
        crate::config::link(),
        tokio::runtime::Handle::current(),
        Arc::new(move |state| {
            let _ = status_tx.send(state);
        }),
        Arc::new(|_| {}),
        Identity::generate(),
    ));
    tokio::time::timeout(
        Duration::from_secs(15),
        status_rx.wait_for(|state| matches!(state, ServerState::Connected)),
    )
    .await
    .unwrap()
    .unwrap();
    let name = format!(
        "airhand-winui-probe-{}-{}",
        std::process::id(),
        crate::host::clock::us(Instant::now())
    );
    let mut pipe = ServerOptions::new()
        .first_pipe_instance(true)
        .reject_remote_clients(true)
        .create(format!(r"\\.\pipe\{name}"))
        .unwrap();
    let mut child = Child(
        std::process::Command::new(exe)
            .arg("--authenticated-pipe")
            .arg(&name)
            .arg("--evidence")
            .arg(&evidence)
            .spawn()
            .unwrap(),
    );
    tokio::time::timeout(Duration::from_secs(20), pipe.connect())
        .await
        .unwrap()
        .unwrap();
    let (tx, mut rx) = mpsc::channel(16);
    let ui = Arc::new(ProbeUi {
        video: tx,
        sid: AtomicU32::new(0),
        encoders: Mutex::new(Vec::new()),
    });
    let info = service
        .connect(
            &code.to_string(),
            ConnectOptions {
                pairing,
                audio: false,
                settings: QualitySettings {
                    codec: Codec::H264,
                    fps: 30,
                    bitrate_kbps: 6000,
                    max_short: 720,
                    ..Default::default()
                },
                ..Default::default()
            },
            ui.clone(),
            Frontend::Browser,
        )
        .await
        .unwrap();
    assert_eq!(info.sid, ui.sid.load(Ordering::Acquire));
    let result = tokio::time::timeout(Duration::from_secs(45), async {
        let mut saw_secondary_close = false;
        let mut forwarded = 0;
        loop {
            let packet = rx.recv().await.expect("authenticated video ended");
            let header = media::VideoHeader::decode_any(&packet).unwrap();
            assert_eq!(header.stream, 0);
            pipe.write_u32_le(packet.len() as u32).await.unwrap();
            pipe.write_all(&packet).await.unwrap();
            let reply = pipe
                .read_u8()
                .await
                .expect("WinUI presenter closed before reporting");
            service.ack(info.sid, header.stream, header.seq).unwrap();
            if reply == 2 {
                service
                    .command(Command::Keyframe {
                        sid: info.sid,
                        stream: 0,
                    })
                    .unwrap();
            }
            assert_eq!(
                hub.borrow().host.controllers.len(),
                1,
                "a view created a second authenticated session"
            );
            if reply == 3 {
                saw_secondary_close = true;
            }
            forwarded += 1;
            if reply == 4 {
                assert!(
                    saw_secondary_close,
                    "secondary-view close was not exercised"
                );
                return forwarded;
            }
        }
    })
    .await;
    // Explicit test disconnect releases the sole session; the test host remains
    // registered. No OS input, clipboard, files, services or installed UI touched.
    service
        .command(Command::Disconnect { sid: info.sid })
        .unwrap();
    let deadline = Instant::now() + Duration::from_secs(5);
    while !hub.borrow().host.controllers.is_empty() {
        assert!(
            Instant::now() < deadline,
            "test session leaked after disconnect"
        );
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    assert!(
        matches!(hub.borrow().host.server, ServerState::Connected),
        "closing test UI stopped the test host"
    );
    let forwarded = result.expect("WinUI real-stream probe timed out");
    let deadline = Instant::now() + Duration::from_secs(10);
    let status = loop {
        if let Some(status) = child.0.try_wait().unwrap() {
            break status;
        }
        assert!(
            Instant::now() < deadline,
            "WinUI process did not release resources"
        );
        tokio::time::sleep(Duration::from_millis(20)).await;
    };
    assert!(status.success(), "WinUI returned {status}");
    assert!(ui.encoders.lock().unwrap().contains(&Codec::H264));
    let report: serde_json::Value =
        serde_json::from_slice(&std::fs::read(evidence).unwrap()).unwrap();
    assert_eq!(report["exitCode"], 0);
    eprintln!(
        "WinUI real authenticated stream: packets={forwarded}; host_sessions=1; secondary_close=passed; disconnect_kept_host_online=true; no input forwarded"
    );
    drop(host);
}
