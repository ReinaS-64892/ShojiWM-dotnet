use std::{
    sync::{Arc, Condvar, Mutex},
    thread::{self, JoinHandle},
};

use crate::bridge::evaluator::DotNetDecorationEvaluator;
use shojiwm_lib::ssd::{
    GestureSwipeEventSnapshot, GestureSwipePhaseSnapshot, PointerMoveEventSnapshot,
};

pub(crate) enum Hook {
    Move(PointerMoveEventSnapshot),
    Swipe(GestureSwipeEventSnapshot),
}

#[derive(Default)]
struct Pending {
    event: Option<Hook>,
    stopped: bool,
}

impl Pending {
    fn push(&mut self, event: Hook) {
        // Match the TS runtime's single pending sample. A pointer move must
        // never displace the final swipe notification.
        if matches!(event, Hook::Move(_))
            && matches!(
                &self.event,
                Some(Hook::Swipe(GestureSwipeEventSnapshot {
                    phase: GestureSwipePhaseSnapshot::End | GestureSwipePhaseSnapshot::Cancel,
                    ..
                }))
            )
        {
            return;
        }
        self.event = Some(event);
    }
}

#[derive(Default)]
pub(crate) struct PointerWorker {
    pending: Arc<(Mutex<Pending>, Condvar)>,
    worker: Option<JoinHandle<()>>,
}

impl PointerWorker {
    pub fn post(&mut self, evaluator: &DotNetDecorationEvaluator, event: Hook) {
        if self.worker.is_none() {
            let evaluator = evaluator.clone();
            let pending = self.pending.clone();
            let result = thread::Builder::new()
                .name("dotnet-pointer".into())
                .spawn(move || {
                    let (queue, signal) = &*pending;
                    loop {
                        let event = {
                            let mut slot = signal
                                .wait_while(queue.lock().unwrap(), |p| {
                                    !p.stopped && p.event.is_none()
                                })
                                .unwrap();
                            if slot.stopped {
                                return;
                            }
                            slot.event.take().unwrap()
                        };
                        if let Err(error) = evaluator.post_pointer_hook(event) {
                            tracing::warn!(%error, "asynchronous C# pointer hook failed");
                        }
                    }
                });
            match result {
                Ok(worker) => self.worker = Some(worker),
                Err(error) => {
                    tracing::warn!(%error, "could not start pointer worker");
                    return;
                }
            }
        }
        self.pending.0.lock().unwrap().push(event);
        self.pending.1.notify_one();
    }
}

impl Drop for PointerWorker {
    fn drop(&mut self) {
        if let Some(worker) = self.worker.take() {
            self.pending.0.lock().unwrap().stopped = true;
            self.pending.1.notify_one();
            let _ = worker.join();
        }
    }
}
