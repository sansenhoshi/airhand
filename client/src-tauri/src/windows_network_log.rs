//! A bounded, best-effort JSONL writer for the WinUI diagnostics bundle.
use std::{
    fs::{self, OpenOptions},
    io::{self, Write},
    path::Path,
    sync::{Mutex, atomic::{AtomicU64, Ordering}, mpsc},
    time::{SystemTime, UNIX_EPOCH},
};
use airhand_link::direct::diagnostics::{self, Record};
use serde_json::json;

static STARTED: Mutex<bool> = Mutex::new(false);
static DROPPED: AtomicU64 = AtomicU64::new(0);

fn now_ms() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default().as_millis() as u64
}

pub fn start(directory: &Path) -> io::Result<()> {
    let mut started = STARTED.lock().unwrap();
    if *started { return Ok(()); }
    fs::create_dir_all(directory)?;
    let pid = std::process::id();
    let at = now_ms();
    let path = directory.join(format!("network-path-{at}-p{pid}.jsonl"));
    let mut file = OpenOptions::new().write(true).create_new(true).open(path)?;
    writeln!(file, "{}", json!({"schema":1,"timestampMs":at,"pid":pid,"phase":"logging-started"}))?;
    let (send, recv) = mpsc::sync_channel::<(u64, Record)>(512);
    std::thread::Builder::new().name("network-diagnostics".into()).spawn(move || {
        let mut bytes = 0;
        for (at, record) in recv {
            let line = json!({"timestampMs":at,"dropped":DROPPED.load(Ordering::Relaxed),"network":record}).to_string();
            if bytes + line.len() > 8 * 1024 * 1024 {
                let _ = writeln!(file, "{}", json!({"timestampMs":at,"phase":"size-limit"}));
                break;
            }
            if writeln!(file, "{line}").is_err() { break; }
            bytes += line.len() + 1;
        }
    })?;
    if !diagnostics::install(move |record| {
        if send.try_send((now_ms(), record)).is_err() { DROPPED.fetch_add(1, Ordering::Relaxed); }
    }) {
        return Err(io::Error::new(io::ErrorKind::AlreadyExists, "network diagnostics sink already installed"));
    }
    *started = true;
    Ok(())
}
