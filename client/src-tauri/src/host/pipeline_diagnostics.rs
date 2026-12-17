//! Marker-gated samples of the sending pipeline. The sampler lives outside the
//! encoding thread so a hung capture, encoder call or queue also leaves evidence.

use std::fs::{self, File, OpenOptions};
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{
    AtomicBool, AtomicU8, AtomicU32, AtomicU64,
    Ordering::{Acquire, Relaxed, Release},
};
use std::sync::{Arc, Condvar, Mutex, OnceLock, Weak};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};

use super::Ctrl;

const MARKER: &str = "airhand-test-build.txt";
const FILE_LIMIT: u64 = 4 * 1024 * 1024;
type Registry = Mutex<Vec<Weak<Ctrl>>>;
static REGISTRY: OnceLock<Arc<Registry>> = OnceLock::new();
static WORKER: Mutex<bool> = Mutex::new(false);
static ENABLED: AtomicBool = AtomicBool::new(false);
static SETTING: Mutex<Option<Log>> = Mutex::new(None);
static WAKE: Condvar = Condvar::new();
static NEXT_PIPELINE: AtomicU64 = AtomicU64::new(1);

pub(crate) fn start() {
    let Ok(exe) = std::env::current_exe() else {
        return;
    };
    let Some(directory) = exe.parent().map(Path::to_path_buf) else {
        return;
    };
    if let Err(error) = start_worker(directory.clone())
        .and_then(|()| set_enabled_at(&directory, directory.join(MARKER).is_file()))
    {
        tracing::warn!(%error, "host video diagnostics could not start");
    }
}

fn start_worker(directory: PathBuf) -> io::Result<()> {
    let mut started = WORKER.lock().unwrap_or_else(|error| error.into_inner());
    if !*started {
        let registry = REGISTRY
            .get_or_init(|| Arc::new(Registry::default()))
            .clone();
        std::thread::Builder::new()
            .name("host-video-diagnostics".into())
            .spawn(move || sample(directory, &registry))?;
        *started = true;
    }
    Ok(())
}

pub(in crate::host) fn enabled() -> bool {
    ENABLED.load(Acquire)
}

pub(super) fn set_enabled_at(install: &Path, on: bool) -> io::Result<()> {
    let mut log = SETTING.lock().unwrap_or_else(|error| error.into_inner());
    let marker = install.join(MARKER);
    let next = if on {
        let mut next = Log::open(&install.join("diagnostics"), FILE_LIMIT)?;
        next.append("logging-started", None)?;
        next.file.as_ref().unwrap().sync_all()?;
        if !marker.is_file() {
            let temporary = install.join(format!("{MARKER}.{}.tmp", std::process::id()));
            fs::write(&temporary, "Airhand user-enabled diagnostics\n")?;
            if let Err(error) = fs::rename(&temporary, &marker) {
                let _ = fs::remove_file(&temporary);
                return Err(error);
            }
        }
        Some(next)
    } else {
        match fs::remove_file(marker) {
            Ok(()) => (),
            Err(error) if error.kind() == io::ErrorKind::NotFound => (),
            Err(error) => return Err(error),
        };
        None
    };
    *log = next;
    if on {
        if let Some(registry) = REGISTRY.get() {
            let pipelines = registry.lock().unwrap_or_else(|error| error.into_inner());
            for ctrl in pipelines.iter().filter_map(Weak::upgrade) {
                let _ = ctrl.diagnostics.set(Progress::new(
                    ctrl.diagnostic_stream,
                    ctrl.diagnostic_display,
                ));
            }
        }
    }
    ENABLED.store(on, Release);
    WAKE.notify_all();
    Ok(())
}

pub(in crate::host) fn set_enabled(on: bool) -> io::Result<()> {
    let exe = std::env::current_exe()?;
    let directory = exe.parent().ok_or_else(|| {
        io::Error::new(
            io::ErrorKind::NotFound,
            "Airhand executable directory is unavailable",
        )
    })?;
    start_worker(directory.to_path_buf())?;
    set_enabled_at(directory, on)
}

