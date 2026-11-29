mod bootstrap;
mod dns;
use base64::{engine::general_purpose::STANDARD, Engine};
use std::net::{IpAddr, Ipv4Addr, SocketAddr};
use tokio_util::sync::CancellationToken;
use vp_transport::Identity;
pub const RESEARCH_API: &str = "https://api.cloudflareclient.com/v0a5641/reg";
#[derive(Debug, PartialEq)]
pub enum RegistrationError {
    TermsRequired,
    Cancelled,
    Transport,
    Timeout,
    ConnectOrTls,
    Http(u16),
    InvalidResponse,
    Bootstrap,
    Path {
        stage: &'static str,
        reason: &'static str,
    },
}
pub async fn api_client() -> Result<reqwest::Client, RegistrationError> {
    bootstrap::prepare().await
}
pub struct Registration {
    pub identity: Identity,
    response: serde_json::Value,
}
impl Registration {
    pub fn vault_snapshot(&self) -> serde_json::Value {
        serde_json::json!({"private_key":STANDARD.encode(self.identity.vault_bytes()),"response":self.response})
    }
    pub fn from_vault(v: serde_json::Value) -> Result<Self, RegistrationError> {
        let bytes: [u8; 32] = STANDARD
            .decode(
                v["private_key"]
                    .as_str()
                    .ok_or(RegistrationError::InvalidResponse)?,
            )
            .map_err(|_| RegistrationError::InvalidResponse)?
            .try_into()
            .map_err(|_| RegistrationError::InvalidResponse)?;
        Ok(Self {
            identity: Identity::from_vault(bytes),
            response: v["response"].clone(),
        })
    }
    pub fn ipv6(&self)->Option<std::net::Ipv6Addr>{self.response["config"]["interface"]["addresses"]["v6"].as_str().and_then(|v|v.parse().ok())}
    pub fn ipv4(&self) -> Result<Ipv4Addr, RegistrationError> {
        self.response["config"]["interface"]["addresses"]["v4"]
            .as_str()
            .ok_or(RegistrationError::InvalidResponse)?
            .parse()
            .map_err(|_| RegistrationError::InvalidResponse)
    }
    pub fn has_wireguard_config(&self) -> bool {
        self.response["config"].is_object()
    }
    pub fn peer(&self) -> Result<([u8; 32], SocketAddr), RegistrationError> {
        parse_peer(&self.response)
    }
    pub fn at_endpoint(&self, e: SocketAddr) -> Result<Self, RegistrationError> {
        if e.port() == 0 || e.ip().is_unspecified() || e.ip().is_loopback() {
            return Err(RegistrationError::InvalidResponse);
        }
        let mut response = self.response.clone();
        response["config"]["peers"][0]["endpoint"]["v4"] = serde_json::json!(e.to_string());
        Ok(Self {
            identity: self.identity.clone(),
            response,
        })
    }
    pub fn endpoints(&self) -> Result<Vec<SocketAddr>, RegistrationError> {
        let e = self.peer()?.1;
        let mut out = vec![e];
        if let Some(ports) = self.response["config"]["peers"][0]["endpoint"]["ports"].as_array() {
            for p in ports.iter().take(32) {
                if let Some(p) = p
                    .as_u64()
                    .and_then(|v| u16::try_from(v).ok())
                    .filter(|v| *v > 0)
                {
                    let v = SocketAddr::new(e.ip(), p);
                    if !out.contains(&v) {
                        out.push(v)
                    }
                }
                if out.len() == 32 {
                    break;
                }
            }
        }
        Ok(out)
    }
    pub fn endpoint_variant(&self, i: usize) -> Result<Self, RegistrationError> {
        self.at_endpoint(
            *self
                .endpoints()?
                .get(i)
                .ok_or(RegistrationError::InvalidResponse)?,
        )
    }
}
fn parse_peer(v: &serde_json::Value) -> Result<([u8; 32], SocketAddr), RegistrationError> {
    let p = &v["config"]["peers"][0];
    let key: [u8; 32] = STANDARD
        .decode(
            p["public_key"]
                .as_str()
                .ok_or(RegistrationError::InvalidResponse)?,
        )
        .map_err(|_| RegistrationError::InvalidResponse)?
        .try_into()
        .map_err(|_| RegistrationError::InvalidResponse)?;
    if key == [0; 32] {
        return Err(RegistrationError::InvalidResponse);
    }
    let raw = p["endpoint"]["v4"]
        .as_str()
        .ok_or(RegistrationError::InvalidResponse)?;
    let mut e: SocketAddr = raw
        .parse()
        .or_else(|_| raw.parse::<IpAddr>().map(|ip| SocketAddr::new(ip, 0)))
        .map_err(|_| RegistrationError::InvalidResponse)?;
    if e.port() == 0 {
        e.set_port(
            u16::try_from(p["endpoint"]["ports"][0].as_u64().unwrap_or(2408))
                .map_err(|_| RegistrationError::InvalidResponse)?,
        )
    }
    if e.port() == 0 || e.ip().is_unspecified() || e.ip().is_loopback() {
        return Err(RegistrationError::InvalidResponse);
    }
    Ok((key, e))
}
pub struct Registrar;
impl Registrar {
    pub fn new() -> Result<Self, reqwest::Error> {
        Ok(Self)
    }
    pub async fn register(
        &self,
        accepted: Option<&str>,
        cancel: CancellationToken,
    ) -> Result<Registration, RegistrationError> {
        self.register_identity(accepted, cancel, Identity::generate())
            .await
    }
    pub async fn register_identity(
        &self,
        accepted: Option<&str>,
        cancel: CancellationToken,
        identity: Identity,
    ) -> Result<Registration, RegistrationError> {
        let timestamp = accepted
            .filter(|s| !s.is_empty())
            .ok_or(RegistrationError::TermsRequired)?;
        let payload = serde_json::json!({"key":STANDARD.encode(identity.public_key()),"install_id":"","fcm_token":"","tos":timestamp,"type":"Android","model":"VortexPass Android","locale":"en_US","serial_number":"","os_version":"10.0.0","key_type":"curve25519","tunnel_type":"wireguard"});
        let work = async {
            let client = api_client().await?;
            let ctx = vp_https_path::context();
            if ctx.cancel.is_cancelled() {
                return Err(RegistrationError::Cancelled);
            }
            if !(ctx.before_post)() {
                return Err(RegistrationError::Path {
                    stage: "POST",
                    reason: "attempt state could not be saved",
                });
            }
            ctx.emit("POST", "sending", std::time::Instant::now());
            let mut res = client
                .post(RESEARCH_API)
                .json(&payload)
                .send()
                .await
                .map_err(classify)?;
            if !res.status().is_success() {
                return Err(RegistrationError::Http(res.status().as_u16()));
            }
            let mut bytes = Vec::new();
            while let Some(chunk) = res.chunk().await.map_err(classify)? {
                if bytes.len() + chunk.len() > 65536 {
                    return Err(RegistrationError::InvalidResponse);
                }
                bytes.extend_from_slice(&chunk)
            }
            let response: serde_json::Value =
                serde_json::from_slice(&bytes).map_err(|_| RegistrationError::InvalidResponse)?;
            if !response["config"].is_object() {
                return Err(RegistrationError::InvalidResponse);
            }
            Ok(Registration { identity, response })
        };
        let context = vp_https_path::context();
        tokio::select! {biased;_ = cancel.cancelled()=>Err(RegistrationError::Cancelled),r=vp_https_path::bounded(&context,work)=>r.map_err(|reason|RegistrationError::Path{stage:"registration",reason})?}
    }
}
fn classify(e: reqwest::Error) -> RegistrationError {
    if e.is_timeout() {
        RegistrationError::Timeout
    } else if e.is_connect() {
        RegistrationError::ConnectOrTls
    } else {
        RegistrationError::Transport
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn fixture() -> Registration {
        Registration {
            identity: Identity::generate(),
            response: serde_json::json!({"config":{"peers":[{"public_key":STANDARD.encode([7;32]),"endpoint":{"v4":"162.159.192.1:0","ports":[2408,2408,0,70000,500]}}]}}),
        }
    }
    #[test]
    fn api_zero_port_and_identity_roundtrip() {
        let r = fixture();
        assert_eq!(r.peer().unwrap().1.port(), 2408);
        let saved = Registration::from_vault(r.vault_snapshot()).unwrap();
        assert_eq!(saved.identity.public_key(), r.identity.public_key())
    }
    #[test]
    fn endpoint_bounds() {
        let r = fixture();
        assert_eq!(r.endpoints().unwrap().len(), 2);
        assert_eq!(r.endpoint_variant(1).unwrap().peer().unwrap().1.port(), 500);
        assert!(r.endpoint_variant(2).is_err())
    }
    #[test]
    fn invalid_peer() {
        assert!(parse_peer(&serde_json::json!({"config":{}})).is_err())
    }
    #[tokio::test]
    async fn consent_before_io() {
        assert!(matches!(
            Registrar.register(None, CancellationToken::new()).await,
            Err(RegistrationError::TermsRequired)
        ))
    }
}

