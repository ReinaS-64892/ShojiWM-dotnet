use std::collections::BTreeMap;

use super::native::{SchedulerTickSnapshot, WirePoll};

#[derive(Debug)]
struct Poll {
    interval: f64,
    deadline: f64,
}

#[derive(Default, Debug)]
pub(super) struct Scheduler {
    pub(super) now: f64,
    pub(super) animating: bool,
    polls: BTreeMap<u64, Poll>,
}

impl Scheduler {
    pub fn advance(&mut self, now: f64) {
        // A predicted presentation timestamp can lead the next input event.
        if now.is_finite() {
            self.now = self.now.max(now);
        }
    }

    pub fn apply(&mut self, changes: Vec<WirePoll>) {
        for change in changes {
            if change.interval_ms == 0.0 {
                self.polls.remove(&change.id);
            } else {
                self.polls.insert(
                    change.id,
                    Poll {
                        interval: change.interval_ms,
                        deadline: self.now + change.interval_ms,
                    },
                );
            }
        }
    }

    pub fn due(&mut self, woken: bool) -> Option<SchedulerTickSnapshot> {
        let mut due = Vec::new();
        for (id, poll) in &mut self.polls {
            if poll.deadline <= self.now {
                due.push(*id);
                // Skip missed frames instead of running multiple callbacks.
                poll.deadline = self.now + poll.interval;
            }
        }
        (woken || self.animating || !due.is_empty()).then_some(SchedulerTickSnapshot {
            frame_only: false,
            now_ms: self.now,
            due,
        })
    }

    pub fn delay(&self) -> Option<u64> {
        if self.animating {
            return Some(0);
        }
        self.polls
            .values()
            .map(|poll| (poll.deadline - self.now).ceil().max(1.0) as u64)
            .min()
    }
}
