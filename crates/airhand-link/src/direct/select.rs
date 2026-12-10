//! 画面、声音走哪条路（被控端决定，见 `airhand_proto` 的"直连"）。
//!
//! 被控端每 [`PROBE_EVERY`] 在中转、直连上各发一个探测（控制数据报 `HostDatagram::Probe`），控制端从同一条路回答（`Echo`），
//! 被控端就知道每条路的往返时延（和画面一样要经过中转的两段、中转本身）。每条路取最近 [`SAMPLES`] 次
//! （约 10 秒）里**最小**的：这是路本身的时延。画面走的那条路上难免排一点队（码率控制允许几十毫秒），
//! 拿排着队的时延去和闲着的那条比，就会换过去、那边又排上队、再换回来；排队归码率控制管（`crate::flow`），
//! 选路只看路本身。
//!
//! * 直连健康就优先使用，不因中转的延迟更低而换路，节省中转服务器的带宽。
//!   第一次是一量出来就换，故障恢复后要稳定 [`SWITCH_AFTER`] 才换：免得来回切换；
//! * 直连 [`dead_after`] 没有回声（断了，或者堵死了），马上换回中转，并且说明在途的帧丢了
//!   （[`Switch::lost`]：被控端随即编一个关键帧、不再等那些帧的确认）；之后 [`HOLD_AFTER_LOSS`] 内不换回去。

use std::collections::VecDeque;
use std::time::Duration;

use tokio::time::Instant;

use super::Via;

/// 多久探测一次
pub const PROBE_EVERY: Duration = Duration::from_millis(250);
/// 每条路取最近这么多次（约 10 秒）里最小的
pub const SAMPLES: usize = 40;
/// 至少这么多次才算量出来了
const MIN_SAMPLES: usize = 3;
/// 直连恢复后持续健康这么久才换过去（第一次除外）
pub const SWITCH_AFTER: Duration = Duration::from_secs(2);
/// 直连出过问题之后这么久不换回去
pub const HOLD_AFTER_LOSS: Duration = Duration::from_secs(5);
/// 直连因高丢包或严重绕路退避后这么久内不换回去
pub const HOLD_AFTER_DEGRADED: Duration = Duration::from_secs(20);
/// 连续几次探测周期满足劣质直连条件才回退中转，避免单次抖动误切
const DEGRADED_TICKS: u8 = 2;
/// 滑动窗口内最多统计多少次探测的丢包率
const LOSS_WINDOW: usize = 20;

/// 一条路这么久没有回声就算断了：至少 1 秒，往返时延长的路按 4 个往返算
pub fn dead_after(rtt_ms: Option<f64>) -> Duration {
    let rtt = Duration::from_secs_f64(rtt_ms.unwrap_or(0.0) / 1000.0);
    (rtt * 4).max(Duration::from_secs(1))
}

/// 换路
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Switch {
    pub to: Via,
    /// 换走是因为直连断了：在途的帧到不了
    pub lost: bool,
}

#[derive(Default)]
struct Path {
    rtts: VecDeque<f64>,
    acks: VecDeque<bool>,
    last: Option<Instant>,
}

impl Path {
    fn probed(&mut self) {
        if self.acks.len() == LOSS_WINDOW {
            self.acks.pop_front();
        }
        self.acks.push_back(false);
    }

    fn sample(&mut self, rtt_ms: f64, now: Instant) {
        if self.rtts.len() == SAMPLES {
            self.rtts.pop_front();
        }
        self.rtts.push_back(rtt_ms);
        if let Some(slot) = self.acks.iter_mut().rev().find(|ok| !**ok) {
            *slot = true;
        }
        self.last = Some(now);
    }

    fn loss_rate(&self) -> Option<f64> {
        let len = if self.acks.back() == Some(&false) {
            self.acks.len().saturating_sub(1)
        } else {
            self.acks.len()
        };
        if len < 8 {
            return None;
        }
        let lost = self.acks.iter().take(len).filter(|&&ok| !ok).count();
        Some(lost as f64 / len as f64)
    }

