//! 剪贴板双向同步（被控端与控制端共用）：文本、截图和复制的文件（文件粘贴时才传，见 `airhand_link::files`）。
//!
//! * 检测到变化后才读取内容：Windows 合并原生序号与剪贴板格式通知，Linux 用 XFIXES 的
//!   选择所有者变化通知，macOS 用 `NSPasteboard.changeCount`（都不需要读取内容，几乎零开销）；
//! * 记录"双方已一致"的内容哈希，抑制回声（A 写入 B → B 检测到变化 → 又发回 A）；
//! * 对方复制的文件由 [`crate::clipfiles`] 放进本机剪贴板；本机剪贴板里是自己放的那些时不算本机复制了文件；
//! * Windows 服务里的被控端（SYSTEM）通过用户托盘读取和写入文本/图像，并读取复制的文件
//!   （见 `winsvc::clip`），以便由用户进程触发截图程序的延迟渲染。

use std::hash::{Hash, Hasher};
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, OnceLock, Weak};
use std::time::{Duration, Instant};

use airhand_link::controller::Clip;
use airhand_link::files::RemoteOffer;
use airhand_proto::session::{MAX_CLIPBOARD_IMAGE, MAX_CLIPBOARD_TEXT};
use image::ImageEncoder;
use tracing::{debug, info, warn};

/// 轮询间隔（被控端与控制端相同）
pub const POLL: Duration = airhand_link::controller::CLIPBOARD_POLL;

pub fn changed() -> Option<Arc<tokio::sync::Notify>> {
    #[cfg(windows)]
    {
        Some(windows_watch::notify())
    }
    #[cfg(not(windows))]
    {
        None
    }
}

pub fn sequence() -> u32 {
    #[cfg(windows)]
    {
        windows_watch::sequence()
    }
    #[cfg(target_os = "linux")]
    {
        x11_watch::sequence()
    }
    #[cfg(target_os = "macos")]
    {
        objc2::rc::autoreleasepool(|_| {
            objc2_app_kit::NSPasteboard::generalPasteboard().changeCount() as u32
        })
    }
    #[cfg(not(any(windows, target_os = "linux", target_os = "macos")))]
    0
}

/// 在剪贴板对象上执行操作。
///
/// X11 的剪贴板内容由"所有者"进程提供，arboard 的最后一个实例释放后内容就没了，
/// 所以 Linux 上整个进程共用一个一直存活的实例；Windows 上每次新建即可。
fn with_clipboard<T>(
    f: impl FnOnce(&mut arboard::Clipboard) -> Result<T, arboard::Error>,
) -> Result<T, arboard::Error> {
    #[cfg(target_os = "linux")]
    {
        static SHARED: std::sync::Mutex<Option<arboard::Clipboard>> = std::sync::Mutex::new(None);
        let mut g = SHARED.lock().unwrap_or_else(|e| e.into_inner());
        if g.is_none() {
            *g = Some(arboard::Clipboard::new()?);
        }
        f(g.as_mut().expect("clipboard"))
    }
    #[cfg(not(target_os = "linux"))]
    {
        f(&mut arboard::Clipboard::new()?)
    }
}

pub fn get_text() -> Result<String, arboard::Error> {
    with_clipboard(|c| c.get_text())
}

pub fn set_text(text: &str) -> Result<(), arboard::Error> {
    with_clipboard(|c| c.set_text(text))
}

fn hash(s: &str) -> u64 {
    let mut h = std::collections::hash_map::DefaultHasher::new();
    s.hash(&mut h);
    // 0 保留为"未同步"
    h.finish() | 1
}

fn hash_rgba(width: usize, height: usize, rgba: &[u8]) -> u64 {
    let mut h = std::collections::hash_map::DefaultHasher::new();
    "rgba".hash(&mut h);
    width.hash(&mut h);
    height.hash(&mut h);
    rgba.len().hash(&mut h);
    if rgba.len() <= 256 * 1024 {
        rgba.hash(&mut h);
    } else {
        rgba[..1024].hash(&mut h);
        rgba[rgba.len() - 1024..].hash(&mut h);
        let step = (rgba.len() / 2048).max(16);
        let mut off = 1024usize;
        while off + 16 <= rgba.len() - 1024 {
            rgba[off..off + 16].hash(&mut h);
            off += step;
        }
    }
    h.finish() | 1
}

fn hash_clip(c: &Clip) -> u64 {
    match c {
        Clip::Text(t) => hash(t),
        Clip::Image(png) => {
            if let Some(img) = decode_image(png) {
                return hash_rgba(img.width, img.height, &img.bytes);
            }
            let mut h = std::collections::hash_map::DefaultHasher::new();
            "png".hash(&mut h);
            png.hash(&mut h);
            h.finish() | 1
        }
        Clip::Files(paths) => {
            let mut h = std::collections::hash_map::DefaultHasher::new();
            "files".hash(&mut h);
            paths.hash(&mut h);
            h.finish() | 1
        }
    }
}