pub(super) fn active() -> bool {
    ENABLED.load(Relaxed)
}

pub(super) fn progress(stream: u8, screen: u8) -> Option<Progress> {
    let _ = REGISTRY.get()?;
    Some(Progress::new(stream, screen))
}

pub(super) fn register(ctrl: &Arc<Ctrl>) {
    let Some(registry) = REGISTRY.get() else {
        return;
    };
    let mut entries = registry.lock().unwrap();
    entries.retain(|entry| entry.strong_count() != 0);
    entries.push(Arc::downgrade(ctrl));
}

#[repr(u8)]
#[derive(Clone, Copy)]
pub(super) enum Stage {
    Starting,
    Subscribe,
    WaitCapture,
    SendControl,
    Pacing,
    WaitFlowWindow,
    CreateEncoder,
    ConfigureEncoder,
    Encoding,
    WaitFlowRoom,
    EnqueueVideo,
    Stopped,
}

impl Stage {
    const NAMES: [&str; 12] = [
        "starting",
        "subscribe",
        "wait-capture",
        "send-control",
        "pacing",
        "wait-flow-window",
        "create-encoder",
        "configure-encoder",
        "encoding",
        "wait-flow-room",
        "enqueue-video",
        "stopped",
    ];
}

pub(super) struct Progress {
    pipeline: u64,
    stream: u8,
    screen: u8,
    drawn: AtomicBool,
    stage: AtomicU8,
    consumed: AtomicU64,
    attempts: AtomicU64,
    encoded: AtomicU64,
    empty: AtomicU64,
    failed: AtomicU64,
    requested_keys: AtomicU64,
    forced_key_attempts: AtomicU64,
    encoded_keys: AtomicU64,
    enqueued: AtomicU64,
    last_seq: AtomicU32,
    last_key_seq: AtomicU32,
    encoder_restarts: AtomicU64,
    requested_bitrate_kbps: AtomicU32,
    applied_bitrate_kbps: AtomicU32,
    adaptive_bitrate: AtomicBool,
}

impl Progress {
    pub(super) fn new(stream: u8, screen: u8) -> Self {
        Self {
            pipeline: NEXT_PIPELINE.fetch_add(1, Relaxed),
            stream,
            screen,
            drawn: AtomicBool::default(),
            stage: AtomicU8::new(Stage::Starting as u8),
            consumed: AtomicU64::default(),
            attempts: AtomicU64::default(),
            encoded: AtomicU64::default(),
            empty: AtomicU64::default(),
            failed: AtomicU64::default(),
            requested_keys: AtomicU64::default(),
            forced_key_attempts: AtomicU64::default(),
            encoded_keys: AtomicU64::default(),
            enqueued: AtomicU64::default(),
            last_seq: AtomicU32::default(),
            last_key_seq: AtomicU32::default(),
            encoder_restarts: AtomicU64::default(),
            requested_bitrate_kbps: AtomicU32::default(),
            applied_bitrate_kbps: AtomicU32::default(),
            adaptive_bitrate: AtomicBool::default(),
        }
    }

    pub(super) fn set_stage(&self, stage: Stage) {
        self.stage.store(stage as u8, Relaxed);
    }

    pub(super) fn set_drawn(&self, drawn: bool) {
        self.drawn.store(drawn, Relaxed);
        self.consumed.store(0, Relaxed);
    }

    pub(super) fn consumed(&self, seq: u64) {
        self.consumed.store(seq, Relaxed);
    }

    pub(super) fn encoding(&self, force_key: bool) {
        self.set_stage(Stage::Encoding);
        self.attempts.fetch_add(1, Relaxed);
        if force_key {
            self.forced_key_attempts.fetch_add(1, Relaxed);
        }
    }

    pub(super) fn encoded(&self, key: bool) {
        self.encoded.fetch_add(1, Relaxed);
        if key {
            self.encoded_keys.fetch_add(1, Relaxed);
        }
    }

    pub(super) fn no_output(&self) {
        self.empty.fetch_add(1, Relaxed);
    }