    /// 最近这些次里最小的（毫秒，路本身的时延）；次数还不够时为 `None`
    fn rtt(&self) -> Option<f64> {
        if self.rtts.len() < MIN_SAMPLES {
            return None;
        }
        self.rtts.iter().copied().reduce(f64::min)
    }

    /// 最近有回声
    fn alive(&self, now: Instant) -> bool {
        self.last
            .is_some_and(|t| now.saturating_duration_since(t) < dead_after(self.rtt()))
    }
}

/// 一条直连从通了到断了，画面、声音走哪条路（见模块说明）
pub struct Selector {
    relay: Path,
    direct: Path,
    media: Via,
    /// 直连从这时起持续健康
    better_since: Option<Instant>,
    /// 这之前不换到直连（它刚出过问题）
    hold_until: Option<Instant>,
    /// 走过直连了（第一次换过去不用等）
    used_direct: bool,
    /// 连续检测到直连劣质（高丢包或严重绕路）的周期数
    degraded_ticks: u8,
}

impl Default for Selector {
    fn default() -> Self {
        Self {
            relay: Path::default(),
            direct: Path::default(),
            media: Via::Relay,
            better_since: None,
            hold_until: None,
            used_direct: false,
            degraded_ticks: 0,
        }
    }
}

impl Selector {
    /// 现在走哪条路
    pub fn media(&self) -> Via {
        self.media
    }

    /// 一条路的往返时延（毫秒），给日志看
    pub fn rtt(&self, via: Via) -> Option<f64> {
        self.path(via).rtt()
    }

    fn path(&self, via: Via) -> &Path {
        match via {
            Via::Relay => &self.relay,
            Via::Direct => &self.direct,
        }
    }

    /// 记录一次探测已发出（用于统计滑动窗口丢包率）
    pub fn probed(&mut self, via: Via) {
        match via {
            Via::Relay => self.relay.probed(),
            Via::Direct => self.direct.probed(),
        }
    }

    /// `via` 上的探测弹回来了，用了 `rtt_ms`
    pub fn sample(&mut self, via: Via, rtt_ms: f64, now: Instant) {
        match via {
            Via::Relay => self.relay.sample(rtt_ms, now),
            Via::Direct => self.direct.sample(rtt_ms, now),
        }
    }

    /// 往直连上写画面失败了，画面的写任务放弃了直连上的流（还没送到的帧随之丢了）：当它断了。
    /// 不管现在走的是哪条路都是一次"断了"：丢了的帧要靠关键帧补上，码率控制也不能再等它们的确认
    pub fn broken(&mut self, now: Instant) -> Switch {
        self.direct.last = None;
        self.media = Via::Relay;
        self.better_since = None;
        self.hold_until = Some(now + HOLD_AFTER_LOSS);
        Switch {
            to: Via::Relay,
            lost: true,
        }
    }

    fn direct_degraded(&self, now: Instant) -> bool {
        if !self.relay.alive(now) {
            return false;
        }
        let Some(relay_rtt) = self.relay.rtt() else {
            return false;
        };
        let relay_loss = self.relay.loss_rate().unwrap_or(0.0);
        if relay_loss > 0.03 {
            return false;
        }
        if self.direct.loss_rate().is_some_and(|l| l > 0.10) {
            return true;
        }
        if let Some(direct_rtt) = self.direct.rtt()
            && direct_rtt > relay_rtt + 60.0
            && direct_rtt > 80.0
        {
            return true;
        }
        false
    }

