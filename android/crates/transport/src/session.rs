//! A WireGuard session owns handshake state, bounded queues and its protected socket.
use crate::{wire_address, Identity};
use boringtun::noise::{errors::WireGuardError, Tunn, TunnResult};
use std::{
    collections::VecDeque,
    io,
    net::SocketAddr,
    time::{Duration, Instant},
};
#[derive(Clone, Default, Debug)]
pub struct Counters {
    pub wire_tx: u64,
    pub wire_rx: u64,
    pub inner_tx: u64,
    pub inner_rx: u64,
    pub invalid: u64,
    pub dropped: u64,
    pub queued: usize,
    pub last_rx_age_ms: u64,
}
pub struct Session {
    wg: Tunn,
    socket: tokio::net::UdpSocket,
    endpoint: SocketAddr,
    pending: VecDeque<Vec<u8>>,
    network: VecDeque<Vec<u8>>,
    packets: VecDeque<Vec<u8>>,
    stats: Counters,
    last_rx: Option<Instant>,
    timer: Instant,
    started: bool,
}
impl Session {
    pub async fn new(
        id: &Identity,
        peer: [u8; 32],
        index: u32,
        socket: tokio::net::UdpSocket,
        endpoint: SocketAddr,
    ) -> io::Result<Self> {
        socket
            .connect(wire_address(socket.local_addr()?, endpoint))
            .await?;
        let mut discard = [0; 65536];
        while socket.try_recv(&mut discard).is_ok() {}
        Ok(Self {
            wg: id.tunnel(peer, index),
            socket,
            endpoint,
            pending: VecDeque::new(),
            network: VecDeque::new(),
            packets: VecDeque::new(),
            stats: Counters::default(),
            last_rx: None,
            timer: Instant::now(),
            started: false,
        })
    }
    #[cfg(unix)]
    pub fn socket_fd(&self)->std::os::fd::RawFd{use std::os::fd::AsRawFd;self.socket.as_raw_fd()}
    pub fn endpoint(&self) -> SocketAddr {
        self.endpoint
    }
    pub fn counters(&self) -> Counters {
        let mut c = self.stats.clone();
        c.queued = self.pending.len() + self.network.len();
        c.last_rx_age_ms = self
            .last_rx
            .map(|t| t.elapsed().as_millis() as u64)
            .unwrap_or(u64::MAX);
        c
    }
    fn network(&mut self, p: Vec<u8>) -> io::Result<()> {
        if self.network.len() >= 64 {
            self.stats.dropped += 1;
            return Err(io::Error::other("WireGuard encrypted queue overflow"));
        }
        self.network.push_back(p);
        Ok(())
    }
    fn flush(&mut self) -> io::Result<()> {
        while let Some(p) = self.network.front() {
            match self.socket.try_send(p) {
                Ok(n) if n == p.len() => {
                    self.stats.wire_tx += n as u64;
                    self.network.pop_front();
                }
                Err(e) if e.kind() == io::ErrorKind::WouldBlock => break,
                Err(e) => return Err(e),
                _ => return Err(io::Error::other("partial UDP send")),
            }
        }
        Ok(())
    }
    pub fn send_ip(&mut self, p: &[u8]) -> io::Result<()> {
        if p.len() > 65535 || p.is_empty() {
            return Err(io::Error::other("invalid inner packet"));
        }
        if self.pending.len() >= 64 {
            self.stats.dropped += 1;
            return Err(io::Error::other("WireGuard IP queue overflow"));
        }
        self.stats.inner_tx += 1;
        self.pending.push_back(p.to_vec());
        self.poll()
    }
    pub fn poll(&mut self) -> io::Result<()> {
        let mut out = [0u8; 65536];
        let mut input = [0u8; 65536];
        if !self.started {
            self.started = true;
            if let TunnResult::WriteToNetwork(p) =
                self.wg.format_handshake_initiation(&mut out, false)
            {
                let p = p.to_vec();
                self.network(p)?;
            }
        }
        self.flush()?;
        for _ in 0..64 {
            let n = match self.socket.try_recv(&mut input) {
                Ok(n) => n,
                Err(e) if e.kind() == io::ErrorKind::WouldBlock => break,
                Err(e) => return Err(e),
            };
            self.stats.wire_rx += n as u64;
            let mut first = true;
            let mut valid = true;
            for _ in 0..128 {
                let result = self.wg.decapsulate(
                    Some(self.endpoint.ip()),
                    if first { &input[..n] } else { &[] },
                    &mut out,
                );
                first = false;
                match result {
                    TunnResult::WriteToNetwork(p) => {
                        let p = p.to_vec();
                        self.network(p)?;
                    }
                    TunnResult::WriteToTunnelV4(p, _) | TunnResult::WriteToTunnelV6(p, _) => {
                        if self.packets.len() >= 128 {
                            self.stats.dropped += 1;
                            return Err(io::Error::other("WireGuard receive queue overflow"));
                        }
                        self.stats.inner_rx += 1;
                        self.packets.push_back(p.to_vec());
                    }
                    TunnResult::Err(WireGuardError::ConnectionExpired) => {
                        return Err(io::Error::other("WireGuard connection expired"))
                    }
                    TunnResult::Err(_) => {
                        self.stats.invalid += 1;
                        valid = false;
                        break;
                    }
                    TunnResult::Done => break,
                }
            }
            if valid {
                self.last_rx = Some(Instant::now())
            }
        }
        if self.wg.time_since_last_handshake().is_some() {
            while let Some(p) = self.pending.pop_front() {
                match self.wg.encapsulate(&p, &mut out) {
                    TunnResult::WriteToNetwork(v) => {
                        let v = v.to_vec();
                        self.network(v)?;
                    }
                    TunnResult::Err(_) => {
                        self.stats.dropped += 1;
                        return Err(io::Error::other("WireGuard encapsulation error"));
                    }
                    _ => {}
                }
            }
        }
        if self.timer.elapsed() >= Duration::from_millis(250) {
            self.timer = Instant::now();
            match self.wg.update_timers(&mut out) {
                TunnResult::WriteToNetwork(p) => {
                    let p = p.to_vec();
                    self.network(p)?;
                }
                TunnResult::Err(WireGuardError::ConnectionExpired) => {
                    return Err(io::Error::other("WireGuard connection expired"))
                }
                _ => {}
            }
        }
        self.flush()
    }
    pub fn try_recv_ip(&mut self) -> io::Result<Option<Vec<u8>>> {
        if let Some(p)=self.packets.pop_front(){return Ok(Some(p))}
        self.poll()?;
        Ok(self.packets.pop_front())
    }
    pub async fn recv_ip(&mut self) -> io::Result<Vec<u8>> {
        loop {
            if let Some(p) = self.try_recv_ip()? {
                return Ok(p);
            }
            tokio::select! {r=self.socket.readable()=>{r?;},_=tokio::time::sleep(Duration::from_millis(250))=>{}}
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[tokio::test]
    async fn same_session_keeps_queued_first_packet() {
        let a = Identity::generate();
        let b = Identity::generate();
        let server = tokio::net::UdpSocket::bind("127.0.0.1:0").await.unwrap();
        let addr = server.local_addr().unwrap();
        let peer = a.public_key();
        let key = b.public_key();
        let job = tokio::spawn(async move {
            let mut wg = b.tunnel(peer, 17);
            let mut input = [0; 65536];
            let mut out = [0; 65536];
            for _ in 0..8 {
                let (n, client) = server.recv_from(&mut input).await.unwrap();
                let mut first = true;
                loop {
                    match wg.decapsulate(
                        Some(client.ip()),
                        if first {
                            first = false;
                            &input[..n]
                        } else {
                            &[]
                        },
                        &mut out,
                    ) {
                        TunnResult::WriteToNetwork(p) => {
                            server.send_to(p, client).await.unwrap();
                        }
                        TunnResult::WriteToTunnelV4(p, _) => {
                            let copy = p.to_vec();
                            if let TunnResult::WriteToNetwork(v) = wg.encapsulate(&copy, &mut out) {
                                server.send_to(v, client).await.unwrap();
                            }
                            break;
                        }
                        _ => break,
                    }
                }
            }
        });
        let socket = tokio::net::UdpSocket::bind("127.0.0.1:0").await.unwrap();
        let mut session = Session::new(&a, key, 7, socket, addr).await.unwrap();
        let mut ip = vec![0; 20];
        ip[0] = 0x45;
        ip[2..4].copy_from_slice(&20u16.to_be_bytes());
        session.send_ip(&ip).unwrap();
        assert_eq!(
            tokio::time::timeout(Duration::from_secs(3), session.recv_ip())
                .await
                .unwrap()
                .unwrap(),
            ip
        );
        session.send_ip(&ip).unwrap();
        assert_eq!(
            tokio::time::timeout(Duration::from_secs(3), session.recv_ip())
                .await
                .unwrap()
                .unwrap(),
            ip
        );
        assert_eq!(session.counters().inner_rx, 2);
        job.abort();
    }
}
