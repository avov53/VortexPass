//! Header-only diagnostics. No addresses, DNS names, sequence numbers or payload are exported.
pub fn describe(p: &[u8], expected: [u8; 4]) -> Option<String> {
    let version = *p.first()? >> 4;
    let (h, proto, source, kind, ttl) = match version {
        4 => {
            if p.len() < 20 {
                return None;
            }
            let h = (p[0] & 15) as usize * 4;
            if h < 20 || h > p.len() {
                return None;
            }
            let dst = &p[16..20];
            let kind = if dst == [1, 1, 1, 1] {
                "trace-or-doh"
            } else if dst == [1, 0, 0, 1] {
                "dns-backup"
            } else if dst == [162, 159, 198, 2] {
                "outer-masque-LOOP"
            } else {
                "other"
            };
            (
                h,
                p[9],
                if p[12..16] == expected {
                    "registered"
                } else {
                    "DIFFERENT"
                },
                kind,
                p[8],
            )
        }
        6 => {
            if p.len() < 40 {
                return None;
            }
            (40, p[6], "ipv6", "other", p[7])
        }
        _ => return None,
    };
    let base = format!(
        "IPv{version} len={} hop={ttl} proto={proto} source={source} destination={kind}",
        p.len()
    );
    match proto {
        6 => {
            let t = p.get(h..)?;
            if t.len() < 20 {
                return None;
            }
            let th = (t[12] >> 4) as usize * 4;
            if th < 20 || th > t.len() {
                return None;
            }
            let mut mss = 0;
            let mut scale = None;
            let mut i = 20;
            while i < th {
                let k = t[i];
                if k == 0 {
                    break;
                }
                if k == 1 {
                    i += 1;
                    continue;
                }
                let n = *t.get(i + 1)? as usize;
                if n < 2 || i + n > th {
                    return None;
                }
                if k == 2 && n == 4 {
                    mss = u16::from_be_bytes([t[i + 2], t[i + 3]])
                }
                if k == 3 && n == 3 {
                    scale = Some(t[i + 2])
                }
                i += n
            }
            Some(format!("{base} TCP local={} remote={} flags=0x{:02x} header={th} data={} window={} mss={mss} scale={scale:?}",u16::from_be_bytes([t[0],t[1]]),u16::from_be_bytes([t[2],t[3]]),t[13],t.len()-th,u16::from_be_bytes([t[14],t[15]])))
        }
        1 | 58 => {
            let t = p.get(h..h + 2)?;
            Some(format!("{base} ICMP type={} code={}", t[0], t[1]))
        }
        _ => None,
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn syn_metadata_has_no_payload_or_addresses() {
        let mut p = vec![0; 44];
        p[0] = 0x45;
        p[9] = 6;
        p[12..16].copy_from_slice(&[172, 16, 0, 2]);
        p[16..20].copy_from_slice(&[1, 1, 1, 1]);
        p[32] = 0x50;
        p[33] = 2;
        p[40..].copy_from_slice(b"SECR");
        let s = describe(&p, [172, 16, 0, 2]).unwrap();
        assert!(s.contains("flags=0x02"));
        assert!(s.contains("source=registered"));
        assert!(!s.contains("SECR"));
        assert!(!s.contains("172.16"));
        assert!(!s.contains("1.1.1.1"))
    }
    #[test]
    fn truncation_never_panics() {
        for n in 0..100 {
            let mut p = vec![0; n];
            if n > 0 {
                p[0] = 0x45
            }
            if n > 9 {
                p[9] = 6
            }
            let _ = describe(&p, [0; 4]);
        }
    }
}
