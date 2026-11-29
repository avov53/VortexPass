//! Only packets originating at the registered tunnel addresses may leave the VPN.
//! Old sockets may retain a physical-interface source after Android changes its default route.
use std::net::{Ipv4Addr, Ipv6Addr};
#[derive(Default)]
pub struct Scope {
    pub wrong_source: u64,
    pub local_control: u64,
}
impl Scope {
    pub fn allow(&mut self, p: &[u8], v4: Ipv4Addr, v6: Option<Ipv6Addr>) -> bool {
        let (version, source_ok, local) = match p.first().map(|v| v >> 4) {
            Some(4) if p.len() >= 20 => {
                let src = Ipv4Addr::new(p[12], p[13], p[14], p[15]);
                let dst = Ipv4Addr::new(p[16], p[17], p[18], p[19]);
                (
                    4,
                    src == v4,
                    dst.is_multicast()
                        || dst.is_broadcast()
                        || dst.is_loopback()
                        || dst.is_unspecified()
                        || dst.is_link_local(),
                )
            }
            Some(6) if p.len() >= 40 => {
                let src = Ipv6Addr::from(<[u8; 16]>::try_from(&p[8..24]).unwrap());
                let dst = Ipv6Addr::from(<[u8; 16]>::try_from(&p[24..40]).unwrap());
                (
                    6,
                    Some(src) == v6,
                    dst.is_multicast()
                        || dst.is_loopback()
                        || dst.is_unspecified()
                        || dst.is_unicast_link_local(),
                )
            }
            _ => return false,
        };
        let _ = version;
        if local {
            self.local_control += 1;
            return false;
        }
        if !source_ok {
            self.wrong_source += 1;
            return false;
        }
        true
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn ip(src: [u8; 4], dst: [u8; 4]) -> Vec<u8> {
        let mut p = vec![0; 20];
        p[0] = 0x45;
        p[12..16].copy_from_slice(&src);
        p[16..20].copy_from_slice(&dst);
        p
    }
    #[test]
    fn rejects_stale_physical_sockets_but_keeps_registered_tcp_and_dns() {
        let mut s = Scope::default();
        let own = Ipv4Addr::new(172, 16, 0, 2);
        assert!(!s.allow(&ip([192, 168, 1, 5], [1, 1, 1, 1]), own, None));
        assert!(s.allow(&ip(own.octets(), [1, 1, 1, 1]), own, None));
        assert_eq!(s.wrong_source, 1)
    }
    #[test]
    fn ipv6_router_solicitation_never_reaches_peer() {
        let mut p = vec![0; 48];
        p[0] = 0x60;
        p[6] = 58;
        p[8] = 0xfe;
        p[9] = 0x80;
        p[24] = 0xff;
        p[25] = 2;
        p[39] = 2;
        p[40] = 133;
        let mut s = Scope::default();
        assert!(!s.allow(&p, Ipv4Addr::LOCALHOST, None));
        assert_eq!(s.local_control, 1)
    }
    #[test]
    fn ipv6_requires_assigned_address() {
        let own: Ipv6Addr = "2606:4700:110::2".parse().unwrap();
        let mut p = vec![0; 40];
        p[0] = 0x60;
        p[8..24].copy_from_slice(&own.octets());
        p[24..40].copy_from_slice(&"2606:4700:4700::1111".parse::<Ipv6Addr>().unwrap().octets());
        let mut s = Scope::default();
        assert!(s.allow(&p, Ipv4Addr::LOCALHOST, Some(own)));
        assert!(!s.allow(&p, Ipv4Addr::LOCALHOST, None))
    }
}
