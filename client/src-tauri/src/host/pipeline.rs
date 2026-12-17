//! 编码管线（每个会话的每一路画面一个线程，见 `airhand_proto::session` 的"多屏"）：取最新帧 → 节流 → 在途控制 → 编码 → 发送。
//!
//! 低延迟的关键：
//! * 永远只编码**最新**的一帧，旧帧直接丢弃，不排队；
//! * 帧率按画面的时间戳节流（见 [`super::pace`]），处理花的时间不会累积成延迟；
//! * 在途（已发送未确认）字节受限，网络变慢时编码器等待而不是把数据堆进缓冲区；
//! * 码率按网络上的排队和带宽估计每帧调整（见 [`airhand_link::flow`]）；
//! * 每一帧参考哪一帧写进画面包头；控制端等不到帧时，编码器支持长期参考帧就从控制端有的那一帧恢复（参考帧失效），
//!   不支持就编关键帧（见 [`airhand_link::refs`]）。
//!
//! 画面停下来之后补画质：画面大面积变化（切换窗口、滚动）时，码率控制只能给这一帧分到大约一帧的码率，
//! 文字是糊的；采集只在画面变化时才有新帧，不补的话控制端就一直停在这一帧上。把最后一帧再编几次，
//! 编码器只需要补残差，几帧之内就接近原画（实测 VideoToolbox H.264、4 Mbps、2880×1800 缩到 1080p 的文字：
//! 42 dB → 58 dB，补的几帧一共约 40 KB）。编码器偶尔丢掉的帧（返回空）也靠这一步补发。

use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock, Weak};
use std::time::{Duration, Instant};

use airhand_link::flow::Flow;
use airhand_link::host::{Outbox, SendError};
use airhand_link::refs::Plan;
use airhand_proto::media::{self, VideoHeader};
use airhand_proto::session::{HostMsg, Notice, QualitySettings};
use bytes::Bytes;
use tokio::sync::mpsc;
use tracing::{info, warn};

use super::capture::{self, Frame};
use super::cursor::{Reported, SharedCursor};
use super::encoder::{Encoder, LtrControl};
use super::pace::Pacer;

#[cfg(windows)]
#[path = "pipeline_diagnostics.rs"]
mod diagnostics;

#[cfg(windows)]
pub(super) use diagnostics::start as start_diagnostics;
#[cfg(windows)]
pub(super) use diagnostics::{enabled as diagnostics_enabled, set_enabled as set_diagnostics};

/// 画面停下来之后，同一帧最多再编这么多次
const REFINE_FRAMES: u8 = 8;
/// 画面静止这么久之后才开始补：画面还在连续变化（打字、播放）时不和新画面抢编码器
const REFINE_AFTER: Duration = Duration::from_millis(200);
/// 补的这一帧不到这么大，说明已经没什么可补的了
const REFINE_DONE_BYTES: usize = 512;

pub struct Pipeline {
    ctrl: Arc<Ctrl>,
    thread: Option<std::thread::JoinHandle<()>>,
}

struct Ctrl {
    #[cfg(windows)]
    output: super::pipeline_output::OutputFence,
    #[cfg(windows)]
    diagnostics: OnceLock<diagnostics::Progress>,
    #[cfg(windows)]
    diagnostic_stream: u8,
    #[cfg(windows)]
    diagnostic_display: u8,
    settings: Mutex<(QualitySettings, Option<u8>)>,
    settings_ver: AtomicU64,
    capture_slot: Mutex<Weak<capture::FrameSlot>>,
    force_key: AtomicBool,
    /// 最近提交发送的关键帧和时间，用于合并短时间内重复的请求。
    last_key: Mutex<Option<(u32, Instant)>>,
    stop: AtomicBool,
    flow: Arc<Flow>,
    /// 会话的光标（整个会话一份，几路画面谁报的算数见 [`SharedCursor`]）
    cursor: Arc<Mutex<SharedCursor>>,
}

/// 一路画面的编码管线要的东西
pub struct Config {
    /// 第几路画面（写进画面包头和编码器信息）
    pub stream: u8,
    /// 看哪个显示器
    pub display: u8,
    /// 这一路的画质（短边上限已经和这一路按显示的大小要的取了较严的）
    pub settings: QualitySettings,
    /// Limit capture and encoding cadence for a background stream.
    pub max_fps: Option<u8>,
    /// 这一路画面的发送队列
    pub video: mpsc::Sender<Bytes>,
    /// 控制消息（编码器、采集失败和光标状态走控制通道，光标图像走大块通道：形状图像有几十 KB，不能挡控制消息）
    pub out: Outbox,
    /// 这一路的在途控制和码率（会话一开始就建好，换显示器时接着用）
    pub flow: Arc<Flow>,
    pub cursor: Arc<Mutex<SharedCursor>>,
}

