//! Narrow IPv4 UDP DNS bridge. Preserves query IDs/questions, never logs names or payloads.
const SERVERS: [[u8; 4]; 2] = [[1, 1, 1, 1], [1, 0, 0, 1]];
fn u16be(p: &[u8]) -> u16 {
    u16::from_be_bytes([p[0], p[1]])
}
pub fn question_end(d: &[u8]) -> Option<usize> {
    if d.len() < 12 || u16be(&d[4..6]) != 1 {
        return None;
    }
    let mut p = 12;
    for _ in 0..128 {
        let n = *d.get(p)? as usize;
        p += 1;
        if n == 0 {
            return (p + 4 <= d.len()).then_some(p + 4);
        }
        if n > 63 || p + n > d.len() {
            return None;
        }
        p += n;
    }
    None
}
pub fn query(packet: &[u8]) -> Option<&[u8]> {
    if packet.len() < 40 || packet[0] >> 4 != 4 || packet[9] != 17 {
        return None;
    }
    let h = (packet[0] & 15) as usize * 4;
    if h < 20
        || h + 20 > packet.len()
        || packet[6] & 0x3f != 0
        || packet[7] != 0
        || !SERVERS.contains(&packet[16..20].try_into().ok()?)
    {
        return None;
    }
    let len = u16be(&packet[h + 4..h + 6]) as usize;
    if u16be(&packet[h + 2..h + 4]) != 53 || len < 20 || h + len > packet.len() || len > 4104 {
        return None;
    }
    if u16be(&packet[2..4]) as usize != h + len {
        return None;
    }
    let q = &packet[h + 8..h + len];
    if q[2] & 128 != 0 || question_end(q).is_none() {
        return None;
    }
    Some(q)
}
fn udp_limit(query: &[u8]) -> usize {
    let Some(mut p) = question_end(query) else {
        return 512;
    };
    for _ in 0..u16be(&query[10..12]).min(16) {
        loop {
            let Some(&n) = query.get(p) else { return 512 };
            p += 1;
            if n == 0 {
                break;
            }
            if n & 0xc0 == 0xc0 {
                p += 1;
                break;
            }
            if n > 63 {
                return 512;
            }
            p += n as usize;
            if p > query.len() {
                return 512;
            }
        }
        if p + 10 > query.len() {
            return 512;
        }
        let kind = u16be(&query[p..p + 2]);
        let size = u16be(&query[p + 2..p + 4]) as usize;
        let len = u16be(&query[p + 8..p + 10]) as usize;
        if p + 10 + len > query.len() {
            return 512;
        }
        if kind == 41 {
            return size.clamp(512, 1232);
        }
        p += 10 + len;
    }
    512
}
fn checksum(bytes: &[u8]) -> u16 {
    let mut sum = 0u32;
    for c in bytes.chunks(2) {
        sum += ((c[0] as u32) << 8) + u32::from(*c.get(1).unwrap_or(&0));
    }
    while sum >> 16 != 0 {
        sum = (sum & 65535) + (sum >> 16)
    }
    !(sum as u16)
}
pub fn response(original: &[u8], answer: &[u8]) -> Option<Vec<u8>> {
    let q = query(original)?;
    let end = question_end(q)?;
    let mut dns = if answer.is_empty() {
        let mut e = q[..end].to_vec();
        e[2] = (q[2] & 1) | 128;
        e[3] = 0x82;
        e[6..12].fill(0);
        e
    } else {
        let aend = question_end(answer)?;
        if answer.len() > 4096
            || answer[..2] != q[..2]
            || answer[2] & 128 == 0
            || answer[12..aend] != q[12..end]
        {
            return None;
        }
        answer.to_vec()
    };
    if dns.len() > udp_limit(q) {
        dns.truncate(question_end(&dns)?);
        dns[2] |= 2;
        dns[6..12].fill(0)
    }
    let h = (original[0] & 15) as usize * 4;
    let mut out = vec![0; 28 + dns.len()];
    out[0] = 0x45;
    let total = out.len() as u16;
    out[2..4].copy_from_slice(&total.to_be_bytes());
    out[8] = 64;
    out[9] = 17;
    out[12..16].copy_from_slice(&original[16..20]);
    out[16..20].copy_from_slice(&original[12..16]);
    out[20..22].copy_from_slice(&53u16.to_be_bytes());
    out[22..24].copy_from_slice(&original[h..h + 2]);
    let len = (8 + dns.len()) as u16;
    out[24..26].copy_from_slice(&len.to_be_bytes());
    out[28..].copy_from_slice(&dns);
    let ip = checksum(&out[..20]);
    out[10..12].copy_from_slice(&ip.to_be_bytes());
    let mut pseudo = out[12..20].to_vec();
    pseudo.extend_from_slice(&[0, 17]);
    pseudo.extend_from_slice(&len.to_be_bytes());
    pseudo.extend_from_slice(&out[20..]);
    let udp = checksum(&pseudo);
    out[26..28].copy_from_slice(&(if udp == 0 { 65535 } else { udp }).to_be_bytes());
    Some(out)
}
#[cfg(test)]
mod tests {
    use super::*;
    pub(super) fn fixture() -> Vec<u8> {
        let q = [
            0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, b'a', 0, 0, 1, 0, 1,
        ];
        let mut p = vec![0; 28 + q.len()];
        p[0] = 0x45;
        let total = p.len() as u16;
        p[2..4].copy_from_slice(&total.to_be_bytes());
        p[9] = 17;
        p[12..16].copy_from_slice(&[172, 16, 0, 2]);
        p[16..20].copy_from_slice(&[1, 1, 1, 1]);
        p[20..22].copy_from_slice(&53000u16.to_be_bytes());
        p[22..24].copy_from_slice(&53u16.to_be_bytes());
        p[24..26].copy_from_slice(&((8 + q.len()) as u16).to_be_bytes());
        p[28..].copy_from_slice(&q);
        p
    }
    #[test]
    fn response_has_valid_ip_udp_and_original_id() {
        let p = fixture();
        let r = response(&p, &[]).unwrap();
        assert_eq!(checksum(&r[..20]), 0);
        let mut pseudo = r[12..20].to_vec();
        pseudo.extend([0, 17]);
        pseudo.extend_from_slice(&r[24..26]);
        pseudo.extend_from_slice(&r[20..]);
        assert_eq!(checksum(&pseudo), 0);
        assert_eq!(&r[28..30], &[0x12, 0x34]);
        assert_eq!(r[31] & 15, 2)
    }
    #[test]
    fn never_handles_other_destinations_or_forged_reply() {
        let mut p = fixture();
        let mut a = query(&p).unwrap().to_vec();
        a[0] ^= 1;
        a[2] |= 128;
        assert!(response(&p, &a).is_none());
        p[16] = 8;
        assert!(query(&p).is_none())
    }
}

