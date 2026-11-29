//! Single-owner resource transfer from Android to its prepared Rust session.
use tokio::sync::oneshot;
pub struct Slot<T> {
    run: u64,
    sender: Option<oneshot::Sender<T>>,
}
impl<T> Default for Slot<T> {
    fn default() -> Self {
        Self::new()
    }
}
impl<T> Slot<T> {
    pub const fn new() -> Self {
        Self {
            run: 0,
            sender: None,
        }
    }
    pub fn arm(&mut self, run: u64) -> oneshot::Receiver<T> {
        let (tx, rx) = oneshot::channel();
        self.run = run;
        self.sender = Some(tx);
        rx
    }
    pub fn waiting(&self, run: u64) -> bool {
        self.run == run && self.sender.is_some()
    }
    pub fn deliver(&mut self, run: u64, value: T) -> bool {
        if !self.waiting(run) {
            return false;
        }
        self.sender.take().unwrap().send(value).is_ok()
    }
    pub fn cancel(&mut self) {
        self.sender = None;
        self.run = 0
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[tokio::test]
    async fn old_run_cannot_consume_current_receiver() {
        let mut s = Slot::new();
        let mut old = s.arm(1);
        let next = s.arm(2);
        assert!(old.try_recv().is_err());
        assert!(!s.deliver(1, 10));
        assert!(s.waiting(2));
        assert!(s.deliver(2, 20));
        assert_eq!(next.await.unwrap(), 20);
        assert!(!s.deliver(2, 30));
    }
    #[tokio::test]
    async fn cancellation_releases_waiter() {
        let mut s = Slot::<u8>::new();
        let r = s.arm(8);
        s.cancel();
        assert!(r.await.is_err());
        assert!(!s.waiting(8));
    }
    #[test]
    fn rejected_and_closed_resources_are_dropped_once() {
        use std::sync::{
            atomic::{AtomicUsize, Ordering},
            Arc,
        };
        struct Resource(Arc<AtomicUsize>);
        impl Drop for Resource {
            fn drop(&mut self) {
                self.0.fetch_add(1, Ordering::SeqCst);
            }
        }
        let drops = Arc::new(AtomicUsize::new(0));
        let mut s = Slot::new();
        let r = s.arm(1);
        assert!(!s.deliver(2, Resource(drops.clone())));
        assert_eq!(drops.load(Ordering::SeqCst), 1);
        drop(r);
        assert!(!s.deliver(1, Resource(drops.clone())));
        assert_eq!(drops.load(Ordering::SeqCst), 2);
    }
}
