//! Bounded, byte-preserving ClientHello strategies shared by registration and MASQUE.
use serde::{Deserialize, Serialize};
use std::{
    sync::{Arc, Mutex, OnceLock},
    time::{Duration, Instant},
};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt},
    net::TcpStream,
};
use tokio_util::sync::CancellationToken;
#[derive(Clone, Copy, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "kebab-case")]
pub enum Mode {
    Direct,
    TcpSplit,
    RecordSplit,
}
pub const MODES: [Mode; 3] = [Mode::Direct, Mode::TcpSplit, Mode::RecordSplit];
pub fn parse(v: &str) -> Option<Mode> {
    serde_json::from_value(serde_json::Value::String(v.into())).ok()
}
pub fn name(v: Mode) -> &'static str {
    match v {
        Mode::Direct => "direct",
        Mode::TcpSplit => "tcp-split",
        Mode::RecordSplit => "record-split",
    }
}
#[derive(Clone, Serialize, Deserialize)]
pub struct Evidence {
    pub stage: String,
    pub result: String,
    pub elapsed_ms: u64,
}
pub struct Context {
    pub cancel: CancellationToken,
    pub deadline: Instant,
    pub api_cached: Option<Mode>,
    pub fallbacks: Vec<Mode>,
    pub masque_cached: Option<Mode>,
    pub run: u64,
    pub observer: fn(&str),
    pub before_post: fn() -> bool,
    pub evidence: Mutex<Vec<Evidence>>,
    pub api_result: Mutex<Option<Mode>>,
    pub masque_result: Mutex<Option<Mode>>,
}
impl Context {
    pub fn emit(&self, stage: &str, result: &str, started: Instant) {
        let e = Evidence {
            stage: stage.into(),
            result: result.into(),
            elapsed_ms: started.elapsed().as_millis() as u64,
        };
        (self.observer)(&format!(
            "Попытка {} · {} · {} · {} мс",
            self.run, e.stage, e.result, e.elapsed_ms
        ));
        if let Ok(mut rows) = self.evidence.lock() {
            rows.push(e);
            if rows.len() > 40 {
                rows.remove(0);
            }
        }
    }
    pub fn route_candidates(&self,rejected:&[Mode])->Vec<Mode>{let mut out=Vec::new();for mode in self.order(self.masque_cached).into_iter().chain(self.order(None)){if !rejected.contains(&mode)&&!out.contains(&mode){out.push(mode)}}out.truncate(3);out}
    pub fn order(&self, cached: Option<Mode>) -> Vec<Mode> {
        if let Some(cached) = cached {
            return vec![cached];
        }
        let mut out = self.fallbacks.clone();
        out.dedup();
        for v in MODES {
            if !out.contains(&v) {
                out.push(v)
            }
        }
        out.truncate(3);
        out
    }
}
fn noop(_: &str) {}
fn allow_post() -> bool {
    true
}
impl Default for Context {
    fn default() -> Self {
        Self {
            cancel: CancellationToken::new(),
            deadline: Instant::now() + Duration::from_secs(120),
            api_cached: None,
            fallbacks: Vec::new(),
            masque_cached: None,
            run: 0,
            observer: noop,
            before_post: allow_post,
            evidence: Mutex::new(vec![]),
            api_result: Mutex::new(None),
            masque_result: Mutex::new(None),
        }
    }
}
static CURRENT: OnceLock<Mutex<Arc<Context>>> = OnceLock::new();
pub fn context() -> Arc<Context> {
    CURRENT
        .get_or_init(|| Mutex::new(Arc::new(Context::default())))
        .lock()
        .unwrap()
        .clone()
}
pub fn configure(c: Context) {
    let mut old = CURRENT
        .get_or_init(|| Mutex::new(Arc::new(Context::default())))
        .lock()
        .unwrap();
    old.cancel.cancel();
    *old = Arc::new(c)
}
pub fn cancel() {
    context().cancel.cancel()
}
pub async fn bounded<T, F: std::future::Future<Output = T>>(
    ctx: &Context,
    work: F,
) -> Result<T, &'static str> {
    tokio::select! {biased;_=ctx.cancel.cancelled()=>Err("cancelled"),r=tokio::time::timeout_at(ctx.deadline.into(),work)=>r.map_err(|_|"budget 120s")}
}
/// Both sides are owned by this task. Cancellation closes the physical connection too.
pub fn wrap<S: AsyncRead + AsyncWrite + Unpin + Send + 'static>(
    mut remote: S,
    mode: Mode,
    cancel: CancellationToken,
) -> tokio::io::DuplexStream {
    let (client, mut local) = tokio::io::duplex(65536);
    tokio::spawn(async move {
        let work = async {
            if mode != Mode::Direct {
                let mut header = [0; 5];
                local.read_exact(&mut header).await?;
                let size = u16::from_be_bytes([header[3], header[4]]) as usize;
                if header[0] != 22 || size == 0 || size > 18432 {
                    return Err(std::io::Error::other("invalid ClientHello record"));
                }
                let mut hello = vec![0; size];
                local.read_exact(&mut hello).await?;
                if mode == Mode::TcpSplit {
                    let mut bytes = header.to_vec();
                    bytes.extend_from_slice(&hello);
                    for part in bytes.chunks(64) {
                        remote.write_all(part).await?;
                        remote.flush().await?;
                        tokio::time::sleep(Duration::from_millis(5)).await;
                    }
                } else {
                    for part in hello.chunks(64) {
                        header[3..5].copy_from_slice(&(part.len() as u16).to_be_bytes());
                        remote.write_all(&header).await?;
                        remote.write_all(part).await?;
                        remote.flush().await?;
                        tokio::time::sleep(Duration::from_millis(5)).await;
                    }
                }
            }
            tokio::io::copy_bidirectional(&mut local, &mut remote).await?;
            Ok::<(), std::io::Error>(())
        };
        tokio::select! {biased;_=cancel.cancelled()=>{},_=work=>{}}
    });
    client
}
pub async fn tcp(addr: std::net::SocketAddr, ctx: &Context) -> Result<TcpStream, &'static str> {
    let start = Instant::now();
    let result = tokio::time::timeout(Duration::from_secs(3), TcpStream::connect(addr)).await;
    match result {
        Ok(Ok(s)) => {
            s.set_nodelay(true).map_err(|_| "TCP option")?;
            ctx.emit("TCP", "ok", start);
            Ok(s)
        }
        Ok(Err(_)) => {
            ctx.emit("TCP", "transport", start);
            Err("TCP transport")
        }
        Err(_) => {
            ctx.emit("TCP", "timeout", start);
            Err("TCP timeout")
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn deterministic_catalog() {
        let c = Context::default();
        assert_eq!(c.order(None), MODES.to_vec());
        assert_eq!(c.order(Some(Mode::RecordSplit)), vec![Mode::RecordSplit]);
    }
    #[tokio::test]
    async fn cancelled_budget() {
        let c = Context::default();
        c.cancel.cancel();
        assert!(bounded(&c, async { 1 }).await.is_err());
    }
}

#[cfg(test)]mod route_retry_tests{use super::*;#[test]fn rejected_cached_route_does_not_end_search(){let mut c=Context::default();c.masque_cached=Some(Mode::Direct);assert_eq!(c.route_candidates(&[Mode::Direct]),vec![Mode::TcpSplit,Mode::RecordSplit]);}#[test]fn cache_first_bounded_unique_and_no_retry_of_all_failed_routes(){let mut c=Context::default();c.masque_cached=Some(Mode::RecordSplit);assert_eq!(c.route_candidates(&[]),vec![Mode::RecordSplit,Mode::Direct,Mode::TcpSplit]);assert!(c.route_candidates(&MODES).is_empty());}}