    pub(super) fn encode_failed(&self) {
        self.failed.fetch_add(1, Relaxed);
    }

    pub(super) fn key_requested(&self) {
        self.requested_keys.fetch_add(1, Relaxed);
    }

    pub(super) fn enqueued(&self, seq: u32, key: bool) {
        self.last_seq.store(seq, Relaxed);
        if key {
            self.last_key_seq.store(seq, Relaxed);
        }
        self.enqueued.fetch_add(1, Relaxed);
    }

    pub(super) fn encoder_restarted(&self) {
        self.encoder_restarts.fetch_add(1, Relaxed);
    }

    pub(super) fn bitrate(&self, requested: u32, applied: u32, adaptive: bool) {
        self.requested_bitrate_kbps.store(requested, Relaxed);
        self.applied_bitrate_kbps.store(applied, Relaxed);
        self.adaptive_bitrate.store(adaptive, Relaxed);
    }

    fn snapshot(&self, ctrl: &Ctrl) -> Value {
        let slot = ctrl
            .capture_slot
            .try_lock()
            .ok()
            .and_then(|slot| slot.upgrade());
        let capture = slot
            .and_then(|slot| slot.diagnostics(self.drawn.load(Relaxed)))
            .map(|(seq, generation, error)| {
                json!({
                    "publishedSeq": seq, "generation": generation, "error": error
                })
            });
        let flow = ctrl
            .flow
            .diagnostic_window()
            .map(|(frames, bytes, window)| {
                json!({
                    "pendingFrames": frames, "pendingBytes": bytes, "windowBytes": window
                })
            });
        json!({
            "screen": self.screen,
            "stream": self.stream,
            "pipeline": self.pipeline,
            "stage": Stage::NAMES[self.stage.load(Relaxed) as usize],
            "capture": capture,
            "mouse": crate::host::capture::cursor_diagnostics(),
            "consumedSeq": self.consumed.load(Relaxed),
            "encodeAttempts": self.attempts.load(Relaxed),
            "encoded": self.encoded.load(Relaxed),
            "encoderEmpty": self.empty.load(Relaxed),
            "encoderErrors": self.failed.load(Relaxed),
            "keyRequests": self.requested_keys.load(Relaxed),
            "forcedKeyAttempts": self.forced_key_attempts.load(Relaxed),
            "encodedKeys": self.encoded_keys.load(Relaxed),
            "lastQueuedKeySeq": self.last_key_seq.load(Relaxed),
            "forceKeyPending": ctrl.force_key.load(Relaxed),
            "enqueued": self.enqueued.load(Relaxed),
            "lastQueuedSeq": self.last_seq.load(Relaxed),
            "encoderRestarts": self.encoder_restarts.load(Relaxed),
            "requestedBitrateKbps": self.requested_bitrate_kbps.load(Relaxed),
            "appliedBitrateKbps": self.applied_bitrate_kbps.load(Relaxed),
            "adaptiveBitrate": self.adaptive_bitrate.load(Relaxed),
            "flow": flow
        })
    }
}

pub(super) struct RecordStop<'a>(pub &'a std::sync::OnceLock<Progress>);

impl Drop for RecordStop<'_> {
    fn drop(&mut self) {
        if let Some(progress) = self.0.get() {
            progress.set_stage(Stage::Stopped);
        }
    }
}

struct Log {
    active: PathBuf,
    previous: PathBuf,
    file: Option<File>,
    size: u64,
    limit: u64,
}

impl Log {
    fn open(directory: &Path, limit: u64) -> io::Result<Self> {
        fs::create_dir_all(directory)?;
        let active = directory.join("host-video.jsonl");
        let previous = directory.join("host-video.previous.jsonl");
        let file = OpenOptions::new().create(true).append(true).open(&active)?;
        let size = file.metadata()?.len();
        Ok(Self {
            active,
            previous,
            file: Some(file),
            size,
            limit,
        })
    }

