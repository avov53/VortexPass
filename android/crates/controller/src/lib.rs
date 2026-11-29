use vp_domain::{Phase, Status};
// Service-owned state; the UI observes snapshots, never owns the tunnel.
pub struct Controller {
    status: Status,
}
impl Default for Controller {
    fn default() -> Self {
        Self {
            status: Status {
                session: 0,
                sequence: 0,
                phase: Phase::Idle,
            },
        }
    }
}
impl Controller {
    pub fn snapshot(&self) -> Status {
        self.status.clone()
    }
    pub fn begin(&mut self) -> u64 {
        self.status.session += 1;
        self.status.sequence += 1;
        self.status.phase = Phase::Registering;
        self.status.session
    }
    pub fn update(&mut self, session: u64, phase: Phase) -> bool {
        if session != self.status.session {
            return false;
        }
        self.status.sequence += 1;
        self.status.phase = phase;
        true
    }
    pub fn stop(&mut self) {
        self.status.session += 1;
        self.status.sequence += 1;
        self.status.phase = Phase::Idle;
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn late_connection_cannot_restart_stopped_service() {
        let mut c = Controller::default();
        let s = c.begin();
        c.stop();
        assert!(!c.update(s, Phase::Connected));
        assert_eq!(c.snapshot().phase, Phase::Idle);
    }
}
