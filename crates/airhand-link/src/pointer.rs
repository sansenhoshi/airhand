//! Keeps the unreliable pointer channel ordered with reliable input.

use std::time::Instant;

use airhand_proto::session::{
    ControllerDatagram, ControllerMsg, INPUT_MAX_AGE, InputEvent, PointerAbsolute, PointerPosition,
};

#[derive(Default)]
pub(crate) struct SendState {
    epoch: u64,
    position: PointerPosition,
}

impl SendState {
    pub(crate) fn movement(&mut self, t: u64, events: &[InputEvent]) -> Option<ControllerDatagram> {
        if events.is_empty()
            || !events.iter().all(|event| {
                matches!(
                    event,
                    InputEvent::MouseMove { .. } | InputEvent::MouseDelta { .. }
                )
            })
        {
            return None;
        }
        for event in events {
            self.position.seq += 1;
            match *event {
                InputEvent::MouseMove { x, y, stream } => {
                    self.position.absolute = Some(PointerAbsolute {
                        seq: self.position.seq,
                        x,
                        y,
                        stream,
                    });
                    self.position.dx = 0;
                    self.position.dy = 0;
                }
                InputEvent::MouseDelta { dx, dy } => {
                    self.position.dx += i64::from(dx);
                    self.position.dy += i64::from(dy);
                }
                _ => unreachable!("validated pointer events"),
            }
        }
        Some(ControllerDatagram::Pointer {
            t,
            epoch: self.epoch,
            position: self.position,
        })
    }

    pub(crate) fn fence(
        &mut self,
        t: u64,
        events: Vec<InputEvent>,
        checkpoint: bool,
    ) -> ControllerMsg {
        self.epoch += 1;
        let position = std::mem::take(&mut self.position);
        ControllerMsg::PointerInput {
            t,
            epoch: self.epoch,
            position: (checkpoint && position.seq != 0).then_some(position),
            events,
        }
    }
}

#[derive(Default)]
pub(crate) struct ReceiveState {
    epoch: u64,
    position: PointerPosition,
    pending: Option<(u64, PointerPosition, Instant)>,
    paused: bool,
}

impl ReceiveState {
    /// Hold the latest future movement until the ordered edge it follows has executed.
    pub(crate) fn movement(
        &mut self,
        epoch: u64,
        position: PointerPosition,
        now: Instant,
        events: Option<&mut Vec<InputEvent>>,
    ) {
        if epoch == self.epoch && !self.paused {
            if let Some(events) = events {
                self.apply(position, events);
            }
        } else if epoch > self.epoch
            && self
                .pending
                .is_none_or(|(old_epoch, old, _)| (epoch, position.seq) > (old_epoch, old.seq))
        {
            self.pending = Some((epoch, position, now));
        }
    }

    /// Discard in-flight movement for the previous display mapping.
    pub(crate) fn pause(&mut self) {
        self.paused = true;
    }

    pub(crate) fn fence(
        &mut self,
        epoch: u64,
        checkpoint: Option<PointerPosition>,
        mut ordered: Vec<InputEvent>,
        now: Instant,
    ) -> Vec<InputEvent> {
        let mut events = Vec::new();
        if epoch <= self.epoch {
            return events;
        }
        if epoch == self.epoch + 1 && !self.paused {
            if let Some(position) = checkpoint {
                self.apply(position, &mut events);
            }
        }
        self.epoch = epoch;
        self.position = PointerPosition::default();
        self.paused = false;
        events.append(&mut ordered);
        if let Some((pending_epoch, position, at)) = self.pending
            && pending_epoch <= epoch
        {
            self.pending = None;
            if pending_epoch == epoch && now.saturating_duration_since(at) <= INPUT_MAX_AGE {
                self.apply(position, &mut events);
            }
        }
        events
    }