/// 剪贴板里复制的文件（没有时为 `None`）。Windows 服务里的被控端请托盘以登录的用户的身份读（见模块说明）；
/// 没有托盘时自己读（多半读不到，反正也公告不了：本机的文件也要托盘读）
fn get_files() -> Result<Option<Vec<std::path::PathBuf>>, arboard::Error> {
    #[cfg(windows)]
    if crate::winsvc::is_agent()
        && let Some(files) = crate::winsvc::clip::copied_files()
    {
        return files;
    }
    local_files()
}

/// 托盘替服务里的被控端读：本机剪贴板里复制的文件，自己放进去的对方的文件不算（见模块说明）
#[cfg(windows)]
pub fn copied_files() -> Result<Option<Vec<std::path::PathBuf>>, arboard::Error> {
    if crate::clipfiles::is_ours() {
        return Ok(None);
    }
    local_files()
}

/// 本进程读剪贴板里复制的文件
fn local_files() -> Result<Option<Vec<std::path::PathBuf>>, arboard::Error> {
    match with_clipboard(|c| c.get().file_list()) {
        // 自己放进去的对方的文件（Linux：本程序挂的文件系统里的）不算本机复制的
        Ok(files)
            if !files.is_empty() && !files.iter().all(|f| crate::clipfiles::is_our_path(f)) =>
        {
            Ok(Some(files))
        }
        Ok(_) | Err(arboard::Error::ContentNotAvailable) => Ok(None),
        // 有的平台上剪贴板里不是文件时报的是别的错误：当作没有文件，接着读文本
        Err(arboard::Error::ConversionFailure) => Ok(None),
        Err(e) => Err(e),
    }
}

const MAX_IMAGE_SIDE: u32 = 8192;
const MAX_IMAGE_PIXELS: u64 = 16_777_216;

fn image_dimensions_allowed(width: u32, height: u32) -> bool {
    (1..=MAX_IMAGE_SIDE).contains(&width)
        && (1..=MAX_IMAGE_SIDE).contains(&height)
        && u64::from(width) * u64::from(height) <= MAX_IMAGE_PIXELS
}

fn encode_image(data: arboard::ImageData<'_>) -> Option<bytes::Bytes> {
    let width = u32::try_from(data.width).ok()?;
    let height = u32::try_from(data.height).ok()?;
    if !image_dimensions_allowed(width, height) || data.bytes.len() != data.width * data.height * 4
    {
        return None;
    }
    let mut png = Vec::new();
    image::codecs::png::PngEncoder::new(&mut png)
        .write_image(&data.bytes, width, height, image::ExtendedColorType::Rgba8)
        .ok()?;
    (png.len() <= MAX_CLIPBOARD_IMAGE).then(|| png.into())
}

pub(crate) fn decode_image(png: &[u8]) -> Option<arboard::ImageData<'static>> {
    if png.is_empty() || png.len() > MAX_CLIPBOARD_IMAGE {
        return None;
    }
    let reader = || {
        let mut reader =
            image::ImageReader::with_format(std::io::Cursor::new(png), image::ImageFormat::Png);
        let mut limits = image::Limits::default();
        limits.max_image_width = Some(MAX_IMAGE_SIDE);
        limits.max_image_height = Some(MAX_IMAGE_SIDE);
        limits.max_alloc = Some(128 * 1024 * 1024);
        reader.limits(limits);
        reader
    };
    let (width, height) = reader().into_dimensions().ok()?;
    if !image_dimensions_allowed(width, height) {
        return None;
    }
    let rgba = reader().decode().ok()?.into_rgba8();
    Some(arboard::ImageData {
        width: width as usize,
        height: height as usize,
        bytes: rgba.into_raw().into(),
    })
}

fn read_image() -> Result<Option<Clip>, arboard::Error> {
    #[cfg(windows)]
    {
        let report =
            windows_image::read().map_err(|description| arboard::Error::Unknown { description })?;
        if let Some(image) = report.image {
            if let Some(png) = image.png {
                return Ok(Some(Clip::Image(png)));
            }
            let png = encode_image(arboard::ImageData {
                width: image.width as usize,
                height: image.height as usize,
                bytes: image.rgba.into(),
            })
            .ok_or_else(|| arboard::Error::Unknown {
                description: "clipboard image exceeds the PNG transfer budget".into(),
            })?;
            return Ok(Some(Clip::Image(png)));
        }
        if report.attempts.is_empty() {
            return Ok(None);
        }
        return Err(arboard::Error::Unknown {
            description: report
                .attempts
                .into_iter()
                .map(|attempt| format!("{}: {}", attempt.name, attempt.result))
                .collect::<Vec<_>>()
                .join("; "),
        });
    }
    #[cfg(not(windows))]
    match with_clipboard(|c| c.get_image()) {
        Ok(data) => Ok(encode_image(data).map(Clip::Image)),
        Err(arboard::Error::ContentNotAvailable | arboard::Error::ConversionFailure) => Ok(None),
        Err(e) => Err(e),
    }
}