impl Pipeline {
    pub fn start(config: Config) -> Self {
        let Config {
            stream,
            display,
            settings,
            max_fps,
            video,
            out,
            flow,
            cursor,
        } = config;
        #[cfg(windows)]
        let diagnostics = {
            let diagnostics = OnceLock::new();
            if let Some(progress) = diagnostics::progress(stream, display) {
                let _ = diagnostics.set(progress);
            }
            diagnostics
        };
        let ctrl = Arc::new(Ctrl {
            #[cfg(windows)]
            output: Default::default(),
            #[cfg(windows)]
            diagnostics,
            #[cfg(windows)]
            diagnostic_stream: stream,
            #[cfg(windows)]
            diagnostic_display: display,
            settings: Mutex::new((settings, max_fps)),
            settings_ver: AtomicU64::new(0),
            capture_slot: Mutex::new(Weak::new()),
            force_key: AtomicBool::new(true),
            last_key: Mutex::new(None),
            stop: AtomicBool::new(false),
            flow,
            cursor,
        });
        #[cfg(windows)]
        diagnostics::register(&ctrl);
        let c = ctrl.clone();
        let thread = std::thread::Builder::new()
            .name(format!("airhand-encoder-{stream}"))
            .spawn(move || {
                run(
                    c,
                    stream,
                    display,
                    video,
                    out,
                    capture::subscribe,
                    Encoder::new,
                )
            })
            .expect("spawn encoder");
        Self {
            ctrl,
            thread: Some(thread),
        }
    }

    pub fn update_settings(&self, settings: QualitySettings, max_fps: Option<u8>) {
        {
            let mut current = self.ctrl.settings.lock().unwrap();
            *current = (settings, max_fps);
            self.ctrl.settings_ver.fetch_add(1, Ordering::Release);
        }
        self.ctrl.wake_encoder();
    }

    /// 要一个关键帧。`after`：控制端收到的最后一帧。在那之后发过的关键帧只在短时间内视为还在路上。
    /// 解码出错、换路缺了帧、界面切回来各自会要，一个往返里的几次请求只编一个；`None`：一定要编
    pub fn request_keyframe(&self, after: Option<u32>) {
        if let Some(after) = after
            && let Some((sent, sent_at)) = *self.ctrl.last_key.lock().unwrap()
            && sent.wrapping_sub(after) as i32 > 0
            && sent_at.elapsed() < airhand_link::refs::recover_wait(0.0)
        {
            return;
        }
        #[cfg(windows)]
        if diagnostics::active()
            && let Some(progress) = self.ctrl.diagnostics.get()
        {
            progress.key_requested();
        }
        self.ctrl.force_key.store(true, Ordering::Release);
        self.ctrl.wake_encoder();
    }

    /// Join off the async worker before replacing a pipeline: old encoded frames
    /// must not interleave with the new encoder's keyframe.
    pub async fn stop(mut self) {
        self.ctrl.stop.store(true, Ordering::Release);
        self.ctrl.wake_encoder();
        self.ctrl.flow.wake();
        if let Some(thread) = self.thread.take() {
            let _ = tokio::task::spawn_blocking(move || thread.join()).await;
        }
    }

    /// Stop publishing before the next Windows display takes over the flow,
    /// then join/destroy the old encoder independently of new-screen startup.
    /// The caller bounds retirements per stream and joins them on session exit.
    #[cfg(windows)]
    pub fn retire(
        mut self,
    ) -> (
        tokio::sync::oneshot::Receiver<()>,
        tokio::task::JoinHandle<()>,
    ) {
        self.ctrl.stop.store(true, Ordering::Release);
        self.ctrl.wake_encoder();
        self.ctrl.flow.wake();
        let ctrl = self.ctrl.clone();
        let thread = self.thread.take();
        let (ready, fenced) = tokio::sync::oneshot::channel();
        let join = tokio::task::spawn_blocking(move || {
            ctrl.output.wait();
            let _ = ready.send(());
            if let Some(thread) = thread {
                let _ = thread.join();
            }
        });
        (fenced, join)
    }
}

impl Drop for Pipeline {
    fn drop(&mut self) {
        self.ctrl.stop.store(true, Ordering::Release);
        self.ctrl.wake_encoder();
        self.ctrl.flow.wake();
    }
}

impl Ctrl {
    fn wake_encoder(&self) {
        if let Some(slot) = self.capture_slot.lock().unwrap().upgrade() {
            slot.wake();
        }
    }

    fn settings_changed(&self, version: u64) -> bool {
        self.settings_ver.load(Ordering::Acquire) != version
    }
}

// ───────────────────────────── 编码线程 ─────────────────────────────

fn send_cancellable(out: &mpsc::Sender<Bytes>, stop: &AtomicBool, mut bytes: Bytes) -> bool {
    loop {
        if stop.load(Ordering::Acquire) {
            return false;
        }
        match out.try_send(bytes) {
            Ok(()) => return true,
            Err(mpsc::error::TrySendError::Closed(_)) => return false,
            Err(mpsc::error::TrySendError::Full(b)) => {
                bytes = b;
                std::thread::sleep(Duration::from_millis(5));
            }
        }
    }
}

