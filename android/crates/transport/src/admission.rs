//! Keep unverified application traffic out of a tunnel during Android route confirmation.
use std::net::Ipv6Addr;
pub fn allow(p: &[u8], ready: bool, ipv6: bool) -> bool {
    match p.first().map(|v| v >> 4) {
        Some(4) if p.len() >= 20 => {
            if ready {
                return true;
            }
            let h = (p[0] & 15) as usize * 4;
            if h < 20 || p.len() < h + 4 {
                return false;
            }
            let dns = p[16..20] == [1, 1, 1, 1] || p[16..20] == [1, 0, 0, 1];
            let port = u16::from_be_bytes([p[h + 2], p[h + 3]]);
            dns && ((p[9] == 6 && matches!(port, 53 | 443)) || (p[9] == 17 && port == 53))
        }
        Some(6) if p.len() >= 44 => {
            if ready {
                return ipv6;
            }
            let control: Ipv6Addr = "2606:4700:4700::1111".parse().unwrap();
            p[24..40] == control.octets() && p[6] == 6 && p[42..44] == 443u16.to_be_bytes()
        }
        _ => false,
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_control_before_confirmation_then_ipv4_apps() {
        let mut p = vec![0; 40];
        p[0] = 0x45;
        p[9] = 6;
        p[16..20].copy_from_slice(&[8, 8, 8, 8]);
        p[22..24].copy_from_slice(&443u16.to_be_bytes());
        assert!(!allow(&p, false, false));
        assert!(allow(&p, true, false));
        p[16..20].copy_from_slice(&[1, 1, 1, 1]);
        assert!(allow(&p, false, false));
    }
    #[test]
    fn ipv6_application_data_requires_separate_confirmation() {
        let mut p = vec![0; 60];
        p[0] = 0x60;
        p[6] = 6;
        p[24..40].copy_from_slice(&"2001:4860:4860::8888".parse::<Ipv6Addr>().unwrap().octets());
        p[42..44].copy_from_slice(&443u16.to_be_bytes());
        assert!(!allow(&p, false, false));
        assert!(!allow(&p, true, false));
        assert!(allow(&p, true, true));
        p[24..40].copy_from_slice(&"2606:4700:4700::1111".parse::<Ipv6Addr>().unwrap().octets());
        assert!(allow(&p, false, false));
    }
}
// Return a local ICMPv6 no-route error rather than silently blackholing an unconfirmed family.
pub fn ipv6_unreachable(p: &[u8]) -> Option<Vec<u8>> {
    if p.len() < 40 || p[0] >> 4 != 6 {
        return None;
    }
    if !matches!(p[6], 6 | 17) || p[24] == 0xff || (p[24] == 0xfe && p[25] & 0xc0 == 0x80) {
        return None;
    }
    let quote = p.len().min(1232);
    let mut out = vec![0; 48 + quote];
    out[0] = 0x60;
    out[4..6].copy_from_slice(&((8 + quote) as u16).to_be_bytes());
    out[6] = 58;
    out[7] = 64;
    out[8..24].copy_from_slice(&p[24..40]);
    out[24..40].copy_from_slice(&p[8..24]);
    out[40] = 1;
    out[48..].copy_from_slice(&p[..quote]);
    let mut sum = 58u32 + (8 + quote) as u32;
    for part in [&out[8..40], &out[40..]] {
        for c in part.chunks(2) {
            sum += ((c[0] as u32) << 8) + u32::from(*c.get(1).unwrap_or(&0));
        }
    }
    while sum >> 16 != 0 {
        sum = (sum & 65535) + (sum >> 16)
    }
    out[42..44].copy_from_slice(&(!(sum as u16)).to_be_bytes());
    Some(out)
}
#[cfg(test)]
mod ipv6_error_tests {
    use super::*;
    #[test]
    fn explicit_error_has_valid_pseudo_checksum_and_size_bound() {
        let mut p = vec![0; 1600];
        p[0] = 0x60;
        p[6] = 6;
        p[8..24].copy_from_slice(&[1; 16]);
        p[24..40].copy_from_slice(&[2; 16]);
        let out = ipv6_unreachable(&p).unwrap();
        assert_eq!(out.len(), 1280);
        assert_eq!(&out[8..24], &p[24..40]);
        assert_eq!(&out[24..40], &p[8..24]);
        let mut n = 58u32 + (out.len() - 40) as u32;
        for part in [&out[8..40], &out[40..]] {
            for c in part.chunks(2) {
                n += ((c[0] as u32) << 8) + u32::from(*c.get(1).unwrap_or(&0));
            }
        }
        while n >> 16 != 0 {
            n = (n & 65535) + (n >> 16)
        }
        assert_eq!(n, 65535);
        p[6] = 58;
        p[40] = 1;
        assert!(ipv6_unreachable(&p).is_none());
    }
}

pub fn allows_phase(p: &[u8], mask: u8) -> bool {
    if !allow(p, mask & 1 != 0, mask & 2 != 0) {
        return false;
    }
    if mask & 5 != 0 || p[0] >> 4 == 6 {
        return true;
    }
    let h = (p[0] & 15) as usize * 4;
    p[9] == 6 && p.get(h + 2..h + 4) == Some(&443u16.to_be_bytes()[..])
}
#[cfg(test)]
mod phase_tests {
    use super::*;
    #[test]
    fn dns_is_admitted_only_after_control_https() {
        let mut p = vec![0; 40];
        p[0] = 0x45;
        p[9] = 17;
        p[16..20].copy_from_slice(&[1, 1, 1, 1]);
        p[22..24].copy_from_slice(&53u16.to_be_bytes());
        assert!(!allows_phase(&p, 0));
        assert!(allows_phase(&p, 4));
        p[9] = 6;
        p[22..24].copy_from_slice(&853u16.to_be_bytes());
        assert!(!allows_phase(&p, 0));
        assert!(!allows_phase(&p, 4));
        assert!(allows_phase(&p, 1));
    }
    #[test]
    fn control_tls_survives_quarantine_and_user_traffic_waits() {
        let mut p = vec![0; 40];
        p[0] = 0x45;
        p[9] = 6;
        p[16..20].copy_from_slice(&[1, 1, 1, 1]);
        p[22..24].copy_from_slice(&443u16.to_be_bytes());
        assert!(allows_phase(&p, 0));
        p[16..20].copy_from_slice(&[8, 8, 8, 8]);
        assert!(!allows_phase(&p, 4));
        assert!(allows_phase(&p, 1));
    }
}
/// Run-scoped, ordered admission state shared by both transports.
pub struct Gate {
    run: u64,
    mask: u8,
}
impl Gate {
    pub const fn new() -> Self {
        Self { run: 0, mask: 0 }
    }
    pub fn begin(&mut self, run: u64) {
        self.run = run;
        self.mask = 0
    }
    pub fn mask(&self, run: u64) -> u8 {
        if run != 0 && self.run == run {
            self.mask
        } else {
            0
        }
    }
    pub fn enable_dns(&mut self, run: u64) -> bool {
        if run == 0 || self.run != run || self.mask & 1 != 0 {
            return false;
        }
        self.mask |= 4;
        true
    }
    pub fn confirm(&mut self, run: u64, ipv6: bool) -> bool {
        if run == 0 || self.run != run || self.mask != 4 {
            return false;
        }
        self.mask = if ipv6 { 3 } else { 1 };
        true
    }
}
impl Default for Gate {
    fn default() -> Self {
        Self::new()
    }
}
#[cfg(test)]
mod gate_tests {
    use super::*;
    #[test]
    fn uninitialized_transport_cannot_open_dns_or_apps() {
        let mut g = Gate::new();
        assert!(!g.enable_dns(9));
        assert!(!g.confirm(9, false));
        g.begin(9);
        assert!(!g.confirm(9, false));
        assert!(g.enable_dns(9));
        assert!(g.confirm(9, false));
        assert_eq!(g.mask(9), 1)
    }
    #[test]
    fn new_run_rejects_late_callbacks_and_resets_families() {
        let mut g = Gate::new();
        g.begin(1);
        assert!(g.enable_dns(1));
        assert!(g.confirm(1, true));
        g.begin(2);
        assert_eq!(g.mask(2), 0);
        assert!(!g.enable_dns(1));
        assert!(!g.confirm(1, true));
        assert_eq!(g.mask(1), 0);
        assert!(g.enable_dns(2));
        assert!(g.confirm(2, true));
        assert_eq!(g.mask(2), 3)
    }
    #[test]
    fn dns_callback_cannot_reopen_completed_phase() {
        let mut g = Gate::new();
        g.begin(1);
        g.enable_dns(1);
        g.confirm(1, false);
        assert!(!g.enable_dns(1));
        assert!(!g.confirm(1, true));
        assert_eq!(g.mask(1), 1)
    }
}