    fn append(&mut self, phase: &str, video: Option<Value>) -> io::Result<()> {
        let timestamp = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_millis() as u64;
        let mut line = serde_json::to_vec(&json!({
            "schema": 1,
            "timestampMs": timestamp,
            "pid": std::process::id(),
            "phase": phase,
            "video": video
        }))?;
        line.push(b'\n');
        if self.size + line.len() as u64 > self.limit {
            drop(self.file.take());
            match fs::remove_file(&self.previous) {
                Ok(()) => (),
                Err(error) if error.kind() == io::ErrorKind::NotFound => (),
                Err(error) => return Err(error),
            }
            fs::rename(&self.active, &self.previous)?;
            self.file = Some(
                OpenOptions::new()
                    .write(true)
                    .create_new(true)
                    .open(&self.active)?,
            );
            self.size = 0;
        }
        self.file.as_mut().unwrap().write_all(&line)?;
        self.size += line.len() as u64;
        Ok(())
    }
}

fn sample(directory: PathBuf, registry: &Registry) {
    let mut log = SETTING.lock().unwrap_or_else(|error| error.into_inner());
    loop {
        while !active() {
            log = WAKE.wait(log).unwrap_or_else(|error| error.into_inner());
        }
        sample_iteration(&directory, registry, &mut log, true);
        (log, _) = WAKE
            .wait_timeout(log, Duration::from_secs(1))
            .unwrap_or_else(|error| error.into_inner());
    }
}

fn sample_iteration(directory: &Path, registry: &Registry, log: &mut Option<Log>, enabled: bool) {
    if !enabled {
        *log = None;
        return;
    }
    if log.is_none() {
        match Log::open(&directory.join("diagnostics"), FILE_LIMIT).and_then(|mut log| {
            log.append("logging-started", None)?;
            Ok(log)
        }) {
            Ok(opened) => *log = Some(opened),
            Err(error) => {
                tracing::warn!(%error, "host video diagnostics could not open the log");
                return;
            }
        }
    }
    let pipelines = registry
        .lock()
        .unwrap_or_else(|error| error.into_inner())
        .clone();
    let Some(writer) = log else { return };
    let mut failed = false;
    for ctrl in pipelines.iter().filter_map(Weak::upgrade) {
        if let Err(error) = writer.record_pipeline(&ctrl) {
            tracing::warn!(%error, "host video diagnostics could not write the log");
            failed = true;
            break;
        }
    }
    if failed {
        *log = None;
    }
}