fn read_clip() -> Result<Option<Clip>, arboard::Error> {
    #[cfg(windows)]
    if crate::winsvc::is_agent()
        && let Some(result) = crate::winsvc::clip::read_clipboard()
    {
        return result;
    }
    read_local_clip()
}

/// 截图可能同时声明图片和空文本/描述文本；不能让文本占位吞掉图片。
pub(crate) fn read_local_clip() -> Result<Option<Clip>, arboard::Error> {
    if crate::clipfiles::is_ours() {
        return Ok(None);
    }
    for attempt in 0..3 {
        let read = read_formats(get_files, read_image, get_text);
        match read {
            Ok(c) => return Ok(c),
            Err(e) if attempt == 2 => return Err(e),
            // 其它程序正占用剪贴板，稍后重试；失败不能被缓存成这个序号没有内容。
            Err(_) => std::thread::sleep(Duration::from_millis(40)),
        }
    }
    unreachable!()
}

fn read_formats(
    files: impl FnOnce() -> Result<Option<Vec<std::path::PathBuf>>, arboard::Error>,
    image: impl FnOnce() -> Result<Option<Clip>, arboard::Error>,
    text: impl FnOnce() -> Result<String, arboard::Error>,
) -> Result<Option<Clip>, arboard::Error> {
    if let Some(files) = files()? {
        return Ok(Some(Clip::Files(files)));
    }
    if let Some(image) = image()? {
        return Ok(Some(image));
    }
    match text() {
        Ok(text) => Ok((!text.is_empty()).then_some(Clip::Text(text))),
        Err(arboard::Error::ContentNotAvailable | arboard::Error::ConversionFailure) => Ok(None),
        Err(error) => Err(error),
    }
}

fn write_text(t: &str) -> bool {
    for _ in 0..3 {
        if set_text(t).is_ok() {
            return true;
        }
        std::thread::sleep(Duration::from_millis(40));
    }
    false
}

// Return the hash of the representation our own reader will produce, including for foreign PNGs.
fn write_clip(clip: &Clip) -> Option<u64> {
    #[cfg(windows)]
    if crate::winsvc::is_agent()
        && let Some(result) = crate::winsvc::clip::write_clipboard(clip)
    {
        return result;
    }
    write_local_clip(clip)
}

pub(crate) fn write_local_clip(clip: &Clip) -> Option<u64> {
    match clip {
        Clip::Text(text) => write_text(text).then(|| hash(text)),
        Clip::Image(png) => {
            let image = decode_image(png)?;
            let h = hash_rgba(image.width, image.height, &image.bytes);
            for _ in 0..3 {
                let borrowed = arboard::ImageData {
                    width: image.width,
                    height: image.height,
                    bytes: std::borrow::Cow::Borrowed(image.bytes.as_ref()),
                };
                if with_clipboard(|c| c.set_image(borrowed)).is_ok() {
                    return Some(h);
                }
                std::thread::sleep(Duration::from_millis(40));
            }
            None
        }
        Clip::Files(_) => None,
    }
}

/// 整个进程只有一个写入任务。正在写一项时，其余更新只保留最新的一项；
/// 不让不同会话或连续更新创建无界的阻塞任务，也不让旧写入晚于新写入完成。
#[derive(Default)]
struct ClipboardWriter(Mutex<Writes>);

#[derive(Default)]
struct Writes {
    running: bool,
    pending: Option<Update>,
}

struct Update {
    clip: Clip,
    synced: Weak<AtomicU64>,
}

impl ClipboardWriter {
    fn busy(&self) -> bool {
        self.0.lock().unwrap().running
    }

    /// true 表示调用方需要启动唯一的写任务。
    fn push(&self, clip: Clip, synced: &Arc<AtomicU64>) -> bool {
        let mut state = self.0.lock().unwrap();
        state.pending = Some(Update {
            clip,
            synced: Arc::downgrade(synced),
        });
        !std::mem::replace(&mut state.running, true)
    }

    fn drain(&self, mut write: impl FnMut(&Clip) -> Option<u64>) {
        loop {
            let update = {
                let mut state = self.0.lock().unwrap();
                match state.pending.take() {
                    Some(update) => update,
                    None => {
                        state.running = false;
                        return;
                    }
                }
            };
            // 会话已经结束的、尚未开始的写入不再执行。
            let Some(synced) = update.synced.upgrade() else {
                continue;
            };
            if let Some(hash) = write(&update.clip) {
                synced.store(hash, Ordering::Release);
            } else {
                tracing::debug!("writing the clipboard failed");
            }
        }
    }
}

fn writer() -> &'static Arc<ClipboardWriter> {
    static WRITER: OnceLock<Arc<ClipboardWriter>> = OnceLock::new();
    WRITER.get_or_init(Arc::default)
}

