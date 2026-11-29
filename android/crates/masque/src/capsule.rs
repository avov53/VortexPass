//! CONNECT-IP capsule codec. Wire format cross-checked against usque-rs
//! a538e49a9cebde8323477d042026924c64e26121 (MIT, UPSTREAM-LICENSE).
use bytes::{Buf, Bytes, BytesMut};
fn varint(b: &[u8]) -> Option<(u64, usize)> {
    let first = *b.first()?;
    let n = 1usize << (first >> 6);
    if b.len() < n {
        return None;
    }
    let mut v = (first & 63) as u64;
    for c in &b[1..n] {
        v = (v << 8) | u64::from(*c)
    }
    Some((v, n))
}
fn put(out: &mut Vec<u8>, v: usize) {
    if v < 64 {
        out.push(v as u8)
    } else if v < 16384 {
        out.extend_from_slice(&((v as u16) | 0x4000).to_be_bytes())
    } else {
        out.extend_from_slice(&((v as u32) | 0x80000000).to_be_bytes())
    }
}
pub fn encode(ip: &[u8]) -> Result<Bytes, &'static str> {
    if ip.len() > 65535 {
        return Err("IP too large");
    }
    let mut out = vec![0];
    put(&mut out, ip.len());
    out.extend_from_slice(ip);
    Ok(out.into())
}
#[derive(Default)]
pub struct Decoder {
    buffer: BytesMut,
}
impl Decoder {
    pub fn push(&mut self, data: &[u8]) -> Result<(), &'static str> {
        if self.buffer.len() + data.len() > 131072 {
            return Err("Capsule receive bound");
        }
        self.buffer.extend_from_slice(data);
        Ok(())
    }
    pub fn next_packet(&mut self) -> Result<Option<Bytes>, &'static str> {
        loop {
            let Some((kind, k)) = varint(&self.buffer) else {
                return Ok(None);
            };
            let Some((len, l)) = varint(&self.buffer[k..]) else {
                return Ok(None);
            };
            if len > 65535 {
                return Err("Capsule length bound");
            }
            let total = k + l + len as usize;
            if self.buffer.len() < total {
                return Ok(None);
            }
            let mut frame = self.buffer.split_to(total);
            frame.advance(k + l);
            if kind == 0 {
                let ip = frame.freeze();
                if matches!(ip.first().map(|v| v >> 4), Some(4 | 6)) {
                    return Ok(Some(ip));
                }
                return Err("Invalid IP capsule");
            }
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn split_headers_and_large_packets() {
        for n in [20, 64, 1280, 65535] {
            let mut ip = vec![0; n];
            ip[0] = 0x45;
            let frame = encode(&ip).unwrap();
            let mut d = Decoder::default();
            for b in frame {
                d.push(&[b]).unwrap();
                if let Some(p) = d.next_packet().unwrap() {
                    assert_eq!(p.as_ref(), ip);
                }
            }
        }
    }
    #[test]
    fn oversized_frame_rejected() {
        let mut d = Decoder::default();
        let mut f = vec![0];
        put(&mut f, 999999);
        d.push(&f).unwrap();
        assert!(d.next_packet().is_err())
    }
}