impl Log {
    fn record_pipeline(&mut self, ctrl: &Ctrl) -> io::Result<()> {
        if let Some(progress) = ctrl.diagnostics.get() {
            self.append("video-progress", Some(progress.snapshot(ctrl)))?;
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::super::{Pipeline, run, test_control_for_diagnostics};
    use super::*;
    use crate::host::{capture, encoder::Encoder};
    use airhand_proto::media::VideoHeader;
    use tokio::sync::mpsc;

    static TEST_SETTING: Mutex<()> = Mutex::new(());

    #[test]
    fn marker_enables_rolling_host_trace() {
        let _serial = TEST_SETTING
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        let install = tempfile::tempdir().unwrap();
        let directory = install.path().join("diagnostics");
        set_enabled_at(install.path(), true).unwrap();
        assert!(install.path().join(MARKER).is_file());
        set_enabled_at(install.path(), true).unwrap();
        let mut log = Log::open(&directory, 192).unwrap();
        for _ in 0..10 {
            log.append("logging-started", None).unwrap();
        }
        for name in ["host-video.jsonl", "host-video.previous.jsonl"] {
            let path = directory.join(name);
            assert!(fs::metadata(&path).unwrap().len() <= 192);
            assert!(fs::read_to_string(path).unwrap().lines().all(|line| {
                serde_json::from_str::<Value>(line).unwrap()["phase"] == "logging-started"
            }));
        }
        set_enabled_at(install.path(), false).unwrap();
        assert!(!install.path().join(MARKER).exists());
    }

    #[test]
    fn enabling_requires_writable_log_before_creating_marker() {
        let _serial = TEST_SETTING
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        let install = tempfile::tempdir().unwrap();
        let diagnostics = install.path().join("diagnostics");
        fs::create_dir_all(&diagnostics).unwrap();
        fs::create_dir(diagnostics.join("host-video.jsonl")).unwrap();
        assert!(set_enabled_at(install.path(), true).is_err());
        assert!(!install.path().join(MARKER).exists());
    }

    #[test]
    fn sampler_opens_and_closes_while_the_service_stays_alive() {
        let install = tempfile::tempdir().unwrap();
        let registry = Registry::default();
        let mut log = None;
        sample_iteration(install.path(), &registry, &mut log, false);
        assert!(log.is_none());
        assert!(!install.path().join("diagnostics/host-video.jsonl").exists());

        sample_iteration(install.path(), &registry, &mut log, true);
        assert!(log.is_some());
        let trace = install.path().join("diagnostics/host-video.jsonl");
        let enabled_size = fs::metadata(&trace).unwrap().len();
        assert!(enabled_size > 0);

        sample_iteration(install.path(), &registry, &mut log, false);
        assert!(log.is_none());
        sample_iteration(install.path(), &registry, &mut log, false);
        assert_eq!(fs::metadata(trace).unwrap().len(), enabled_size);
    }

    #[tokio::test]
    async fn host_trace_records_a_real_keyframe_and_idle_capture() {
        let _serial = TEST_SETTING
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        let install = tempfile::tempdir().unwrap();
        set_enabled_at(install.path(), true).unwrap();
        let mut log = Log::open(install.path(), FILE_LIMIT).unwrap();
        let ctrl = test_control_for_diagnostics();
        let (out, _control, _bulk) = airhand_link::host::queue::channel();
        let (video, mut received) = mpsc::channel(2);
        let frame = Arc::new(capture::Frame::from_pixels(
            64,
            64,
            vec![0; 64 * 64 * 4],
            std::time::Instant::now(),
        ));
        let worker_ctrl = ctrl.clone();
        let worker = std::thread::spawn(move || {
            run(
                worker_ctrl,
                0,
                0,
                video,
                out,
                |_, _, _, _| capture::Subscription::with_test_frame(frame.clone()),
                |frame, settings, bitrate, _, _| {
                    Encoder::new(frame, settings, bitrate, false, false)
                },
            );
        });
        let pipeline = Pipeline {
            ctrl: ctrl.clone(),
            thread: Some(worker),
        };
        let result = tokio::time::timeout(Duration::from_secs(4), async {
            let packet = received.recv().await.unwrap();
            let header = VideoHeader::decode_any(&packet[4..]).unwrap();
            assert!(header.key);
            while ctrl.diagnostics.get().unwrap().enqueued.load(Relaxed) == 0 {
                tokio::task::yield_now().await;
            }
            log.record_pipeline(&ctrl).unwrap();
            ctrl.flow.ack(header.seq, None);
            // The background stream has no quality refinement, and the static
            // source won't publish anything else until a new keyframe request.
            while ctrl.diagnostics.get().unwrap().stage.load(Relaxed) != Stage::WaitCapture as u8 {
                tokio::task::yield_now().await;
            }
            log.record_pipeline(&ctrl).unwrap();
        })
        .await;
        pipeline.stop().await;
        set_enabled_at(install.path(), false).unwrap();
        result.unwrap();
        let trace = fs::read_to_string(install.path().join("host-video.jsonl")).unwrap();
        let rows: Vec<Value> = trace
            .lines()
            .map(|line| serde_json::from_str(line).unwrap())
            .collect();
        assert_eq!(rows[0]["video"]["enqueued"], 1);
        assert_eq!(rows[0]["video"]["encodedKeys"], 1);
        assert_eq!(rows[0]["video"]["lastQueuedKeySeq"], 1);
        assert_eq!(rows[0]["video"]["flow"]["pendingFrames"], 1);
        assert_eq!(rows[1]["video"]["flow"]["pendingFrames"], 0);
        assert_eq!(rows[1]["video"]["stage"], "wait-capture");
        assert_eq!(rows[1]["video"]["capture"]["publishedSeq"], 1);
        println!("{trace}");
    }
}