/// 一次读取这么久还没返回算慢。剪贴板里的内容可能要复制它的程序现做（延迟渲染），内容大（Excel 里一大片）、
/// 要经网络现取（远程桌面、虚拟机）时要好几秒，那个程序不响应时要等到系统放弃（Windows 最多 30 秒）。
/// 读的还是剪贴板里现在的内容就一直等：晚到的照样同步；剪贴板已经换了内容的就不再等它，读新的
const READ_TIMEOUT: Duration = Duration::from_secs(5);
/// 同时在跑的读取最多这么多个，包括不再等的、还卡着的：卡住的线程收不回来，不能每次都开新的
const MAX_READS: usize = 3;
/// 连续读失败这么多次（约 3 秒）才记警告：别的程序偶尔正开着剪贴板，下一次就好了
const FAILURES_TO_WARN: u32 = 10;
// A screenshot provider can announce formats before its image is ready, without
// another sequence change. An empty read is a transient result, not a tombstone.
const EMPTY_RETRY: Duration = Duration::from_millis(500);

/// 只等一个读取的结果。所有会话共享按剪贴板序号缓存的结果；
/// poll 只取已经完成的结果，慢的系统调用不能暂停会话或堆积阻塞任务。
/// 读的是剪贴板里现在的内容时一直等它（慢也不丢）；剪贴板换了内容、在等的读取 [`READ_TIMEOUT`] 还没返回，
/// 就不再等它，读新的（不然新内容要等旧的读完才同步得出去）。卡着没返回的读取最多留 [`MAX_READS`] 个。
#[derive(Default)]
struct ClipboardReader(Mutex<Reads>);

type ReadResult = Result<Option<Arc<Clip>>, arboard::Error>;

#[derive(Default)]
struct Reads {
    latest: Option<(u32, Option<Arc<Clip>>)>,
    retry_at: Option<Instant>,
    pending: Option<Pending>,
    /// 在跑的读取，包括不再等的、还没返回的
    running: Arc<AtomicUsize>,
    /// 连续读失败的次数
    failures: u32,
    /// 卡着的读取占满了名额，在等它们返回（只记一次日志）
    saturated: bool,
}

/// 正在等结果的读取
struct Pending {
    seq: u32,
    started: Instant,
    rx: tokio::sync::oneshot::Receiver<ReadResult>,
    /// 已经记过"读得慢"的日志
    slow: bool,
}

/// 在跑的一个读取：读完（或者读取 panic）时从计数里减掉
struct Running(Arc<AtomicUsize>);

impl Running {
    fn start(count: &Arc<AtomicUsize>) -> Self {
        count.fetch_add(1, Ordering::AcqRel);
        Self(count.clone())
    }
}

impl Drop for Running {
    fn drop(&mut self) {
        self.0.fetch_sub(1, Ordering::AcqRel);
    }
}

impl ClipboardReader {
    fn poll(
        &self,
        seq: u32,
        now: Instant,
        read: impl FnOnce() -> Result<Option<Clip>, arboard::Error> + Send + 'static,
    ) -> Option<Option<Arc<Clip>>> {
        use tokio::sync::oneshot::error::TryRecvError;

        let mut guard = self.0.lock().unwrap();
        let state = &mut *guard;
        if let Some(p) = &mut state.pending {
            match p.rx.try_recv() {
                Ok(Ok(clip)) => {
                    if state.failures >= FAILURES_TO_WARN {
                        info!("reading the clipboard works again");
                    }
                    state.failures = 0;
                    state.retry_at = clip.is_none().then_some(now + EMPTY_RETRY);
                    state.latest = Some((p.seq, clip));
                    state.pending = None;
                }
                // 下一次 poll 重读
                Ok(Err(e)) => {
                    state.failures += 1;
                    if state.failures == FAILURES_TO_WARN {
                        warn!("reading the clipboard keeps failing: {e}");
                    } else {
                        debug!("reading the clipboard failed: {e}");
                    }
                    state.pending = None;
                }
                Err(TryRecvError::Closed) => {
                    warn!("reading the clipboard panicked");
                    state.pending = None;
                }
                Err(TryRecvError::Empty)
                    if now.saturating_duration_since(p.started) < READ_TIMEOUT => {}
                // 剪贴板已经换了内容：不再等旧的（线程收不回来，还算在 running 里），读新的
                Err(TryRecvError::Empty) if p.seq != seq => {
                    warn!(
                        seq = p.seq,
                        "reading the clipboard got no answer in {READ_TIMEOUT:?} and the content has \
                         changed since, reading the new content instead"
                    );
                    state.pending = None;
                }
                // 读的还是现在的内容：接着等，晚到的照样同步
                Err(TryRecvError::Empty) => {
                    if !std::mem::replace(&mut p.slow, true) {
                        warn!(
                            seq = p.seq,
                            "reading the clipboard got no answer in {READ_TIMEOUT:?}, still waiting \
                             (the program that copied it may be slow or not responding)"
                        );
                    }
                }
            }
        }
        if let Some((at, clip)) = &state.latest
            && *at == seq
            && (clip.is_some() || state.retry_at.is_some_and(|after| now < after))
        {
            return Some(clip.clone());
        }
        if state.pending.is_none() {
            if state.running.load(Ordering::Acquire) >= MAX_READS {
                if !std::mem::replace(&mut state.saturated, true) {
                    warn!(
                        "{MAX_READS} clipboard reads are stuck, waiting for one of them to return"
                    );
                }
                return None;
            }
            state.saturated = false;
            let (tx, rx) = tokio::sync::oneshot::channel();
            state.pending = Some(Pending {
                seq,
                started: now,
                rx,
                slow: false,
            });
            let running = Running::start(&state.running);
            tokio::task::spawn_blocking(move || {
                let started = Instant::now();
                let clip = read().map(|clip| {
                    clip.filter(|c| match c {
                        Clip::Text(t) => !t.is_empty() && t.len() <= MAX_CLIPBOARD_TEXT,
                        Clip::Image(png) => !png.is_empty() && png.len() <= MAX_CLIPBOARD_IMAGE,
                        Clip::Files(f) => !f.is_empty(),
                    })
                    .map(Arc::new)
                });
                drop(running);
                let took = started.elapsed();
                if took >= READ_TIMEOUT {
                    info!(?took, "a slow clipboard read returned");
                }
                let _ = tx.send(clip);
            });
        }
        None
    }
}