    fn apply(&mut self, position: PointerPosition, events: &mut Vec<InputEvent>) {
        if position.seq <= self.position.seq {
            return;
        }
        let previous = if position.absolute.map(|a| a.seq) == self.position.absolute.map(|a| a.seq)
        {
            (self.position.dx, self.position.dy)
        } else {
            if let Some(absolute) = position.absolute {
                if !absolute.x.is_finite() || !absolute.y.is_finite() {
                    return;
                }
                events.push(InputEvent::MouseMove {
                    x: absolute.x,
                    y: absolute.y,
                    stream: absolute.stream,
                });
            }
            (0, 0)
        };
        let delta = |after: i64, before: i64| {
            after
                .saturating_sub(before)
                .clamp(i64::from(i32::MIN), i64::from(i32::MAX)) as i32
        };
        let (dx, dy) = (
            delta(position.dx, previous.0),
            delta(position.dy, previous.1),
        );
        if dx != 0 || dy != 0 {
            events.push(InputEvent::MouseDelta { dx, dy });
        }
        self.position = position;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use airhand_proto::session::MouseButton;

    fn movement(tx: &mut SendState, events: &[InputEvent]) -> (u64, PointerPosition) {
        match tx.movement(1, events).unwrap() {
            ControllerDatagram::Pointer {
                epoch, position, ..
            } => (epoch, position),
            _ => unreachable!(),
        }
    }

    fn move_to(x: f32) -> InputEvent {
        InputEvent::MouseMove {
            x,
            y: 0.5,
            stream: 1,
        }
    }

    fn delta(dx: i32) -> InputEvent {
        InputEvent::MouseDelta { dx, dy: -dx }
    }

    #[test]
    fn lost_datagram_counts_are_recovered_and_older_positions_never_replay() {
        let mut tx = SendState::default();
        let mut rx = ReceiveState::default();
        let now = Instant::now();
        let (epoch, first) = movement(&mut tx, &[move_to(0.25), delta(8)]);
        let (_, second) = movement(&mut tx, &[delta(2)]);
        let (_, third) = movement(&mut tx, &[delta(-3)]);
        let mut events = Vec::new();
        // The first datagram is lost. The later snapshot supplies the absolute origin and counts.
        rx.movement(epoch, second, now, Some(&mut events));
        // An older datagram arrives out of order, and a duplicate follows the same path.
        rx.movement(epoch, first, now, Some(&mut events));
        rx.movement(epoch, second, now, Some(&mut events));
        rx.movement(epoch, third, now, Some(&mut events));
        assert_eq!(events, [move_to(0.25), delta(10), delta(-3)]);
    }

    #[test]
    fn checkpoints_restore_click_locations_before_the_next_interval_moves() {
        let mut tx = SendState::default();
        let mut rx = ReceiveState::default();
        let now = Instant::now();
        let (before, dropped) = movement(&mut tx, &[move_to(0.25), delta(8)]);
        let down = InputEvent::MouseButton {
            button: MouseButton::Left,
            down: true,
        };
        let ControllerMsg::PointerInput {
            epoch,
            position,
            events,
            ..
        } = tx.fence(2, vec![down.clone()], true)
        else {
            unreachable!();
        };
        let (after, moved) = movement(&mut tx, &[delta(2)]);
        let mut early = Vec::new();
        rx.movement(after, moved, now, Some(&mut early));
        assert!(early.is_empty());
        assert_eq!(
            rx.fence(epoch, position, events, now),
            [move_to(0.25), delta(8), down, delta(2)]
        );
        rx.movement(before, dropped, now, Some(&mut early));
        assert!(early.is_empty());
    }

    #[test]
    fn display_switch_rejects_old_movement_and_expires_pending_movement() {
        let mut tx = SendState::default();
        let mut rx = ReceiveState::default();
        let now = Instant::now();
        let (before, position) = movement(&mut tx, &[move_to(0.1)]);
        let ControllerMsg::PointerInput { epoch, .. } = tx.fence(2, Vec::new(), false) else {
            unreachable!();
        };
        rx.pause();
        let mut events = Vec::new();
        rx.movement(before, position, now, Some(&mut events));
        let (_, position) = movement(&mut tx, &[move_to(0.7)]);
        rx.movement(epoch, position, now, Some(&mut events));
        assert!(events.is_empty());
        assert!(
            rx.fence(epoch, None, vec![], now + INPUT_MAX_AGE * 2)
                .is_empty()
        );
        let (_, position) = movement(&mut tx, &[move_to(0.8)]);
        rx.movement(epoch, position, now + INPUT_MAX_AGE * 2, Some(&mut events));
        assert_eq!(events, [move_to(0.8)]);
    }
}
