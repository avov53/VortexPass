pub mod fragment;
use base64::{engine::general_purpose::STANDARD, Engine};
use rustls::{
    client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier},
    pki_types::{CertificateDer, ServerName, UnixTime},
    DigitallySignedStruct, SignatureScheme,
};
use serde_json::{json, Value};
use std::sync::Arc;
pub mod capsule;
pub type Error = Box<dyn std::error::Error + Send + Sync>;
pub fn identity() -> Result<String, Error> {
    let k = rcgen::KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256)?;
    Ok(json!({"private_key":STANDARD.encode(k.serialize_der()),"public_key":STANDARD.encode(pem::parse(k.public_key_pem())?.contents())}).to_string())
}
#[derive(Debug)]
struct Pinned {
    key: Vec<u8>,
}
impl ServerCertVerifier for Pinned {
    fn verify_server_cert(
        &self,
        cert: &CertificateDer<'_>,
        _: &[CertificateDer<'_>],
        _: &ServerName<'_>,
        _: &[u8],
        _: UnixTime,
    ) -> Result<ServerCertVerified, rustls::Error> {
        let (_, c) = x509_parser::parse_x509_certificate(cert.as_ref())
            .map_err(|_| rustls::Error::General("Invalid MASQUE certificate".into()))?;
        if c.public_key().raw != self.key || !c.validity().is_valid() {
            return Err(rustls::Error::General(
                "MASQUE peer pin/validity mismatch".into(),
            ));
        }
        Ok(ServerCertVerified::assertion())
    }
    fn verify_tls12_signature(
        &self,
        m: &[u8],
        c: &CertificateDer<'_>,
        s: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        rustls::crypto::verify_tls12_signature(
            m,
            c,
            s,
            &rustls::crypto::ring::default_provider().signature_verification_algorithms,
        )
    }
    fn verify_tls13_signature(
        &self,
        m: &[u8],
        c: &CertificateDer<'_>,
        s: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        rustls::crypto::verify_tls13_signature(
            m,
            c,
            s,
            &rustls::crypto::ring::default_provider().signature_verification_algorithms,
        )
    }
    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        rustls::crypto::ring::default_provider()
            .signature_verification_algorithms
            .supported_schemes()
    }
}
pub fn tls(snapshot: &Value) -> Result<Arc<rustls::ClientConfig>, Error> {
    let private = STANDARD.decode(
        snapshot["private_key"]
            .as_str()
            .ok_or("MASQUE private key missing")?,
    )?;
    let key = rcgen::KeyPair::from_pkcs8_der_and_sign_algo(
        &private.clone().into(),
        &rcgen::PKCS_ECDSA_P256_SHA256,
    )?;
    let mut params = rcgen::CertificateParams::new(Vec::<String>::new())?;
    params.not_before = rcgen::date_time_ymd(2020, 1, 1);
    params.not_after = rcgen::date_time_ymd(2035, 1, 1);
    let cert = params.self_signed(&key)?;
    let peer = snapshot["response"]["config"]["peers"][0]["public_key"]
        .as_str()
        .ok_or("MASQUE peer key missing")?;
    let pem = pem::parse(peer)?;
    if pem.tag() != "PUBLIC KEY" {
        return Err("Invalid peer public key format".into());
    }
    let mut cfg = rustls::ClientConfig::builder_with_provider(Arc::new(
        rustls::crypto::ring::default_provider(),
    ))
    .with_safe_default_protocol_versions()?
    .dangerous()
    .with_custom_certificate_verifier(Arc::new(Pinned {
        key: pem.contents().to_vec(),
    }))
    .with_client_auth_cert(
        vec![cert.der().clone()],
        rustls::pki_types::PrivateKeyDer::Pkcs8(private.into()),
    )?;
    cfg.alpn_protocols = vec![b"h2".to_vec()];
    Ok(Arc::new(cfg))
}
pub async fn enroll(base: &Value, key: &Value) -> Result<String, Error> {
    let response = &base["response"];
    let id = response["id"].as_str().ok_or("Device id missing")?;
    if !id.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-') {
        return Err("Invalid device id".into());
    }
    let token = response["token"].as_str().ok_or("Device token missing")?;
    let client = vp_warp_registration::api_client()
        .await
        .map_err(|_| "API connection unavailable")?;
    let mut res=client.patch(format!("https://api.cloudflareclient.com/v0a5641/reg/{id}")).bearer_auth(token).json(&json!({"key":key["public_key"],"key_type":"secp256r1","tunnel_type":"masque","name":"VortexPass Android MASQUE"})).send().await?;
    if !res.status().is_success() {
        return Err(format!("MASQUE enrollment HTTP {}", res.status().as_u16()).into());
    }
    let mut bytes = Vec::new();
    while let Some(chunk) = res.chunk().await? {
        if bytes.len() + chunk.len() > 65536 {
            return Err("API response bound".into());
        }
        bytes.extend_from_slice(&chunk)
    }
    let mut response: Value = serde_json::from_slice(&bytes)?;
    response["token"] = Value::String(token.into());
    let snapshot = json!({"private_key":key["private_key"],"response":response});
    let _ = tls(&snapshot)?;
    Ok(snapshot.to_string())
}
pub struct Session {
    tx: tokio::sync::mpsc::Sender<bytes::Bytes>,
    rx: tokio::sync::mpsc::Receiver<bytes::Bytes>,
    cancel: tokio_util::sync::CancellationToken,
}
impl Drop for Session {
    fn drop(&mut self) {
        self.cancel.cancel();
    }
}
impl Session {
    pub async fn read(&mut self) -> Option<bytes::Bytes> {
        self.rx.recv().await
    }
    pub async fn write(&self, ip: &[u8]) -> Result<(), Error> {
        self.tx
            .send(capsule::encode(ip)?)
            .await
            .map_err(|_| "MASQUE stream closed".into())
    }
}
pub async fn connect<S>(snapshot: &Value, stream: S) -> Result<Session, Error>
where
    S: tokio::io::AsyncRead + tokio::io::AsyncWrite + Unpin + Send + 'static,
{
    let tls = tokio_rustls::TlsConnector::from(tls(snapshot)?)
        .connect("consumer-masque.cloudflareclient.com".try_into()?, stream)
        .await?;
    let (client, connection) = h2::client::handshake(tls).await?;
    let cancel = tokio_util::sync::CancellationToken::new();
    let guard = cancel.clone().drop_guard();
    let token = cancel.clone();
    tokio::spawn(async move {
        tokio::select! {_ = token.cancelled()=>{},_ = connection=>{}}
        token.cancel();
    });
    let mut client = client.ready().await?;
    let req = http::Request::builder()
        .method("CONNECT")
        .uri("https://cloudflareaccess.com")
        .header("cf-connect-proto", "cf-connect-ip")
        .header("capsule-protocol", "?1")
        .header("pq-enabled", "false")
        .header("user-agent", "")
        .body(())?;
    let (response, mut send) = client.send_request(req, false)?;
    let response = response.await?;
    if response.status().as_u16() != 200 {
        cancel.cancel();
        return Err(format!("MASQUE CONNECT HTTP {}", response.status().as_u16()).into());
    }
    let (mut body, (tx, mut outgoing), (incoming, rx)) = (
        response.into_body(),
        tokio::sync::mpsc::channel::<bytes::Bytes>(64),
        tokio::sync::mpsc::channel::<bytes::Bytes>(64),
    );
    let token = cancel.clone();
    tokio::spawn(async move {
        let work = async {
            let mut parser = capsule::Decoder::default();
            while let Some(data) = body.data().await {
                let data = data?;
                body.flow_control().release_capacity(data.len())?;
                parser.push(&data)?;
                while let Some(ip) = parser.next_packet()? {
                    if incoming.send(ip).await.is_err() {
                        return Ok::<(), Error>(());
                    }
                }
            }
            Ok::<(), Error>(())
        };
        tokio::select! {_ = token.cancelled()=>{},_ = work=>{}}
        token.cancel();
    });
    let token = cancel.clone();
    tokio::spawn(async move {
        let work = async {
            while let Some(data) = outgoing.recv().await {
                send.reserve_capacity(data.len());
                while send.capacity() < data.len() {
                    match std::future::poll_fn(|cx| send.poll_capacity(cx)).await {
                        Some(Ok(_)) => {}
                        _ => return Err::<(), Error>("MASQUE flow closed".into()),
                    }
                }
                send.send_data(data, false)?;
            }
            Ok::<(), Error>(())
        };
        tokio::select! {_ = token.cancelled()=>{},_ = work=>{}}
        token.cancel();
    });
    let _ = guard.disarm();
    Ok(Session { tx, rx, cancel })
}
#[cfg(test)]
mod tests {
    use super::*;
    fn fixture() -> (Value, Arc<rustls::ServerConfig>) {
        let k = rcgen::KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
        let p = rcgen::CertificateParams::new(vec!["consumer-masque.cloudflareclient.com".into()])
            .unwrap();
        let c = p.self_signed(&k).unwrap();
        let snapshot = json!({"private_key":STANDARD.encode(k.serialize_der()),"response":{"config":{"peers":[{"public_key":k.public_key_pem()}]}}});
        let mut server = rustls::ServerConfig::builder_with_provider(Arc::new(
            rustls::crypto::ring::default_provider(),
        ))
        .with_safe_default_protocol_versions()
        .unwrap()
        .with_no_client_auth()
        .with_single_cert(
            vec![c.der().clone()],
            rustls::pki_types::PrivateKeyDer::Pkcs8(k.serialize_der().into()),
        )
        .unwrap();
        server.alpn_protocols = vec![b"h2".to_vec()];
        (snapshot, Arc::new(server))
    }
    #[tokio::test]
    async fn real_tls_connect_ip_capsule_roundtrip() {
        let (s, server) = fixture();
        let (a, b) = tokio::io::duplex(65536);
        let worker = tokio::spawn(async move {
            let tls = tokio_rustls::TlsAcceptor::from(server)
                .accept(b)
                .await
                .unwrap();
            let mut h2 = h2::server::handshake(tls).await.unwrap();
            let (req, mut response) = h2.accept().await.unwrap().unwrap();
            assert_eq!(req.method(), "CONNECT");
            assert_eq!(req.headers()["cf-connect-proto"], "cf-connect-ip");
            let mut recv = req.into_body();
            let mut send = response
                .send_response(
                    http::Response::builder().status(200).body(()).unwrap(),
                    false,
                )
                .unwrap();
            tokio::spawn(async move {
                let data = recv.data().await.unwrap().unwrap();
                send.send_data(data, false).unwrap();
                tokio::time::sleep(std::time::Duration::from_millis(100)).await;
            });
            while h2.accept().await.is_some() {}
        });
        let result = tokio::time::timeout(std::time::Duration::from_secs(3), async {
            let mut session = connect(
                &s,
                vp_https_path::wrap(
                    a,
                    vp_https_path::Mode::RecordSplit,
                    tokio_util::sync::CancellationToken::new(),
                ),
            )
            .await
            .unwrap();
            let mut packet = vec![0; 20];
            packet[0] = 0x45;
            session.write(&packet).await.unwrap();
            assert_eq!(session.read().await.unwrap().as_ref(), packet);
            drop(session);
        })
        .await;
        worker.abort();
        assert!(result.is_ok());
    }
    #[tokio::test]
    async fn wrong_peer_pin_rejected() {
        let (mut s, server) = fixture();
        let (other, _) = fixture();
        s["response"]["config"]["peers"][0]["public_key"] =
            other["response"]["config"]["peers"][0]["public_key"].clone();
        let (a, b) = tokio::io::duplex(65536);
        let task = tokio::spawn(async move {
            tokio_rustls::TlsAcceptor::from(server)
                .accept(b)
                .await
                .is_err()
        });
        assert!(connect(&s, a).await.is_err());
        task.abort();
    }
    #[test]
    fn persisted_p256_identity() {
        let v: Value = serde_json::from_str(&identity().unwrap()).unwrap();
        let der = STANDARD.decode(v["private_key"].as_str().unwrap()).unwrap();
        let key = rcgen::KeyPair::from_pkcs8_der_and_sign_algo(
            &der.into(),
            &rcgen::PKCS_ECDSA_P256_SHA256,
        )
        .unwrap();
        assert_eq!(
            STANDARD.encode(pem::parse(key.public_key_pem()).unwrap().contents()),
            v["public_key"]
        );
    }
}
