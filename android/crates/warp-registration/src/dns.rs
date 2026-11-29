//! Bounded DNS A parser: validate transaction and questions, follow answer CNAMEs without flattening unrelated addresses.
use std::net::Ipv4Addr;
fn name(b: &[u8], pos: &mut usize) -> Result<String, &'static str> {
    let mut p = *pos;
    let mut end = None;
    let mut out = Vec::new();
    let mut seen = Vec::new();
    for _ in 0..64 {
        if seen.contains(&p) {
            return Err("CNAME pointer loop");
        }
        seen.push(p);
        let n = *b.get(p).ok_or("DNS truncated")? as usize;
        p += 1;
        if n == 0 {
            *pos = end.unwrap_or(p);
            return Ok(out.join(".").to_ascii_lowercase());
        }
        if n & 192 == 192 {
            let v = *b.get(p).ok_or("DNS pointer")? as usize;
            if end.is_none() {
                end = Some(p + 1)
            }
            p = ((n & 63) << 8) | v;
            continue;
        }
        if n > 63 {
            return Err("DNS label");
        }
        let label = b.get(p..p + n).ok_or("DNS label bound")?;
        out.push(
            std::str::from_utf8(label)
                .map_err(|_| "DNS label encoding")?
                .to_owned(),
        );
        p += n;
    }
    Err("DNS name depth")
}
pub fn query(id: u16) -> Vec<u8> {
    let mut b = vec![0; 12];
    b[..2].copy_from_slice(&id.to_be_bytes());
    b[2] = 1;
    b[5] = 1;
    for l in "api.cloudflareclient.com".split('.') {
        b.push(l.len() as u8);
        b.extend_from_slice(l.as_bytes())
    }
    b.extend_from_slice(&[0, 0, 1, 0, 1]);
    b
}
pub fn parse(b: &[u8], id: u16) -> Result<Vec<Ipv4Addr>, &'static str> {
    if b.len() < 12 || b[..2] != id.to_be_bytes() || b[2] & 128 == 0 {
        return Err("DNS transaction");
    }
    if b[2] & 2 != 0 {
        return Err("DNS truncated UDP");
    }
    if b[3] & 15 == 3 {
        return Err("NXDOMAIN");
    }
    if b[3] & 15 != 0 {
        return Err("DNS server error");
    }
    let q = u16::from_be_bytes([b[4], b[5]]);
    if q != 1 {
        return Err("DNS question count");
    }
    let mut p = 12;
    let asked = name(b, &mut p)?;
    if asked != "api.cloudflareclient.com" || b.get(p..p + 4) != Some(&[0, 1, 0, 1]) {
        return Err("DNS question mismatch");
    }
    p += 4;
    let count = u16::from_be_bytes([b[6], b[7]]) as usize;
    if count > 128 {
        return Err("DNS answer count");
    }
    let mut aliases = vec![];
    let mut addresses = vec![];
    for _ in 0..count {
        let host = name(b, &mut p)?;
        let h = b.get(p..p + 10).ok_or("DNS RR header")?;
        let kind = u16::from_be_bytes([h[0], h[1]]);
        let class = u16::from_be_bytes([h[2], h[3]]);
        let len = u16::from_be_bytes([h[8], h[9]]) as usize;
        p += 10;
        let data = b.get(p..p + len).ok_or("DNS RR bounds")?;
        if class == 1 {
            if kind == 1 && len == 4 {
                let ip = Ipv4Addr::new(data[0], data[1], data[2], data[3]);
                if !ip.is_private()
                    && !ip.is_loopback()
                    && !ip.is_unspecified()
                    && !ip.is_multicast()
                    && !ip.is_link_local()
                {
                    addresses.push((host, ip))
                }
            } else if kind == 5 {
                let mut next = p;
                aliases.push((host, name(b, &mut next)?));
            }
        }
        p += len;
    }
    let mut allowed = vec![asked];
    for _ in 0..32 {
        let mut added = false;
        for (a, b) in &aliases {
            if allowed.contains(a) && !allowed.contains(b) {
                allowed.push(b.clone());
                added = true
            }
        }
        if !added {
            break;
        }
    }
    let mut ips = vec![];
    for (h, ip) in addresses {
        if allowed.contains(&h) && !ips.contains(&ip) {
            ips.push(ip)
        }
    }
    if ips.is_empty() {
        Err("NODATA")
    } else {
        Ok(ips)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn a_and_transaction() {
        let mut q = query(77);
        q[2] = 0x81;
        q[3] = 0x80;
        q[7] = 1;
        q.extend_from_slice(&[0xc0, 12, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4, 162, 159, 137, 105]);
        assert_eq!(parse(&q, 77).unwrap().len(), 1);
        assert_eq!(parse(&q, 76), Err("DNS transaction"));
        q[2] |= 2;
        assert_eq!(parse(&q, 77), Err("DNS truncated UDP"));
    }
    #[test]
    fn cname_chain() {
        let mut q = query(9);
        q[2] = 0x81;
        q[3] = 0x80;
        q[7] = 2;
        let target = [4, b'e', b'd', b'g', b'e', 0];
        q.extend_from_slice(&[0xc0, 12, 0, 5, 0, 1, 0, 0, 0, 30, 0, 6]);
        q.extend(target);
        q.extend(target);
        q.extend_from_slice(&[0, 1, 0, 1, 0, 0, 0, 30, 0, 4, 162, 159, 1, 2]);
        assert_eq!(parse(&q, 9).unwrap()[0], Ipv4Addr::new(162, 159, 1, 2));
    }
    #[test]
    fn truncated_and_negative() {
        assert!(parse(&[0; 4], 9).is_err());
        let mut q = query(9);
        q[2] = 0x81;
        q[3] = 0x83;
        assert_eq!(parse(&q, 9), Err("NXDOMAIN"));
    }
}
