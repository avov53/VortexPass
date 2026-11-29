//! API registration preflight: no POST until a real TLS/HTTP path is verified.
use crate::RegistrationError as E;
use std::{
    net::{IpAddr, SocketAddr},
    sync::Arc,
    time::{Duration, Instant},
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpStream, UdpSocket},
};
use vp_https_path::{Context, Mode};
fn err(stage: &'static str, reason: &'static str) -> E {
    E::Path { stage, reason }
}
fn client(proxy: Option<SocketAddr>) -> Result<reqwest::Client, E> {
    let mut b = reqwest::Client::builder()
        .https_only(true)
        .no_proxy()
        .http1_only()
        .redirect(reqwest::redirect::Policy::none())
        .connect_timeout(Duration::from_secs(6))
        .timeout(Duration::from_secs(18));
    if let Some(p) = proxy {
        b = b.proxy(
            reqwest::Proxy::all(format!("http://{p}"))
                .map_err(|_| err("proxy", "configuration"))?,
        );
    }
    b.build().map_err(|_| err("TLS", "initialization"))
}
pub async fn prepare() -> Result<reqwest::Client, E> {
    let c = vp_https_path::context();
    vp_https_path::bounded(&c, prepare_inner(c.clone()))
        .await
        .map_err(|r| err("prepare", r))?
}
async fn prepare_inner(ctx: Arc<Context>) -> Result<reqwest::Client, E> {
    let started = Instant::now();
    let mut ips = Vec::new();
    match tokio::time::timeout(
        Duration::from_secs(2),
        tokio::net::lookup_host(("api.cloudflareclient.com", 443)),
    )
    .await
    {
        Ok(Ok(addrs)) => {
            for a in addrs {
                if !ips.contains(&a.ip()) {
                    ips.push(a.ip())
                }
            }
            ctx.emit(
                "system DNS",
                if ips.is_empty() { "NODATA" } else { "ok" },
                started,
            )
        }
        Ok(Err(_)) => ctx.emit("system DNS", "resolver error", started),
        Err(_) => ctx.emit("system DNS", "timeout", started),
    };
    // Public direct DNS answers are validated; no HTTPS resolver dependency.
    for server in ["8.8.8.8:53", "8.8.4.4:53"] {
        let start = Instant::now();
        match tokio::time::timeout(Duration::from_secs(3), resolve(server)).await {
            Ok(Ok(found)) => {
                for ip in found {
                    if !ips.contains(&IpAddr::V4(ip)) {
                        ips.push(IpAddr::V4(ip))
                    }
                }
                ctx.emit("Google UDP/TCP DNS", "ok", start);
                break;
            }
            Ok(Err(reason)) => ctx.emit("Google UDP/TCP DNS", reason, start),
            Err(_) => ctx.emit("Google UDP/TCP DNS", "timeout", start),
        }
    }
    if ips.is_empty() {
        return Err(err("DNS", "no validated API address"));
    }
    ips.truncate(4);
    let mut order = std::collections::VecDeque::from(ctx.order(ctx.api_cached));
    let mut tried = Vec::new();
    if let Some(cached) = ctx.api_cached {
        ctx.emit("API cache", vp_https_path::name(cached), Instant::now());
    }
    let mut last = err("TLS/HTTP API", "no confirmed path");
    while let Some(mode) = order.pop_front() {
        if tried.len() >= 3 {
            break;
        }
        if tried.contains(&mode) {
            continue;
        }
        tried.push(mode);
        if ctx.cancel.is_cancelled() {
            return Err(E::Cancelled);
        }
        let start = Instant::now();
        ctx.emit("API candidate", vp_https_path::name(mode), start);
        let listener = TcpListener::bind("127.0.0.1:0")
            .await
            .map_err(|_| err("proxy", "bind"))?;
        let addr = listener.local_addr().map_err(|_| err("proxy", "address"))?;
        let (client, task) = (
            client(Some(addr))?,
            tokio::spawn(accept(listener, ips.clone(), mode, ctx.clone())),
        );
        match client
            .get("https://api.cloudflareclient.com/")
            .timeout(Duration::from_secs(8))
            .send()
            .await
        {
            Ok(res) => {
                ctx.emit(
                    "TLS/HTTP API",
                    if res.status().is_server_error() {
                        "HTTP server error"
                    } else {
                        "verified"
                    },
                    start,
                );
                if res.status().is_server_error() {
                    task.abort();
                    return Err(err("HTTP API", "server error"));
                }
                *ctx.api_result.lock().unwrap() = Some(mode);
                return Ok(client);
            }
            Err(e) => {
                let reason = if e.is_timeout() {
                    "timeout"
                } else if e.is_connect() {
                    "TLS/connect failure"
                } else {
                    "TLS/HTTP transport failure"
                };
                ctx.emit("TLS/HTTP API", reason, start);
                last = err("TLS/HTTP API", reason);
                task.abort();
            }
        }
        if order.is_empty() && tried.len() < 3 {
            order.extend(ctx.order(None).into_iter().filter(|m| !tried.contains(m)));
        }
    }
    Err(last)
}
async fn resolve(server: &str) -> Result<Vec<std::net::Ipv4Addr>, &'static str> {
    let id = (std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .subsec_nanos()
        & 65535) as u16;
    let query = crate::dns::query(id);
    let udp = UdpSocket::bind("0.0.0.0:0").await.map_err(|_| "UDP bind")?;
    udp.connect(server).await.map_err(|_| "UDP connect")?;
    udp.send(&query).await.map_err(|_| "UDP send")?;
    let mut b = [0; 4096];
    let first = tokio::time::timeout(Duration::from_millis(1200), udp.recv(&mut b)).await;
    let parsed = match first {
        Ok(Ok(n)) => crate::dns::parse(&b[..n], id),
        _ => Err("UDP timeout"),
    };
    if let Ok(ips) = parsed {
        return Ok(ips);
    }
    let mut tcp = TcpStream::connect(server)
        .await
        .map_err(|_| "TCP DNS connect")?;
    tcp.write_all(&(query.len() as u16).to_be_bytes())
        .await
        .map_err(|_| "TCP DNS write")?;
    tcp.write_all(&query).await.map_err(|_| "TCP DNS write")?;
    let size = tcp.read_u16().await.map_err(|_| "TCP DNS length")? as usize;
    if !(12..=4096).contains(&size) {
        return Err("TCP DNS bounds");
    }
    let mut packet = vec![0; size];
    tcp.read_exact(&mut packet)
        .await
        .map_err(|_| "TCP DNS read")?;
    crate::dns::parse(&packet, id)
}
async fn accept(listener: TcpListener, ips: Vec<IpAddr>, mode: Mode, ctx: Arc<Context>) {
    let mut workers = tokio::task::JoinSet::new();
    for _ in 0..6 {
        let accepted =
            tokio::select! {biased;_=ctx.cancel.cancelled()=>break,r=listener.accept()=>r};
        let Ok((stream, _)) = accepted else { break };
        let (ips, ctx) = (ips.clone(), ctx.clone());
        workers.spawn(async move {
            let _ = vp_https_path::bounded(&ctx, relay(stream, ips, mode, ctx.clone())).await;
        });
    }
    while workers.join_next().await.is_some() {}
}
async fn relay(
    mut local: TcpStream,
    ips: Vec<IpAddr>,
    mode: Mode,
    ctx: Arc<Context>,
) -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    let mut header = vec![];
    let mut b = [0];
    while !header.ends_with(b"\r\n\r\n") {
        if header.len() >= 4096 {
            return Err("proxy header bound".into());
        }
        local.read_exact(&mut b).await?;
        header.push(b[0]);
    }
    if header.split(|b| *b == b'\n').next()
        != Some(b"CONNECT api.cloudflareclient.com:443 HTTP/1.1\r".as_slice())
    {
        return Err("proxy destination denied".into());
    }
    let mut remote = None;
    for ip in ips {
        if let Ok(s) = vp_https_path::tcp(SocketAddr::new(ip, 443), &ctx).await {
            remote = Some(s);
            break;
        }
    }
    let socket = remote.ok_or("API TCP unavailable")?;
    local
        .write_all(b"HTTP/1.1 200 Connection Established\r\n\r\n")
        .await?;
    let mut remote = vp_https_path::wrap(socket, mode, ctx.cancel.clone());
    tokio::io::copy_bidirectional(&mut local, &mut remote).await?;
    Ok(())
}