fn reader() -> &'static ClipboardReader {
    static READER: OnceLock<ClipboardReader> = OnceLock::new();
    READER.get_or_init(ClipboardReader::default)
}

/// 单个会话的同步状态。
pub struct ClipSync {
    last_seq: u32,
    synced: Arc<AtomicU64>,
    /// 最近放进本机剪贴板的对方的文件：会话结束时还在剪贴板里的话拿掉
    applied: Mutex<Option<RemoteOffer>>,
}

impl ClipSync {
    pub fn new() -> Self {
        // 从"当前状态"开始，只同步之后的变化
        Self {
            last_seq: sequence(),
            synced: Arc::new(AtomicU64::new(0)),
            applied: Mutex::new(None),
        }
    }

    /// 本机剪贴板有新内容（文本、复制的文件，且不是对端刚写入的）时返回它。
    pub fn poll(&mut self) -> Option<Clip> {
        // 写入过程中不读取中间状态，否则 A、B 连续更新时会把短暂的 A 当成本机变化回传。
        if writer().busy() {
            return None;
        }
        let seq = sequence();
        if seq == self.last_seq {
            return None;
        }
        let clip = reader().poll(seq, Instant::now(), read_clip)?;
        if writer().busy() || sequence() != seq {
            return None;
        }
        let clip = clip?;
        self.last_seq = seq;
        let h = hash_clip(&clip);
        if self.synced.swap(h, Ordering::AcqRel) == h {
            return None;
        }
        Some((*clip).clone())
    }

    /// 对方复制了文件：放进本机剪贴板（粘贴时才传，见 [`crate::clipfiles`]）
    pub fn apply_files(&self, offer: RemoteOffer) {
        // 之后本机再复制同样的东西也要同步过去
        self.synced.store(0, Ordering::Release);
        *self.applied.lock().unwrap() = Some(offer.clone());
        crate::clipfiles::apply(offer);
    }

    /// 串行写入对端的最新文本。只有写入成功才更新同步哈希；写入期间 poll 不回传中间状态。
    pub fn apply(&self, text: String) {
        if text.len() > MAX_CLIPBOARD_TEXT {
            return;
        }
        self.apply_value(Clip::Text(text));
    }

    pub fn apply_image(&self, png: Vec<u8>) {
        if !png.is_empty() && png.len() <= MAX_CLIPBOARD_IMAGE {
            self.apply_value(Clip::Image(png.into()));
        }
    }

    fn apply_value(&self, clip: Clip) {
        #[cfg(target_os = "macos")]
        if let Some(offer) = self.applied.lock().unwrap().take() {
            crate::clipfiles::withdraw(&offer);
        }
        let writer = writer();
        if !writer.busy() && self.synced.load(Ordering::Acquire) == hash_clip(&clip) {
            return;
        }
        if writer.push(clip, &self.synced) {
            let writer = writer.clone();
            tokio::task::spawn_blocking(move || writer.drain(write_clip));
        }
    }
}

#[cfg(all(windows, any(test, feature = "clipboard-diagnostics")))]
mod windows_diagnostics;
#[cfg(windows)]
mod windows_image;
#[cfg(all(test, windows))]
mod windows_tests;

#[cfg(all(windows, feature = "clipboard-diagnostics"))]
pub(crate) fn diagnostic_snapshot(read: bool) -> serde_json::Value {
    windows_diagnostics::snapshot(read)
}
#[cfg(windows)]
mod windows_watch;

