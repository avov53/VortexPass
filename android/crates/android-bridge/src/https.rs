use smoltcp::{
    iface::{Config, Interface, SocketSet},
    phy::{self, Device, DeviceCapabilities, Medium},
    socket::tcp,
    time::Instant,
    wire::{HardwareAddress, IpAddress, IpCidr, Ipv4Address},
};
use std::{
    collections::VecDeque,
    io::{Read, Write},
    time::{Duration, Instant as Clock},
};
use vp_warp_registration::Registration;
struct Packets {
    rx: VecDeque<Vec<u8>>,
    tx: VecDeque<Vec<u8>>,
}
struct Rx(Vec<u8>);
struct Tx<'a>(&'a mut VecDeque<Vec<u8>>);
impl phy::RxToken for Rx {
    fn consume<R, F: FnOnce(&[u8]) -> R>(self, f: F) -> R {
        f(&self.0)
    }
}
impl phy::TxToken for Tx<'_> {
    fn consume<R, F: FnOnce(&mut [u8]) -> R>(self, n: usize, f: F) -> R {
        let mut b = vec![0; n];
        let r = f(&mut b);
        self.0.push_back(b);
        r
    }
}
impl Device for Packets {
    type RxToken<'a> = Rx;
    type TxToken<'a> = Tx<'a>;
    fn receive(&mut self, _: Instant) -> Option<(Rx, Tx<'_>)> {
        self.rx.pop_front().map(|b| (Rx(b), Tx(&mut self.tx)))
    }
    fn transmit(&mut self, _: Instant) -> Option<Tx<'_>> {
        Some(Tx(&mut self.tx))
    }
    fn capabilities(&self) -> DeviceCapabilities {
        let mut c = DeviceCapabilities::default();
        c.medium = Medium::Ip;
        c.max_transmission_unit = 1280;
        c
    }
}
pub async fn verify(
    r: &Registration,
    udp: tokio::net::UdpSocket,
) -> Result<(), Box<dyn std::error::Error>> {
    let (peer, endpoint) = r.peer().map_err(|_| "peer")?;
    let mut session =
        vp_transport::session::Session::new(&r.identity, peer, 4, udp, endpoint).await?;
    verify_session(&mut session, r.ipv4().map_err(|_| "IPv4")?).await
}
pub async fn verify_session(
    session: &mut vp_transport::session::Session,
    ip: std::net::Ipv4Addr,
) -> Result<(), Box<dyn std::error::Error>> {
    let mut dev = Packets {
        rx: VecDeque::new(),
        tx: VecDeque::new(),
    };
    let mut cfg = Config::new(HardwareAddress::Ip);
    cfg.random_seed = rand_core::RngCore::next_u64(&mut rand_core::OsRng);
    let mut iface = Interface::new(cfg, &mut dev, Instant::from_millis(0));
    iface.update_ip_addrs(|a| a.push(IpCidr::new(IpAddress::Ipv4(ip), 32)).unwrap());
    iface
        .routes_mut()
        .add_default_ipv4_route(ip)
        .map_err(|_| "route")?;
    let mut sockets = SocketSet::new(vec![]);
    let handle = sockets.add(tcp::Socket::new(
        tcp::SocketBuffer::new(vec![0; 65536]),
        tcp::SocketBuffer::new(vec![0; 65536]),
    ));
    let source_port=20000+(rand_core::RngCore::next_u32(&mut rand_core::OsRng)%40000) as u16;
    #[cfg(target_os="android")]crate::native::log(&format!("Внутренний TCP/TLS контроль: source port={source_port}"));
    sockets
        .get_mut::<tcp::Socket>(handle)
        .connect(iface.context(), (Ipv4Address::new(1, 1, 1, 1), 443),source_port)
        .map_err(|_| "connect")?;
    let roots = rustls::RootCertStore::from_iter(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
    let tls_cfg = rustls::ClientConfig::builder_with_provider(std::sync::Arc::new(
        rustls::crypto::ring::default_provider(),
    ))
    .with_safe_default_protocol_versions()?
    .with_root_certificates(roots)
    .with_no_client_auth();
    let mut tls =
        rustls::ClientConnection::new(std::sync::Arc::new(tls_cfg), "one.one.one.one".try_into()?)?;
    let mut tls_out = VecDeque::new();
    let mut requested = false;
    let mut response = Vec::new();
    let begin = Clock::now();

    while begin.elapsed() < Duration::from_secs(8) {
        while let Some(p) = session.try_recv_ip()? {
            dev.rx.push_back(p);
        }
        iface.poll(
            Instant::from_millis(begin.elapsed().as_millis() as i64),
            &mut dev,
            &mut sockets,
        );
        while let Some(p) = dev.tx.pop_front() {
            session.send_ip(&p)?;
        }
        let tcp = sockets.get_mut::<tcp::Socket>(handle);
        while tcp.can_recv() {
            let data = tcp
                .recv(|b| (b.len(), b.to_vec()))
                .map_err(|_| "TCP recv")?;
            tls.read_tls(&mut &data[..])?;
            tls.process_new_packets()?;
        }
        if !tls.is_handshaking() && !requested {
            tls.writer().write_all(b"GET /cdn-cgi/trace HTTP/1.1\r\nHost: one.one.one.one\r\nConnection: close\r\n\r\n")?;
            requested = true;
        }
        while tls.wants_write() {
            let mut b = Vec::new();
            tls.write_tls(&mut b)?;
            tls_out.extend(b);
        }
        if tcp.can_send() && !tls_out.is_empty() {
            let contiguous = tls_out.make_contiguous();
            let n = tcp.send_slice(contiguous).map_err(|_| "TCP send")?;
            tls_out.drain(..n);
        }
        let mut plain = [0u8; 4096];
        loop {
            match tls.reader().read(&mut plain) {
                Ok(0) => break,
                Ok(n) => {
                    response.extend_from_slice(&plain[..n]);
                    if response.len() > 65536 {
                        return Err("response bound".into());
                    }
                }
                Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => break,
                Err(e) => return Err(e.into()),
            }
        }
        if response.windows(7).any(|b| b == b"warp=on") && response.starts_with(b"HTTP/1.1 200") {
            println!(
                "HTTPS certificate validated; Cloudflare trace warp=on through Rust WireGuard"
            );
            return Ok(());
        }
        tokio::time::sleep(Duration::from_millis(2)).await;
    }
    Err("HTTPS over WireGuard timed out (8s); not confirmed".into())
}
#[cfg(target_os = "android")]
pub async fn verify_masque(
    session: &mut vp_masque::Session,
    ip: std::net::Ipv4Addr,
) -> Result<(), Box<dyn std::error::Error>> {
    let mut dev = Packets {
        rx: VecDeque::new(),
        tx: VecDeque::new(),
    };
    let mut cfg = Config::new(HardwareAddress::Ip);
    cfg.random_seed = rand_core::RngCore::next_u64(&mut rand_core::OsRng);
    let mut iface = Interface::new(cfg, &mut dev, Instant::from_millis(0));
    iface.update_ip_addrs(|a| a.push(IpCidr::new(IpAddress::Ipv4(ip), 32)).unwrap());
    iface
        .routes_mut()
        .add_default_ipv4_route(ip)
        .map_err(|_| "route")?;
    let mut sockets = SocketSet::new(vec![]);
    let handle = sockets.add(tcp::Socket::new(
        tcp::SocketBuffer::new(vec![0; 65536]),
        tcp::SocketBuffer::new(vec![0; 65536]),
    ));
    let source_port=20000+(rand_core::RngCore::next_u32(&mut rand_core::OsRng)%40000) as u16;
    #[cfg(target_os="android")]crate::native::log(&format!("Внутренний TCP/TLS контроль: source port={source_port}"));
    sockets
        .get_mut::<tcp::Socket>(handle)
        .connect(iface.context(), (Ipv4Address::new(1, 1, 1, 1), 443),source_port)
        .map_err(|_| "connect")?;
    let roots = rustls::RootCertStore::from_iter(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
    let tls_cfg = rustls::ClientConfig::builder_with_provider(std::sync::Arc::new(
        rustls::crypto::ring::default_provider(),
    ))
    .with_safe_default_protocol_versions()?
    .with_root_certificates(roots)
    .with_no_client_auth();
    let mut tls =
        rustls::ClientConnection::new(std::sync::Arc::new(tls_cfg), "one.one.one.one".try_into()?)?;
    let mut tls_out = VecDeque::new();
    let mut requested = false;
    let mut response = Vec::new();
    let begin = Clock::now();

    while begin.elapsed() < Duration::from_secs(8) {
        match tokio::time::timeout(Duration::from_millis(2), session.read()).await {
            Ok(Some(p))=>dev.rx.push_back(p.to_vec()),
            Ok(None)=>return Err("MASQUE CONNECT-IP поток закрылся во время контрольного запроса".into()),
            Err(_)=>{}
        }
        iface.poll(
            Instant::from_millis(begin.elapsed().as_millis() as i64),
            &mut dev,
            &mut sockets,
        );
        while let Some(p) = dev.tx.pop_front() {
            session.write(&p).await.map_err(|_| "MASQUE IP send")?;
        }
        let tcp = sockets.get_mut::<tcp::Socket>(handle);
        while tcp.can_recv() {
            let data = tcp
                .recv(|b| (b.len(), b.to_vec()))
                .map_err(|_| "TCP recv")?;
            tls.read_tls(&mut &data[..])?;
            tls.process_new_packets()?;
        }
        if !tls.is_handshaking() && !requested {
            tls.writer().write_all(b"GET /cdn-cgi/trace HTTP/1.1\r\nHost: one.one.one.one\r\nConnection: close\r\n\r\n")?;
            requested = true;
        }
        while tls.wants_write() {
            let mut b = Vec::new();
            tls.write_tls(&mut b)?;
            tls_out.extend(b);
        }
        if tcp.can_send() && !tls_out.is_empty() {
            let contiguous = tls_out.make_contiguous();
            let n = tcp.send_slice(contiguous).map_err(|_| "TCP send")?;
            tls_out.drain(..n);
        }
        let mut plain = [0u8; 4096];
        loop {
            match tls.reader().read(&mut plain) {
                Ok(0) => break,
                Ok(n) => {
                    response.extend_from_slice(&plain[..n]);
                    if response.len() > 65536 {
                        return Err("response bound".into());
                    }
                }
                Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => break,
                Err(e) => return Err(e.into()),
            }
        }
        if response.windows(7).any(|b| b == b"warp=on") && response.starts_with(b"HTTP/1.1 200") {
            println!("HTTPS certificate validated; Cloudflare trace warp=on through Rust MASQUE");
            return Ok(());
        }
        tokio::time::sleep(Duration::from_millis(2)).await;
    }
    Err("HTTPS over MASQUE timed out (8s); not confirmed".into())
}