    /// 每次探测之后看一看要不要换路
    pub fn decide(&mut self, now: Instant) -> Option<Switch> {
        let direct_alive = self.direct.alive(now);
        let mut hold_duration = HOLD_AFTER_LOSS;
        let (to, lost) = match self.media {
            Via::Direct if !direct_alive => {
                self.degraded_ticks = 0;
                (Via::Relay, true)
            }
            Via::Direct => {
                if self.direct_degraded(now) {
                    self.degraded_ticks = self.degraded_ticks.saturating_add(1);
                    if self.degraded_ticks >= DEGRADED_TICKS {
                        self.degraded_ticks = 0;
                        hold_duration = HOLD_AFTER_DEGRADED;
                        (Via::Relay, false)
                    } else {
                        return None;
                    }
                } else {
                    self.degraded_ticks = 0;
                    return None;
                }
            }
            Via::Relay => {
                self.degraded_ticks = 0;
                let held = self.hold_until.is_some_and(|t| now < t);
                let Some(_) = self
                    .direct
                    .rtt()
                    .filter(|_| direct_alive && !held && !self.direct_degraded(now))
                else {
                    self.better_since = None;
                    return None;
                };
                let since = *self.better_since.get_or_insert(now);
                if self.used_direct && now.saturating_duration_since(since) < SWITCH_AFTER {
                    return None;
                }
                self.used_direct = true;
                (Via::Direct, false)
            }
        };
        self.media = to;
        self.better_since = None;
        if to == Via::Relay {
            self.hold_until = Some(now + hold_duration);
        }
        Some(Switch { to, lost })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// 按 [`PROBE_EVERY`] 往前走，两条路各回一次声（`None`：没有回声），返回这期间的换路
    fn run(
        s: &mut Selector,
        now: &mut Instant,
        ticks: usize,
        relay: Option<f64>,
        direct: Option<f64>,
    ) -> Vec<Switch> {
        let mut out = Vec::new();
        for _ in 0..ticks {
            *now += PROBE_EVERY;
            if let Some(r) = relay {
                s.sample(Via::Relay, r, *now);
            }
            if let Some(d) = direct {
                s.sample(Via::Direct, d, *now);
            }
            out.extend(s.decide(*now));
        }
        out
    }

    fn to(via: Via, lost: bool) -> Switch {
        Switch { to: via, lost }
    }

    /// 直连更快：一量出来就换过去；直连慢不了多少也走直连
    #[test]
    fn a_faster_direct_path_is_used_as_soon_as_it_is_measured() {
        let mut s = Selector::default();
        let mut now = Instant::now();
        // 量出来之前不换
        assert!(run(&mut s, &mut now, 2, Some(80.0), Some(20.0)).is_empty());
        assert_eq!(
            run(&mut s, &mut now, 1, Some(80.0), Some(20.0)),
            [to(Via::Direct, false)]
        );
        assert_eq!(s.media(), Via::Direct);
        let mut s = Selector::default();
        let switches = run(&mut s, &mut now, 4, Some(30.0), Some(31.5));
        assert_eq!(switches, [to(Via::Direct, false)]);
    }

    /// 直连比中转慢也优先用直连，避免占用中转服务器带宽
    #[test]
    fn a_slower_direct_path_is_still_preferred() {
        let mut s = Selector::default();
        let mut now = Instant::now();
        assert_eq!(
            run(&mut s, &mut now, 40, Some(30.0), Some(60.0)),
            [to(Via::Direct, false)]
        );
        assert_eq!(s.media(), Via::Direct);
    }

    /// 画面走的直连上排着队（码率控制允许的那几十毫秒）：不算直连变慢，不换回中转
    #[test]
    fn queueing_on_the_media_path_does_not_make_it_flap() {
        let mut s = Selector::default();
        let mut now = Instant::now();
        run(&mut s, &mut now, 3, Some(40.0), Some(25.0));
        assert_eq!(s.media(), Via::Direct);
        // 直连上大多数探测都排在画面后面（25 + 30 ms），偶尔有一个没排队
        for _ in 0..20 {
            assert!(run(&mut s, &mut now, 9, Some(40.0), Some(55.0)).is_empty());
            assert!(run(&mut s, &mut now, 1, Some(40.0), Some(25.0)).is_empty());
        }
    }

    /// 中转延迟更低但直连仍在合理范围内，不切回中转；若直连严重绕路或高丢包，则自动回退中转
    #[test]
    fn a_faster_relay_never_displaces_a_healthy_direct_path() {
        let mut s = Selector::default();
        let mut now = Instant::now();
        run(&mut s, &mut now, 3, Some(50.0), Some(20.0));
        assert_eq!(s.media(), Via::Direct);
        assert!(run(&mut s, &mut now, 60, Some(50.0), Some(54.0)).is_empty());
        assert!(run(&mut s, &mut now, 60, Some(30.0), Some(75.0)).is_empty());
        assert_eq!(s.media(), Via::Direct);
    }

    #[test]
    fn severe_direct_detour_or_loss_falls_back_to_relay() {
        let mut s = Selector::default();
        let mut now = Instant::now();
        run(&mut s, &mut now, 3, Some(15.0), Some(15.0));
        assert_eq!(s.media(), Via::Direct);
        // 严重绕路：直连 190ms vs 中转 10ms -> 回退中转
        let sw = run(&mut s, &mut now, 45, Some(10.0), Some(190.0));
        assert_eq!(sw, [to(Via::Relay, false)]);
        assert_eq!(s.media(), Via::Relay);

        // 高丢包：直连 20% 丢包 vs 健康中转 -> 回退中转
        let mut s = Selector::default();
        let mut now = Instant::now();
        for _ in 0..3 {
            now += PROBE_EVERY;
            s.probed(Via::Relay);
            s.probed(Via::Direct);
            s.sample(Via::Relay, 20.0, now);
            s.sample(Via::Direct, 20.0, now);
            s.decide(now);
        }
        assert_eq!(s.media(), Via::Direct);
        let mut fell_back = false;
        for i in 0..15 {
            now += PROBE_EVERY;
            s.probed(Via::Relay);
            s.probed(Via::Direct);
            s.sample(Via::Relay, 20.0, now);
            if i % 5 != 0 {
                s.sample(Via::Direct, 20.0, now);
            }
            if let Some(sw) = s.decide(now)
                && sw == to(Via::Relay, false)
            {
                fell_back = true;
                break;
            }
        }
        assert!(fell_back);
    }

    /// 直连没有回声了：马上换回中转（在途的帧丢了），之后一阵子不换回去
    #[test]
    fn a_dead_direct_path_fails_over_immediately() {
        let mut s = Selector::default();
        let mut now = Instant::now();
        run(&mut s, &mut now, 3, Some(50.0), Some(20.0));
        assert_eq!(s.media(), Via::Direct);
        let switches = run(&mut s, &mut now, 4, Some(50.0), None);
        assert_eq!(switches, [to(Via::Relay, true)]);
        // 很快又通了：先等 HOLD_AFTER_LOSS
        let ticks = (HOLD_AFTER_LOSS.as_millis() / PROBE_EVERY.as_millis()) as usize;
        let held = run(&mut s, &mut now, ticks - 4, Some(50.0), Some(20.0));
        assert!(held.is_empty(), "{held:?}");
        let back = run(&mut s, &mut now, 20, Some(50.0), Some(20.0));
        assert_eq!(back, [to(Via::Direct, false)]);
        // 往直连上写失败：也一样；已经在中转上了也算（写任务丢掉了直连上的帧）
        assert_eq!(s.broken(now), to(Via::Relay, true));
        assert_eq!(s.media(), Via::Relay);
        assert_eq!(s.broken(now), to(Via::Relay, true));
        assert!(run(&mut s, &mut now, 4, Some(50.0), Some(20.0)).is_empty());
    }

    /// 中转上的探测没有回声：直连通着就走直连，不会因为量不出中转而一直等
    #[test]
    fn a_silent_relay_does_not_block_the_direct_path() {
        let mut s = Selector::default();
        let mut now = Instant::now();
        let switches = run(&mut s, &mut now, 3, None, Some(20.0));
        assert_eq!(switches, [to(Via::Direct, false)]);
        // 直连上一直没有中转可比：不换回去
        assert!(run(&mut s, &mut now, 20, None, Some(25.0)).is_empty());
    }

    #[test]
    fn timeouts_scale_with_the_path() {
        assert_eq!(dead_after(None), Duration::from_secs(1));
        assert_eq!(dead_after(Some(20.0)), Duration::from_secs(1));
        assert_eq!(dead_after(Some(500.0)), Duration::from_secs(2));
    }
}