/// 发一条控制消息；控制通道排满了（网络跟不上）就等着，直到管线被停下
fn send_msg_cancellable(out: &Outbox, stop: &AtomicBool, msg: &HostMsg) -> bool {
    let msg = Outbox::encode(msg);
    loop {
        if stop.load(Ordering::Acquire) {
            return false;
        }
        match out.send_encoded(msg.clone()) {
            Ok(()) => return true,
            Err(SendError::Closed | SendError::TooLarge) => return false,
            Err(SendError::Full) => std::thread::sleep(Duration::from_millis(5)),
        }
    }
}

/// 关掉编码器。卡住了的硬件编码器关掉时可能要等一会儿（这期间这一路画面停着）：太久的记一笔
fn drop_encoder(enc: &mut Option<Encoder>) {
    let started = Instant::now();
    *enc = None;
    let took = started.elapsed();
    if took > Duration::from_millis(500) {
        warn!(
            took_ms = took.as_millis() as u64,
            "closing the encoder took long"
        );
    }
}

fn run(
    ctrl: Arc<Ctrl>,
    stream: u8,
    screen: u8,
    video: mpsc::Sender<Bytes>,
    out: Outbox,
    subscribe: impl Fn(u8, u8, u16, bool) -> capture::Subscription,
    create_encoder: impl Fn(&Frame, &QualitySettings, u32, bool, bool) -> anyhow::Result<Encoder>,
) {
    macro_rules! diag {
        ($method:ident($($args:expr),*)) => {
            #[cfg(windows)]
            if diagnostics::active()
                && let Some(progress) = ctrl.diagnostics.get()
            {
                progress.$method($($args),*);
            }
        };
    }
    #[cfg(windows)]
    let _record_stop = diagnostics::RecordStop(&ctrl.diagnostics);

    capture::raise_priority();
    let mut ver = ctrl.settings_ver.load(Ordering::Acquire);
    let (mut settings, mut max_fps) = *ctrl.settings.lock().unwrap();
    let mut pacing_fps = max_fps.map_or(settings.fps, |cap| settings.fps.min(cap));
    // 控制端的游戏模式要光标画进画面：读带光标的那一路（见 capture 的"带光标的画面"）
    let mut draw = settings.draw_cursor;
    diag!(set_drawn(draw));
    diag!(set_stage(diagnostics::Stage::Subscribe));
    let mut sub = subscribe(screen, pacing_fps, settings.max_short, draw);
    *ctrl.capture_slot.lock().unwrap() = sub.weak_slot();
    let mut enc: Option<Encoder> = None;
    // 硬件编码器连续失败时改用软件编码；GPU 零拷贝连续失败时硬件编码器改用内存里的画面
    let mut hw_failures = 0u32;
    let mut gpu_failures = 0u32;
    let (mut frame_seq, mut cursor_seq, mut shape_seq) = (0u64, 0u64, 0u64);
    let mut capture_generation = 0;
    // 光标有变化还没发出去（大块通道的队列满了）：下一轮再发最新的
    let mut cursor_pending = false;
    let mut last_frame: Option<Arc<Frame>> = None;
    let mut pacer = Pacer::new(pacing_fps);
    // 本路编码器在实际采样窗口内输出的帧数和纯视频字节。
    let mut encoded_frames = 0u64;
    let mut encoded_bytes = 0u64;
    let mut rate_logged = Instant::now();
    // 码率估计属于会话（换显示器重建管线时接着用），画质设置里的码率是上限
    {
        #[cfg(windows)]
        let Some(_publish) = ctrl.output.enter(&ctrl.stop) else {
            return;
        };
        ctrl.flow
            .set_target(settings.bitrate_kbps, settings.adaptive);
    }
    let mut reported_error: Option<String> = None;
    // 补画质：还要补几次、最早什么时候补
    let mut refine_left = 0u8;
    let mut refine_due = Instant::now();
    info!(
        stream,
        screen,
        ?settings,
        pacing_fps,
        background = max_fps.is_some(),
        "encoding pipeline started"
    );

    // 控制通道的队列满了（网络跟不上）就等着，直到管线被停下
    let send = |msg: &HostMsg| {
        diag!(set_stage(diagnostics::Stage::SendControl));
        #[cfg(windows)]
        let Some(_publish) = ctrl.output.enter(&ctrl.stop) else {
            return false;
        };
        send_msg_cancellable(&out, &ctrl.stop, msg)
    };
    let notice = |n: Notice| send(&HostMsg::Notice(Some(n)));

    'encode: while !ctrl.stop.load(Ordering::Acquire) {
        let v = ctrl.settings_ver.load(Ordering::Acquire);
        if v != ver {
            ver = v;
            let prev_short = settings.max_short;
            let previous_bitrate = settings.bitrate_kbps;
            let previous_cap = max_fps;
            (settings, max_fps) = *ctrl.settings.lock().unwrap();
            pacing_fps = max_fps.map_or(settings.fps, |cap| settings.fps.min(cap));
            if previous_cap.is_some() && max_fps.is_none() {
                pacer.reset();
                ctrl.force_key.store(true, Ordering::Release);
            }
            if previous_cap != max_fps || previous_bitrate != settings.bitrate_kbps {
                encoded_frames = 0;
                encoded_bytes = 0;
                rate_logged = Instant::now();
            }
            if max_fps.is_some() {
                refine_left = 0;
            }
            // 只有 macOS 在采集时缩放，其余平台改分辨率不用换采集
            let resized = cfg!(target_os = "macos") && settings.max_short != prev_short;
            if resized || settings.draw_cursor != draw {
                // 换一路采集：强制编一个关键帧，保证控制端解码参考链在切换采集源后严格同步；
                // 未改尺寸时保留上一帧作兜底，防止静止桌面在等待新路首帧期间无法响应关键帧探测。
                info!(
                    max_short = settings.max_short,
                    draw = settings.draw_cursor,
                    "switching the capture"
                );
                ctrl.force_key.store(true, Ordering::Release);
                draw = settings.draw_cursor;
                diag!(set_drawn(draw));
                diag!(set_stage(diagnostics::Stage::Subscribe));
                sub = subscribe(screen, pacing_fps, settings.max_short, draw);
                *ctrl.capture_slot.lock().unwrap() = sub.weak_slot();
                (frame_seq, cursor_seq, shape_seq) = (0, 0, 0);
                if resized {
                    last_frame = None;
                }
                refine_left = 0;
            }
            sub.set_fps(pacing_fps);
            pacer.set_fps(pacing_fps);
            {
                #[cfg(windows)]
                let Some(_publish) = ctrl.output.enter(&ctrl.stop) else {
                    break;
                };
                ctrl.flow
                    .set_target(settings.bitrate_kbps, settings.adaptive);
            }
            if let Some(e) = &mut enc {
                // 需要重建编码器（例如换了编码格式）：用上一帧马上重建，画面静止时也立即生效，
                // 控制端也能马上收到新的 HostMsg::Encoder（界面上显示的是实际在用的格式）
                if let Some(f) = &last_frame
                    && !e.compatible(f, &settings)
                {
                    ctrl.force_key.store(true, Ordering::Release);
                } else {
                    e.set_bitrate(ctrl.flow.bitrate_kbps(), settings.bitrate_kbps);
                }
            }
            info!(
                stream,
                screen,
                ?settings,
                pacing_fps,
                "quality settings updated"
            );
        }

        let wait = if refine_left > 0 {
            refine_due
                .saturating_duration_since(Instant::now())
                .clamp(Duration::from_millis(1), Duration::from_millis(40))
        } else {
            Duration::from_millis(40)
        };
        let slot = sub.slot();
        let changed = || ctrl.stop.load(Ordering::Acquire) || ctrl.settings_changed(ver);
        diag!(set_stage(diagnostics::Stage::WaitCapture));
        let (fs, cs) = slot.wait_change(frame_seq, cursor_seq, wait, draw, || {
            changed() || (last_frame.is_some() && ctrl.force_key.load(Ordering::Acquire))
        });
        if changed() {
            continue;
        }

        // 光标变化：可见性和形状引用走控制通道（只留最新值）；控制端还没有的形状（动画光标第一次转到的帧）
        // 先把图像排进大块通道，和剪贴板共用：队列满了不等，下一轮再发最新形状（见 CursorCache）。
        // 同时看好几个显示器时只听光标所在的那一路（见 SharedCursor）
        if cs > cursor_seq {
            cursor_seq = cs;
            cursor_pending = true;
        }
        if cursor_pending {
            let c = slot.cursor();
            let shape = match &c.shape {
                Some(s) if c.shape_seq > shape_seq => Some(s.as_ref()),
                _ => None,
            };
            let reported = {
                #[cfg(windows)]
                let Some(_publish) = ctrl.output.enter(&ctrl.stop) else {
                    break;
                };
                ctrl.cursor
                    .lock()
                    .unwrap()
                    .report(stream, c.here, &out, c.visibility, shape)
            };
            match reported {
                Ok(Reported::Sent) => {
                    shape_seq = c.shape_seq;
                    cursor_pending = false;
                }
                // 不归这一路管：之后归它管的时候形状要重发一遍（别的一路可能换过形状）
                Ok(Reported::Ignored) => {
                    shape_seq = 0;
                    cursor_pending = false;
                }
                Err(e) => {
                    // 没发出去的图像由 CursorCache 忘掉；可见性已经独立发送。
                    if matches!(e, SendError::Closed | SendError::TooLarge) {
                        break;
                    }
                }
            }
        }

        let force = ctrl.force_key.load(Ordering::Acquire);
        if fs <= frame_seq {
            if let Some(err) = slot.error()
                && reported_error.as_ref() != Some(&err)
            {
                if !notice(Notice::CaptureFailed {
                    detail: err.clone(),
                }) {
                    break;
                }
                reported_error = Some(err);
            }
            // 画面静止但控制端需要关键帧（例如解码器重置）、等不到帧了要恢复，或者该补画质了：重新编码上一帧
            let refine = refine_left > 0 && Instant::now() >= refine_due;
            let recover = ctrl.flow.recovering();
            if !((force || refine || recover) && last_frame.is_some()) {
                continue;
            }
        } else if reported_error.take().is_some() {
            // 报告过采集失败，现在又有新画面了：让控制端撤下提示
            if !notice(Notice::CaptureRecovered) {
                break;
            }
        }

        // 帧率节流：按画面的时间戳排时间线（见 pace），不按上一帧编完的时刻
        // Promotion resets the pacer once. Force-key retries still honor it,
        // including when an asynchronous encoder has yet to return output.
        diag!(set_stage(diagnostics::Stage::Pacing));
        if max_fps.is_some() {
            let wait = pacer.wait_capped(Instant::now());
            if !wait.is_zero() {
                slot.wait_pacing(wait, changed);
            }
        } else {
            super::pace::sleep(pacer.wait(Instant::now()));
        }
        if changed() {
            continue;
        }
        // 在途控制：网络跟不上时在这里等待（期间新的画面会覆盖旧画面，不会排队）
        diag!(set_stage(diagnostics::Stage::WaitFlowWindow));
        while !ctrl
            .flow
            .wait_window(settings.fps, &ctrl.stop, Duration::from_millis(50))
        {
            if changed() {
                continue 'encode;
            }
        }
        if changed() {
            continue;
        }
        // 取等待期间到达的最新一帧；没有的话重新编码上一帧（关键帧、补画质）
        let (frame, fresh, restarted) = match slot.for_encoder(frame_seq, draw) {
            Some((s, f, generation)) => {
                diag!(consumed(s));
                frame_seq = s;
                let restarted = generation != capture_generation;
                capture_generation = generation;
                (f, true, restarted)
            }
            None => match &last_frame {
                Some(f) => (f.clone(), false, false),
                None => continue,
            },
        };
        let started = Instant::now();
        pacer.done(if fresh && max_fps.is_none() {
            frame.captured
        } else {
            started
        });

        let mut force = ctrl.force_key.swap(false, Ordering::AcqRel);
        force |= restarted;
        if !enc
            .as_ref()
            .is_some_and(|e| e.compatible(&frame, &settings))
        {
            diag!(set_stage(diagnostics::Stage::CreateEncoder));
            #[cfg(windows)]
            if enc.is_some() {
                diag!(encoder_restarted());
            }
            drop_encoder(&mut enc);
            match create_encoder(
                &frame,
                &settings,
                ctrl.flow.bitrate_kbps(),
                hw_failures < 3,
                gpu_failures < 2,
            ) {
                Ok(e) => {
                    let mut info = e.info().clone();
                    info.stream = stream;
                    if !send(&HostMsg::Encoder(info)) {
                        break;
                    }
                    enc = Some(e);
                    force = true;
                }
                Err(e) => {
                    diag!(encode_failed());
                    warn!("can't create the encoder: {e:#}");
                    // We already consumed this capture sequence. A static desktop
                    // may not publish another frame before the retry.
                    last_frame = Some(frame);
                    ctrl.force_key.store(true, Ordering::Release);
                    std::thread::sleep(Duration::from_millis(500));
                    continue;
                }
            }
        }
        let e = enc.as_mut().unwrap();
        diag!(set_stage(diagnostics::Stage::ConfigureEncoder));
        // 不自适应时就是画质设置里的码率；编码器自己会跳过没变的。峰值以画质设置里的码率为上限
        e.set_bitrate(ctrl.flow.bitrate_kbps(), settings.bitrate_kbps);
        diag!(bitrate(
            settings.bitrate_kbps,
            ctrl.flow.bitrate_kbps(),
            settings.adaptive
        ));
        // 参考帧：控制端等不到帧时从它有的长期参考帧恢复（做不到就编关键帧），平时隔一阵标一个长期参考帧
        let plan = {
            #[cfg(windows)]
            let Some(_publish) = ctrl.output.enter(&ctrl.stop) else {
                break;
            };
            ctrl.flow.plan(e.ltr_slots())
        };
        force |= plan.key;
        let plan = if force {
            Plan {
                key: true,
                ..Plan::default()
            }
        } else {
            if plan.mark.is_some() || plan.recover.is_some() {
                e.set_ltr(LtrControl {
                    mark: plan.mark,
                    recover: plan.recover,
                });
            }
            plan
        };

        // 新画面、关键帧之后从头开始补；补的帧本身只减次数
        if max_fps.is_some() {
            refine_left = 0;
        } else if fresh || force {
            refine_left = REFINE_FRAMES;
            refine_due = started + REFINE_AFTER;
        } else {
            refine_left = refine_left.saturating_sub(1);
        }
        diag!(encoding(force));
        match e.encode(&frame, force) {
            Ok(Some(ef)) => {
                diag!(encoded(ef.key));
                if ctrl.stop.load(Ordering::Acquire) {
                    break;
                }
                let size = media::HEADER_LEN + ef.data.len();
                encoded_frames += 1;
                encoded_bytes += ef.data.len() as u64;
                if size > media::MAX_VIDEO_PACKET {
                    notice(Notice::CaptureFailed {
                        detail: "encoded frame exceeds the video budget".into(),
                    });
                    break;
                }
                diag!(set_stage(diagnostics::Stage::WaitFlowRoom));
                while !ctrl
                    .flow
                    .wait_room(size, &ctrl.stop, Duration::from_millis(50))
                {
                    if ctrl.stop.load(Ordering::Acquire) {
                        return;
                    }
                }
                // Fence the entire commit/send/rollback. A retired producer
                // must never roll back bytes belonging to the new pipeline.
                #[cfg(windows)]
                let Some(_publish) = ctrl.output.enter(&ctrl.stop) else {
                    break;
                };
                let (seq, reference) = ctrl.flow.sent_frame(size, ef.key, plan, ef.ltr);
                if ef.key {
                    *ctrl.last_key.lock().unwrap() = Some((seq, Instant::now()));
                }
                let info = e.info();
                let len = ef.data.len();
                if !fresh && !force && len < REFINE_DONE_BYTES {
                    refine_left = 0;
                }
                let header = VideoHeader {
                    seq,
                    stream,
                    key: ef.key,
                    codec: info.codec,
                    width: info.width as u16,
                    height: info.height as u16,
                    // 重新编码的上一帧就是现在的画面（画面一直没变），采集时间记为现在：
                    // 控制端按采集时间做音画同步，用旧的时间会以为这一帧严重滞后，让声音跟着多等
                    capture_us: super::clock::us(if fresh { frame.captured } else { started }),
                    reference,
                };
                let packet = Bytes::from(media::frame(&header.encode(), &[&ef.data]));
                diag!(set_stage(diagnostics::Stage::EnqueueVideo));
                if !send_cancellable(&video, &ctrl.stop, packet) {
                    ctrl.flow.discard(seq);
                    break;
                }
                diag!(enqueued(seq, ef.key));
            }
            Ok(None) => {
                diag!(no_output());
                if force {
                    ctrl.force_key.store(true, Ordering::Release);
                }
            }
            Err(err) => {
                diag!(encode_failed());
                warn!(
                    gpu = e.uses_gpu(),
                    "encoding failed, recreating the encoder: {err:#}"
                );
                if e.uses_gpu() {
                    gpu_failures += 1;
                } else if e.info().hardware {
                    hw_failures += 1;
                }
                #[cfg(windows)]
                diag!(encoder_restarted());
                drop_encoder(&mut enc);
                ctrl.force_key.store(true, Ordering::Release);
            }
        }
        let now = Instant::now();
        if now.duration_since(rate_logged) >= Duration::from_secs(1) {
            let bytes = std::mem::take(&mut encoded_bytes);
            let frames = std::mem::take(&mut encoded_frames);
            let secs = now.duration_since(rate_logged).as_secs_f64().max(0.001);
            let encoder = enc
                .as_ref()
                .map(|e| e.info().name.clone())
                .unwrap_or_default();
            info!(
                stream,
                screen,
                stats_window_ms = secs * 1000.0,
                output_fps = frames as f64 / secs,
                pacing_fps,
                background = max_fps.is_some(),
                video_kbps = bytes as f64 * 8.0 / 1000.0 / secs,
                target_kbps = settings.bitrate_kbps,
                applied_kbps = ctrl.flow.bitrate_kbps(),
                adaptive = settings.adaptive,
                encoder = %encoder,
                "encoder video bitrate"
            );
            rate_logged = now;
        }
        last_frame = Some(frame);
    }
    info!(stream, screen, "encoding pipeline stopped");
}