/// 控制端会话用它同步本机剪贴板（见 `airhand_link::controller::Frontend::Desktop`）
impl airhand_link::controller::ClipboardSync for ClipSync {
    fn changed(&self) -> Option<Arc<tokio::sync::Notify>> {
        changed()
    }

    fn poll(&mut self) -> Option<Clip> {
        ClipSync::poll(self)
    }

    fn refresh(&mut self) {
        self.last_seq = sequence().wrapping_sub(1);
        self.synced.store(0, Ordering::Release);
    }

    fn apply(&self, text: String) {
        ClipSync::apply(self, text)
    }

    fn apply_image(&self, png: Vec<u8>) {
        ClipSync::apply_image(self, png)
    }

    fn apply_files(&self, offer: RemoteOffer) {
        ClipSync::apply_files(self, offer)
    }
}

impl Drop for ClipSync {
    /// 会话结束了：本机剪贴板里还是它的文件的话拿掉（之后粘贴也取不到了）
    fn drop(&mut self) {
        if let Some(offer) = self.applied.lock().unwrap().take() {
            crate::clipfiles::withdraw(&offer);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::mpsc;

    #[test]
    fn screenshot_formats_take_priority_over_empty_or_descriptive_text() {
        for text in ["", "screenshot OCR or description"] {
            let image = Clip::Image(bytes::Bytes::from_static(b"image"));
            let got =
                read_formats(|| Ok(None), || Ok(Some(image.clone())), || Ok(text.into())).unwrap();
            assert_eq!(
                got,
                Some(image),
                "screenshot was swallowed by a text representation"
            );
        }
        let files = vec![std::path::PathBuf::from("screenshot.png")];
        assert_eq!(
            read_formats(
                || Ok(Some(files.clone())),
                || panic!("copied files still have priority"),
                || panic!()
            )
            .unwrap(),
            Some(Clip::Files(files))
        );
        assert_eq!(
            read_formats(|| Ok(None), || Ok(None), || Ok("plain text".into())).unwrap(),
            Some(Clip::Text("plain text".into()))
        );
        assert_eq!(
            read_formats(|| Ok(None), || Ok(None), || Ok(String::new())).unwrap(),
            None
        );
    }

    #[tokio::test]
    async fn an_empty_read_does_not_poison_a_delayed_image_sequence() {
        let reader = ClipboardReader::default();
        let now = Instant::now();
        loop {
            if let Some(clip) = reader.poll(71, now, || Ok(None)) {
                assert!(clip.is_none());
                break;
            }
            tokio::task::yield_now().await;
        }
        assert!(
            reader
                .poll(71, now + EMPTY_RETRY / 2, || panic!(
                    "negative cache should back off"
                ))
                .unwrap()
                .is_none()
        );
        let png = bytes::Bytes::from_static(b"delayed-image-same-sequence");
        let after = now + EMPTY_RETRY + POLL;
        let result = tokio::time::timeout(Duration::from_secs(3), async {
            loop {
                let image = png.clone();
                if let Some(Some(clip)) =
                    reader.poll(71, after, move || Ok(Some(Clip::Image(image))))
                {
                    break clip;
                }
                tokio::task::yield_now().await;
            }
        })
        .await
        .expect("empty cache permanently suppressed a ready screenshot");
        assert_eq!(*result, Clip::Image(png));
    }

    #[tokio::test]
    async fn stalled_clipboard_read_is_shared_and_never_blocks_polling() {
        let reader = ClipboardReader::default();
        let now = Instant::now();
        let (started, ready) = tokio::sync::oneshot::channel();
        let (release, wait) = mpsc::channel();
        assert!(
            reader
                .poll(1, now, move || {
                    let _ = started.send(());
                    wait.recv().unwrap();
                    Ok(Some(Clip::Text("old".into())))
                })
                .is_none()
        );
        ready.await.unwrap();
        for _ in 0..100 {
            assert!(
                reader
                    .poll(2, now, || panic!("must not start another blocked read"))
                    .is_none()
            );
        }
        // 同一线程上的会话仍可处理心跳；序号变化后只发布新读数。
        tokio::task::yield_now().await;
        release.send(()).unwrap();
        let text = tokio::time::timeout(Duration::from_secs(5), async {
            loop {
                if let Some(text) = reader.poll(2, now, || Ok(Some(Clip::Text("new".into())))) {
                    break text;
                }
                tokio::task::yield_now().await;
            }
        })
        .await
        .unwrap();
        let new = Clip::Text("new".into());
        assert_eq!(text.as_deref(), Some(&new));
        assert_eq!(
            reader
                .poll(2, now, || panic!("reuse the same sequence"))
                .unwrap()
                .as_deref(),
            Some(&new)
        );
    }

    /// 一直轮询到读出结果（读取在阻塞线程上）
    async fn poll_until(
        reader: &ClipboardReader,
        seq: u32,
        now: Instant,
        text: &'static str,
    ) -> Option<Arc<Clip>> {
        tokio::time::timeout(Duration::from_secs(5), async {
            loop {
                if let Some(clip) = reader.poll(seq, now, move || Ok(Some(Clip::Text(text.into()))))
                {
                    break clip;
                }
                tokio::task::yield_now().await;
            }
        })
        .await
        .unwrap()
    }

    /// 复制它的程序现做得很慢（内容大、要经网络取）：剪贴板还是它时一直等，不开新的读取，晚到的照样交出来
    #[tokio::test]
    async fn a_slow_read_of_the_current_content_is_still_delivered() {
        let reader = ClipboardReader::default();
        let start = Instant::now();
        let (release, wait) = mpsc::channel::<()>();
        assert!(
            reader
                .poll(1, start, move || {
                    let _ = wait.recv();
                    Ok(Some(Clip::Text("late".into())))
                })
                .is_none()
        );
        for t in [READ_TIMEOUT / 2, READ_TIMEOUT, READ_TIMEOUT * 10] {
            assert!(
                reader
                    .poll(1, start + t, || panic!("keep waiting for the same content"))
                    .is_none()
            );
            assert!(reader.0.lock().unwrap().pending.is_some());
        }
        release.send(()).unwrap();
        let got = poll_until(&reader, 1, start + READ_TIMEOUT * 10, "read again").await;
        assert_eq!(got.as_deref(), Some(&Clip::Text("late".into())));
    }

    /// 读取一直不返回、剪贴板又换了内容：等一会儿（READ_TIMEOUT）就不再等旧的，读新的
    #[tokio::test]
    async fn a_stuck_read_of_replaced_content_is_left_behind() {
        let reader = ClipboardReader::default();
        let start = Instant::now();
        let (_release, wait) = mpsc::channel::<()>();
        assert!(
            reader
                .poll(1, start, move || {
                    let _ = wait.recv();
                    Ok(Some(Clip::Text("stuck".into())))
                })
                .is_none()
        );
        // 旧的还没等够：接着等，不开新的读取
        assert!(
            reader
                .poll(2, start + READ_TIMEOUT / 2, || panic!("still waiting"))
                .is_none()
        );
        assert_eq!(reader.0.lock().unwrap().pending.as_ref().unwrap().seq, 1);
        // 等够了：读新的（卡住的那个还没返回）
        let got = poll_until(&reader, 2, start + READ_TIMEOUT, "new").await;
        assert_eq!(got.as_deref(), Some(&Clip::Text("new".into())));
    }

    /// 卡住的读取最多留 MAX_READS 个：满了就先不读，有一个返回了再接着读
    #[tokio::test]
    async fn stuck_reads_are_capped() {
        let reader = ClipboardReader::default();
        let start = Instant::now();
        let mut releases = Vec::new();
        // 每次剪贴板都换了内容、之前的读取都等够了还没返回
        for seq in 0..MAX_READS as u32 {
            let (release, wait) = mpsc::channel::<()>();
            releases.push(release);
            assert!(
                reader
                    .poll(seq, start + READ_TIMEOUT * seq, move || {
                        let _ = wait.recv();
                        Ok(None)
                    })
                    .is_none()
            );
            assert_eq!(reader.0.lock().unwrap().pending.as_ref().unwrap().seq, seq);
        }
        let seq = MAX_READS as u32;
        let late = start + READ_TIMEOUT * seq;
        assert!(reader.poll(seq, late, || panic!("too many")).is_none());
        assert!(reader.0.lock().unwrap().pending.is_none());
        assert!(reader.poll(seq, late, || panic!("too many")).is_none());
        assert!(reader.0.lock().unwrap().pending.is_none());
        // 一个卡住的返回了
        releases.pop().unwrap().send(()).unwrap();
        let got = poll_until(&reader, seq, late, "new").await;
        assert_eq!(got.as_deref(), Some(&Clip::Text("new".into())));
    }

    #[test]
    fn clipboard_writes_are_serial_and_keep_only_the_latest_pending_value() {
        let writer = Arc::new(ClipboardWriter::default());
        let synced = Arc::new(AtomicU64::new(0));
        assert!(writer.push(Clip::Text("A".into()), &synced));
        let (started, ready) = mpsc::channel();
        let (release, wait) = mpsc::channel();
        let w = writer.clone();
        let task = std::thread::spawn(move || {
            let mut written = Vec::new();
            w.drain(|clip| {
                let Clip::Text(text) = clip else {
                    panic!("unexpected clipboard content")
                };
                if text == "A" {
                    started.send(()).unwrap();
                    wait.recv().unwrap();
                }
                written.push(text.to_string());
                Some(hash(text))
            });
            written
        });
        ready.recv_timeout(Duration::from_secs(5)).unwrap();
        assert!(writer.busy());
        assert!(!writer.push(Clip::Image(bytes::Bytes::from_static(b"png")), &synced));
        assert!(!writer.push(Clip::Text("C".into()), &synced));
        release.send(()).unwrap();
        assert_eq!(task.join().unwrap(), ["A", "C"]);
        assert_eq!(synced.load(Ordering::Acquire), hash("C"));
        assert!(!writer.busy());
        assert!(writer.push(Clip::Text("failed".into()), &synced));
        writer.drain(|_| None);
        assert_eq!(synced.load(Ordering::Acquire), hash("C"));
        assert!(writer.push(Clip::Text("cancelled".into()), &synced));
        drop(synced);
        writer.drain(|_| panic!("a closed session must not write queued text"));
    }

    #[test]
    fn large_1440p_screenshot_roundtrip_preserves_pixels() {
        let (width, height) = (2560, 1440);
        let mut pixels = Vec::with_capacity(width * height * 4);
        let mut random = 0x12345678u32;
        for _ in 0..width * height {
            random ^= random << 13;
            random ^= random >> 17;
            random ^= random << 5;
            let rgb = random.to_le_bytes();
            pixels.extend_from_slice(&[rgb[0], rgb[1], rgb[2], 255]);
        }
        let png = encode_image(arboard::ImageData {
            width,
            height,
            bytes: (&pixels[..]).into(),
        })
        .expect("1440p screenshot exceeds the clipboard limit");
        assert!(
            png.len() > 6 * 1024 * 1024,
            "test PNG must exceed the old limit"
        );
        assert!(png.len() <= MAX_CLIPBOARD_IMAGE);
        let restored = decode_image(&png).unwrap();
        assert_eq!((restored.width, restored.height), (width, height));
        assert_eq!(restored.bytes.as_ref(), pixels);
        eprintln!("1440p screenshot PNG roundtrip: {} bytes", png.len());
    }

    #[test]
    fn screenshot_roundtrip_preserves_pixels_and_rejects_bad_images() {
        let pixels = [0, 100, 255, 50, 20, 30, 40, 255];
        let data = arboard::ImageData {
            width: 2,
            height: 1,
            bytes: (&pixels[..]).into(),
        };
        let png = encode_image(data).unwrap();
        let restored = decode_image(&png).unwrap();
        assert_eq!((restored.width, restored.height), (2, 1));
        assert_eq!(restored.bytes.as_ref(), pixels);
        assert_eq!(encode_image(restored).unwrap(), png);
        assert!(decode_image(b"invalid").is_none());
        assert!(decode_image(&vec![0; MAX_CLIPBOARD_IMAGE + 1]).is_none());
        assert!(!image_dimensions_allowed(8192, 8192));
    }
}

/// Linux：监听 CLIPBOARD 选择的所有者变化（XFIXES），每次变化计数加一，作用相当于 Windows 的剪贴板序号。
#[cfg(target_os = "linux")]
mod x11_watch {
    use std::sync::Once;
    use std::sync::atomic::{AtomicU32, Ordering};
    use std::time::Duration;

    use x11rb::connection::Connection;
    use x11rb::protocol::Event;
    use x11rb::protocol::xfixes::{ConnectionExt as _, SelectionEventMask};
    use x11rb::protocol::xproto::ConnectionExt as _;

    static SEQ: AtomicU32 = AtomicU32::new(1);
    static START: Once = Once::new();

    pub fn sequence() -> u32 {
        START.call_once(|| {
            let _ = std::thread::Builder::new()
                .name("airhand-clipboard".into())
                .spawn(|| {
                    let mut failures = 0u32;
                    loop {
                        if let Err(e) = watch() {
                            failures += 1;
                            if failures == 1 || failures.is_multiple_of(60) {
                                tracing::warn!("can't watch the clipboard: {e:#}");
                            }
                        }
                        // 连接断开：可能错过了变化，让下一次轮询重新读取
                        SEQ.fetch_add(1, Ordering::AcqRel);
                        std::thread::sleep(Duration::from_secs(5));
                    }
                });
        });
        SEQ.load(Ordering::Acquire)
    }

    fn watch() -> anyhow::Result<()> {
        let x = crate::host::x11::X11::connect()?;
        x.conn.xfixes_query_version(5, 0)?.reply()?;
        let atom = x.conn.intern_atom(false, b"CLIPBOARD")?.reply()?.atom;
        let mask = SelectionEventMask::SET_SELECTION_OWNER
            | SelectionEventMask::SELECTION_WINDOW_DESTROY
            | SelectionEventMask::SELECTION_CLIENT_CLOSE;
        x.conn.xfixes_select_selection_input(x.root(), atom, mask)?;
        x.conn.flush()?;
        loop {
            if let Event::XfixesSelectionNotify(_) = x.conn.wait_for_event()? {
                SEQ.fetch_add(1, Ordering::AcqRel);
            }
        }
    }
}
