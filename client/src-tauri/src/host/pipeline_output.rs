//! Windows pipeline handoff: fence publication, not GPU/encoder destruction.
//! The stop flag is set BEFORE waiting on this gate, so cancellable queue writes
//! can exit while a retiring owner waits for their final commit/rollback.
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};

#[derive(Default)]
pub(super) struct OutputFence(Mutex<()>);
impl OutputFence {
    pub(super) fn enter<'a>(&'a self, stop: &AtomicBool) -> Option<std::sync::MutexGuard<'a, ()>> {
        if stop.load(Ordering::Acquire) { return None; }
        let guard = self.0.lock().unwrap_or_else(|e| e.into_inner());
        if stop.load(Ordering::Acquire) { None } else { Some(guard) }
    }
    pub(super) fn wait(&self) {
        drop(self.0.lock().unwrap_or_else(|e| e.into_inner()));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::{Arc, mpsc};
    use std::time::Duration;

    #[test]
    fn cancellation_fences_the_last_commit_before_reusing_flow() {
        let gate = Arc::new(OutputFence::default());
        let stop = Arc::new(AtomicBool::new(false));
        let (entered_tx, entered_rx) = mpsc::channel();
        let (release_tx, release_rx) = mpsc::channel();
        let old = { let gate=gate.clone(); let stop=stop.clone(); std::thread::spawn(move || {
            let _commit=gate.enter(&stop).unwrap(); entered_tx.send(()).unwrap();
            release_rx.recv().unwrap(); // Final send or rollback is still in progress.
        }) };
        entered_rx.recv_timeout(Duration::from_secs(2)).unwrap();
        stop.store(true, Ordering::Release);
        let (fenced_tx, fenced_rx) = mpsc::channel();
        let fence = { let gate=gate.clone(); std::thread::spawn(move || { gate.wait(); fenced_tx.send(()).unwrap(); }) };
        assert!(fenced_rx.try_recv().is_err());
        release_tx.send(()).unwrap(); fenced_rx.recv_timeout(Duration::from_secs(2)).unwrap();
        assert!(gate.enter(&stop).is_none(), "retired producer could modify the new flow");
        old.join().unwrap(); fence.join().unwrap();
    }

    #[test]
    fn gpu_destruction_does_not_hold_the_publication_fence() {
        let gate = Arc::new(OutputFence::default());
        let stop = Arc::new(AtomicBool::new(false));
        let (quiesced_tx, quiesced_rx) = mpsc::channel();
        let (cleanup_tx, cleanup_rx) = mpsc::channel();
        let old = { let gate=gate.clone(); let stop=stop.clone(); std::thread::spawn(move || {
            { let _commit=gate.enter(&stop).unwrap(); }
            quiesced_tx.send(()).unwrap(); cleanup_rx.recv().unwrap(); // Slow MFT shutdown.
        }) };
        quiesced_rx.recv_timeout(Duration::from_secs(2)).unwrap();
        stop.store(true, Ordering::Release); gate.wait();
        assert!(!old.is_finished(), "test failed to keep the old GPU teardown pending");
        let new=OutputFence::default(); assert!(new.enter(&AtomicBool::new(false)).is_some());
        assert!(gate.enter(&stop).is_none());
        cleanup_tx.send(()).unwrap(); old.join().unwrap();
    }
}
