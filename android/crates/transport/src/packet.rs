//! Validate packet boundaries and materialize checksums before an Android packet leaves TUN.
//! Handles complete TCP/UDP datagrams; fragmented packets keep their transport checksum.
#[derive(Default, Debug)]
pub struct Audit {
    pub ipv4: u64,
    pub ipv6: u64,
    pub ip_fixed: u64,
    pub transport_fixed: u64,
    pub malformed: u64,
}
fn sum(p: &[u8]) -> u32 {
    p.chunks(2)
        .map(|x| ((x[0] as u32) << 8) + u32::from(*x.get(1).unwrap_or(&0)))
        .sum()
}
fn finish(mut n: u32) -> u16 {
    while n >> 16 != 0 {
        n = (n & 65535) + (n >> 16)
    }
    !(n as u16)
}
pub fn prepare(p: &mut [u8], a: &mut Audit) -> bool {
    let valid = prepare_inner(p, a);
    if !valid {
        a.malformed += 1
    }
    valid
}
fn prepare_inner(p: &mut [u8], a: &mut Audit) -> bool {
    if p.is_empty() {
        return false;
    }
    let (h, proto, pseudo) = match p[0] >> 4 {
        4 => {
            a.ipv4 += 1;
            if p.len() < 20 {
                return false;
            }
            let h = (p[0] & 15) as usize * 4;
            if h < 20 || h > p.len() || u16::from_be_bytes([p[2], p[3]]) as usize != p.len() {
                return false;
            }
            if finish(sum(&p[..h])) != 0 {
                p[10..12].fill(0);
                let s = finish(sum(&p[..h]));
                p[10..12].copy_from_slice(&s.to_be_bytes());
                a.ip_fixed += 1
            }
            if p[6] & 0x3f != 0 || p[7] != 0 {
                return true;
            }
            (
                h,
                p[9],
                sum(&p[12..20]) + p[9] as u32 + (p.len() - h) as u32,
            )
        }
        6 => {
            a.ipv6 += 1;
            if p.len() < 40 || u16::from_be_bytes([p[4], p[5]]) as usize + 40 != p.len() {
                return false;
            }
            (
                40,
                p[6],
                sum(&p[8..40]) + p[6] as u32 + (p.len() - 40) as u32,
            )
        }
        _ => return false,
    };
    let offset = match proto {
        6 => {
            if p.len() < h + 20 {
                return false;
            }
            let tcp_h = (p[h + 12] >> 4) as usize * 4;
            if tcp_h < 20 || h + tcp_h > p.len() {
                return false;
            }
            16
        }
        17 => {
            if p.len() < h + 8 || u16::from_be_bytes([p[h + 4], p[h + 5]]) as usize != p.len() - h {
                return false;
            }
            6
        }
        _ => return true,
    };
    if finish(pseudo + sum(&p[h..])) != 0 {
        p[h + offset..h + offset + 2].fill(0);
        let mut s = finish(pseudo + sum(&p[h..]));
        if proto == 17 && s == 0 {
            s = 65535
        }
        p[h + offset..h + offset + 2].copy_from_slice(&s.to_be_bytes());
        a.transport_fixed += 1
    }
    true
}
#[cfg(test)]
mod tests {
    use super::*;
    fn syn() -> Vec<u8> {
        let mut p = vec![0; 60];
        p[0] = 0x45;
        p[2..4].copy_from_slice(&60u16.to_be_bytes());
        p[8] = 64;
        p[9] = 6;
        p[12..16].copy_from_slice(&[172, 16, 0, 2]);
        p[16..20].copy_from_slice(&[1, 1, 1, 1]);
        p[20..22].copy_from_slice(&46698u16.to_be_bytes());
        p[22..24].copy_from_slice(&443u16.to_be_bytes());
        p[32] = 0xa0;
        p[33] = 2;
        p[34..36].copy_from_slice(&65535u16.to_be_bytes());
        p
    }
    #[test]
    fn partial_offload_syn_repaired_without_changing_options_or_sequence() {
        let mut p = syn();
        p[36] = 0x12;
        p[40..].fill(1);
        let original = p.clone();
        let mut a = Audit::default();
        assert!(prepare(&mut p, &mut a));
        assert_eq!((a.ip_fixed, a.transport_fixed), (1, 1));
        assert_eq!(finish(sum(&p[..20])), 0);
        assert_eq!(finish(sum(&p[12..20]) + 6 + 40 + sum(&p[20..])), 0);
        assert_eq!(&p[40..], &original[40..]);
        let valid = p.clone();
        assert!(prepare(&mut p, &mut a));
        assert_eq!(p, valid);
        assert_eq!(a.transport_fixed, 1)
    }
    #[test]
    fn malformed_lengths_rejected_and_fragments_not_rechecksummed() {
        let mut p = syn();
        p[3] = 61;
        let mut a = Audit::default();
        assert!(!prepare(&mut p, &mut a));
        p[3] = 60;
        p[6] = 0x20;
        assert!(prepare(&mut p, &mut a));
        assert_eq!(a.transport_fixed, 0)
    }
    #[test]
    fn ipv6_udp_zero_checksum_materialized() {
        let mut p = vec![0; 48];
        p[0] = 0x60;
        p[5] = 8;
        p[6] = 17;
        p[7] = 64;
        p[23] = 1;
        p[39] = 2;
        p[44..46].copy_from_slice(&8u16.to_be_bytes());
        let mut a = Audit::default();
        assert!(prepare(&mut p, &mut a));
        assert_eq!(a.transport_fixed, 1);
        assert_eq!(finish(sum(&p[8..40]) + 17 + 8 + sum(&p[40..])), 0)
    }
}