#[cfg(all(windows, test))]
fn test_control_for_diagnostics() -> Arc<Ctrl> {
    let mut ctrl = tests::test_control(Some(3));
    let inner = Arc::get_mut(&mut ctrl).unwrap();
    let _ = inner.diagnostics.set(diagnostics::Progress::new(0, 0));
    ctrl
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicU32;

    pub(super) fn test_control(max_fps: Option<u8>) -> Arc<Ctrl> {
        Arc::new(Ctrl {
            #[cfg(windows)]
            output: Default::default(),
            #[cfg(windows)]
            diagnostics: OnceLock::new(),
            #[cfg(windows)]
            diagnostic_stream: 0,
            #[cfg(windows)]
            diagnostic_display: 0,
            settings: Mutex::new((QualitySettings::default(), max_fps)),
            settings_ver: AtomicU64::new(0),
            capture_slot: Mutex::new(Weak::new()),
            force_key: AtomicBool::new(true),
            last_key: Mutex::new(None),
            stop: AtomicBool::new(false),
            flow: Arc::default(),
            cursor: Arc::default(),
        })
    }

    #[cfg(windows)]
    #[tokio::test]
    #[ignore = "requires a hardware Media Foundation encoder"]
    async fn changing_bitrate_restarts_only_the_encoder_on_a_static_stream() {
        for codec in super::super::encoder::available_codecs() {
            let settings = QualitySettings {
                codec,
                bitrate_kbps: 8000,
                adaptive: false,
                ..Default::default()
            };
            let frame = Arc::new(Frame::from_pixels(
                640,
                360,
                [32, 96, 192, 255].repeat(640 * 360),
                Instant::now(),
            ));
            let (video, mut received) = mpsc::channel(4);
            let (out, _control, _bulk) = airhand_link::host::queue::channel();
            // A capped stream disables refinement, so only the original frame
            // and the two explicit bitrate changes can generate output.
            let ctrl = test_control(Some(30));
            ctrl.settings.lock().unwrap().0 = settings;
            let worker_ctrl = ctrl.clone();
            let (created, mut rates) = mpsc::unbounded_channel();
            let worker = std::thread::spawn(move || {
                run(
                    worker_ctrl,
                    0,
                    0,
                    video,
                    out,
                    |_, _, _, _| capture::Subscription::with_test_frame(frame.clone()),
                    |input, quality, bitrate, _, _| {
                        let encoder = Encoder::new(input, quality, bitrate, true, false)?;
                        assert!(encoder.info().hardware);
                        assert_eq!(encoder.info().codec, codec);
                        created.send((quality.bitrate_kbps, bitrate)).unwrap();
                        Ok(encoder)
                    },
                );
            });
            let pipeline = Pipeline {
                ctrl: ctrl.clone(),
                thread: Some(worker),
            };
            let result = tokio::time::timeout(Duration::from_secs(8), async {
                for (seq, kbps) in [(1, 8000), (2, 2000), (3, 6000)] {
                    let started = Instant::now();
                    if seq > 1 {
                        pipeline.update_settings(
                            QualitySettings {
                                bitrate_kbps: kbps,
                                ..settings
                            },
                            Some(30),
                        );
                    }
                    let packet = received.recv().await.unwrap();
                    let header = VideoHeader::decode_any(&packet[4..]).unwrap();
                    assert_eq!((header.seq, header.stream, header.key), (seq, 0, true));
                    assert_eq!(rates.try_recv().unwrap(), (kbps, kbps));
                    println!(
                        "{codec:?} seq {seq} key at {kbps} kbps in {:?}",
                        started.elapsed()
                    );
                    ctrl.flow.ack(header.seq, None);
                }
                pipeline.update_settings(
                    QualitySettings {
                        bitrate_kbps: 6000,
                        ..settings
                    },
                    Some(30),
                );
                assert!(
                    tokio::time::timeout(Duration::from_millis(150), received.recv())
                        .await
                        .is_err()
                );
                assert!(rates.try_recv().is_err());
            })
            .await;
            pipeline.stop().await;
            result.expect("no keyframe after live bitrate change");
        }
    }

    #[cfg(windows)]
    #[tokio::test]
    async fn a_stalled_wake_recovers_with_a_decodable_new_desktop_without_reconnecting() {
        use openh264::formats::YUVSource;
        let (video, mut received) = mpsc::channel(16);
        let (out, _control, _bulk) = airhand_link::host::queue::channel();
        let ctrl = test_control(None);
        let worker_ctrl = ctrl.clone();
        let start = Instant::now();
        let worker = std::thread::spawn(move || {
            run(
                worker_ctrl,
                0,
                0,
                video,
                out,
                |_, _, _, _| capture::Subscription::with_stalled_wake(),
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
            let mut first_at = None;
            while let Some(packet) = received.recv().await {
                let header = VideoHeader::decode_any(&packet[4..]).unwrap();
                ctrl.flow.ack(header.seq, None);
                if !header.key {
                    continue;
                }
                // 分别使用全新的解码器，第二张画面不能依赖旧桌面。
                let mut decoder = openh264::decoder::Decoder::new().unwrap();
                let frame = decoder
                    .decode(media::payload(&packet[4..]).unwrap())
                    .unwrap()
                    .unwrap();
                if let Some(first) = first_at {
                    return Some((first, start.elapsed(), frame.y()[0]));
                }
                assert!(frame.y()[0] < 32);
                first_at = Some(start.elapsed());
            }
            None
        })
        .await;
        pipeline.stop().await;
        let (first, recovered, luma) = result.expect("wake recovery timed out").unwrap();
        assert!(
            luma > 210,
            "the replacement IDR still showed the old desktop"
        );
        println!("first frame {first:?}, recovered frame {recovered:?}");
    }

    #[tokio::test]
    async fn a_static_first_frame_is_retried_after_initialization_failure_and_frame_loss() {
        let frame = Arc::new(Frame::from_pixels(
            64,
            64,
            vec![0; 64 * 64 * 4],
            Instant::now(),
        ));
        let (video, mut received) = mpsc::channel(2);
        let (out, _control, _bulk) = airhand_link::host::queue::channel();
        let ctrl = test_control(Some(3));
        let worker_ctrl = ctrl.clone();
        let worker = std::thread::spawn(move || {
            let attempts = AtomicU32::new(0);
            run(
                worker_ctrl,
                0,
                0,
                video,
                out,
                |_, _, _, _| capture::Subscription::with_test_frame(frame.clone()),
                |input, settings, bitrate, _, _| {
                    if attempts.fetch_add(1, Ordering::Relaxed) == 0 {
                        anyhow::bail!("injected transient encoder startup error");
                    }
                    Encoder::new(input, settings, bitrate, false, false)
                },
            );
            attempts.into_inner()
        });
        let pipeline = Pipeline {
            ctrl: ctrl.clone(),
            thread: None,
        };
        let first = tokio::time::timeout(Duration::from_secs(4), received.recv()).await;
        // The packet was queued but was lost before arriving at the controller.
        // Repeated requests are coalesced while it may still be in flight.
        pipeline.request_keyframe(Some(0));
        let coalesced = !ctrl.force_key.load(Ordering::Acquire);
        tokio::time::sleep(airhand_link::refs::recover_wait(0.0)).await;
        pipeline.request_keyframe(Some(0));
        let retry = tokio::time::timeout(Duration::from_secs(1), received.recv()).await;
        ctrl.stop.store(true, Ordering::Release);
        ctrl.wake_encoder();
        ctrl.flow.wake();
        let attempts = worker.join().unwrap();
        let packet = first
            .expect("static first frame timed out")
            .expect("encoder stopped");
        let header = VideoHeader::decode_any(&packet[4..]).unwrap();
        assert!(header.key);
        assert_eq!((header.seq, header.width, header.height), (1, 64, 64));
        assert_eq!(attempts, 2);
        assert!(
            coalesced,
            "an immediate duplicate request must not re-encode"
        );
        let packet = retry
            .expect("expired keyframe was not retried")
            .expect("encoder stopped");
        let header = VideoHeader::decode_any(&packet[4..]).unwrap();
        assert!(header.key);
        assert_eq!((header.seq, header.width, header.height), (2, 64, 64));
    }
    #[test]
    fn stopping_encoder_interrupts_a_full_output_queue() {
        let (tx, _rx) = mpsc::channel(1);
        tx.try_send(Bytes::from_static(b"old")).unwrap();
        let stop = Arc::new(AtomicBool::new(false));
        let flag = stop.clone();
        let thread =
            std::thread::spawn(move || send_cancellable(&tx, &flag, Bytes::from_static(b"new")));
        stop.store(true, Ordering::Release);
        assert!(!thread.join().unwrap());
    }

    /// 控制通道排满了：编码线程等着，直到有空位或者管线被停下；写任务不在了就不等了
    #[test]
    fn control_messages_wait_for_room_or_stop() {
        use airhand_link::host::queue;
        use airhand_proto::session::Notice;
        let (out, mut control, _bulk) = queue::channel();
        let n = HostMsg::Notice(Some(Notice::NoDisplays));
        while out.send(&n).is_ok() {}
        let stop = Arc::new(AtomicBool::new(false));
        let (o, s) = (out.clone(), stop.clone());
        let waiting = std::thread::spawn(move || send_msg_cancellable(&o, &s, &n));
        std::thread::sleep(Duration::from_millis(30));
        assert!(!waiting.is_finished());
        // 写任务发走了一条：放进去了
        assert!(control.try_recv().is_some());
        assert!(waiting.join().unwrap());

        let n = HostMsg::Notice(Some(Notice::NoDisplays));
        let (o, s) = (out.clone(), stop.clone());
        let waiting = std::thread::spawn(move || send_msg_cancellable(&o, &s, &n));
        std::thread::sleep(Duration::from_millis(30));
        stop.store(true, Ordering::Release);
        assert!(!waiting.join().unwrap());

        drop(control);
        stop.store(false, Ordering::Release);
        assert!(!send_msg_cancellable(&out, &stop, &HostMsg::Notice(None)));
    }
}
