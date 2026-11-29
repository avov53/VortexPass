//! Packet-preserving writes to a nonblocking Android TUN. Never retry a partial packet as a stream.
use std::{
    collections::VecDeque,
    io::{self, Write},
};
pub fn flush<W: Write>(
    writer: &mut W,
    queue: &mut VecDeque<Vec<u8>>,
    packets: &mut u64,
    bytes: &mut u64,
) -> Result<(), String> {
    while let Some(p) = queue.front() {
        match writer.write(p) {
            Ok(n) if n == p.len() => {
                *packets += 1;
                *bytes += n as u64;
                queue.pop_front();
            }
            Err(e) if e.kind() == io::ErrorKind::WouldBlock => break,
            Err(e) if e.kind() == io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(format!("TUN write: {e}")),
            _ => return Err("Неполная запись пакета TUN".into()),
        }
    }
    Ok(())
}
#[cfg(test)]
mod tests {
    use super::*;
    struct Writer {
        step: u8,
        got: Vec<Vec<u8>>,
        short: bool,
    }
    impl Write for Writer {
        fn write(&mut self, p: &[u8]) -> io::Result<usize> {
            self.step += 1;
            match self.step {
                1 => Err(io::ErrorKind::Interrupted.into()),
                2 => Err(io::ErrorKind::WouldBlock.into()),
                _ => {
                    self.got.push(p.to_vec());
                    Ok(if self.short { p.len() - 1 } else { p.len() })
                }
            }
        }
        fn flush(&mut self) -> io::Result<()> {
            Ok(())
        }
    }
    #[test]
    fn backpressure_retains_whole_packets_then_preserves_order() {
        let mut q = VecDeque::from([vec![0x45; 20], vec![0x60; 40]]);
        let mut w = Writer {
            step: 0,
            got: vec![],
            short: false,
        };
        let (mut count, mut bytes) = (0, 0);
        flush(&mut w, &mut q, &mut count, &mut bytes).unwrap();
        assert_eq!((q.len(), count, bytes), (2, 0, 0));
        flush(&mut w, &mut q, &mut count, &mut bytes).unwrap();
        assert_eq!((q.len(), count, bytes), (0, 2, 60));
        assert_eq!(w.got, vec![vec![0x45; 20], vec![0x60; 40]])
    }
    #[test]
    fn short_packet_is_fatal_not_resumed_as_another_packet() {
        let mut q = VecDeque::from([vec![0x45; 20]]);
        let mut w = Writer {
            step: 2,
            got: vec![],
            short: true,
        };
        let (mut count, mut bytes) = (0, 0);
        assert!(flush(&mut w, &mut q, &mut count, &mut bytes).is_err());
        assert_eq!((q.len(), count, bytes), (1, 0, 0));
        assert_eq!(w.got.len(), 1)
    }
}