#[cfg(test)]
mod regression {
    use super::*;
    #[test]
    fn authentic_a_response_keeps_question_and_address() {
        let p = super::tests::fixture();
        let mut answer = query(&p).unwrap().to_vec();
        answer[2] = 0x81;
        answer[3] = 0x80;
        answer[7] = 1;
        answer.extend_from_slice(&[0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 1, 1, 1, 1]);
        let packet = response(&p, &answer).unwrap();
        assert_eq!(&packet[28..], answer);
        assert_eq!(&packet[12..20], &[1, 1, 1, 1, 172, 16, 0, 2]);
        assert_eq!(checksum(&packet[..20]), 0)
    }
    #[test]
    fn oversized_answer_requests_tcp_instead_of_emitting_partial_rr() {
        let p = super::tests::fixture();
        let mut answer = query(&p).unwrap().to_vec();
        answer[2] = 0x81;
        answer[3] = 0x80;
        answer[7] = 5;
        for _ in 0..5 {
            answer.extend_from_slice(&[0xc0, 0x0c, 0, 16, 0, 1, 0, 0, 0, 60, 1, 0, 255]);
            answer.extend_from_slice(&[b'x'; 255]);
        }
        let packet = response(&p, &answer).unwrap();
        assert_eq!(packet[30] & 2, 2);
        assert_eq!(&packet[34..40], &[0; 6]);
        assert_eq!(packet.len(), 28 + question_end(query(&p).unwrap()).unwrap());
    }
    #[test]
    fn ignores_fragments_and_invalid_ip_lengths() {
        let mut p = super::tests::fixture();
        p[6] = 0x20;
        assert!(query(&p).is_none());
        p[6] = 0;
        p[3] = 0;
        assert!(query(&p).is_none())
    }
    #[test]
    fn advertised_edns_size_is_bounded() {
        let p = super::tests::fixture();
        let mut q = query(&p).unwrap().to_vec();
        assert_eq!(udp_limit(&q), 512);
        q[11] = 1;
        q.extend_from_slice(&[0, 0, 41, 0x10, 0, 0, 0, 0, 0, 0, 0]);
        assert_eq!(udp_limit(&q), 1232);
        let end=question_end(&q).unwrap();q[end + 3] = 2;
        q[end + 4] = 0;
        assert_eq!(udp_limit(&q), 512)
    }
}

