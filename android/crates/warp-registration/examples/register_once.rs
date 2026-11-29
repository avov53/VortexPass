//! One registration at most; encrypted identity saved before POST and response before probe.
mod support;
use base64::{engine::general_purpose::STANDARD, Engine};
use tokio_util::sync::CancellationToken;
use vp_transport::Identity;
use vp_warp_registration::{Registrar, Registration};
fn main() {
    std::thread::Builder::new()
        .stack_size(16 * 1024 * 1024)
        .spawn(|| {
            let runtime = tokio::runtime::Runtime::new().unwrap();
            if let Err(e) = runtime.block_on(run()) {
                eprintln!("{e}");
                std::process::exit(1);
            }
        })
        .unwrap()
        .join()
        .unwrap();
}
async fn run() -> Result<(), Box<dyn std::error::Error>> {
    let root = std::path::PathBuf::from(std::env::var("VP_RESEARCH_VAULT")?);
    std::fs::create_dir_all(&root)?;
    let saved = root.join("registration.dpapi");
    let registration = if saved.exists() {
        let json = support::crypt(&std::fs::read(&saved)?, true)?;
        Registration::from_vault(serde_json::from_slice(&json)?).map_err(|_| "Invalid vault")?
    } else {
        let mut args = std::env::args().skip(1);
        if args.next().as_deref() != Some("--accepted-cloudflare-terms") {
            return Err("Terms required".into());
        }
        let timestamp = args.next().ok_or("Timestamp required")?;
        let identity = Identity::generate();
        // create_new ensures an uncertain POST cannot silently register another identity.
        support::save_new(
            &root.join("attempt.dpapi"),
            &serde_json::to_vec(
                &serde_json::json!({"private_key":STANDARD.encode(identity.vault_bytes()), "accepted_at":timestamp}),
            )?,
        )?;
        println!("Identity encrypted with OS vault; readback verified before single POST");
        let r = Registrar::new()?
            .register_identity(Some(&timestamp), CancellationToken::new(), identity)
            .await
            .map_err(|e| format!("Single POST failed: {e:?}; attempt retained, no retry"))?;
        support::save_new(&saved, &serde_json::to_vec(&r.vault_snapshot())?)?;
        println!("Registration accepted and encrypted; readback verified");
        r
    };

    if std::env::args().any(|a| a == "--scan-saved") {
        let peer = registration.peer().map_err(|_| "Peer")?.0;
        let mut sockets = Vec::new();
        for _ in 0..4 {
            let socket = std::net::UdpSocket::bind("0.0.0.0:0")?;
            socket.set_nonblocking(true)?;
            sockets.push(socket);
        }
        let pool = std::sync::Arc::new(sockets);
        let identity = registration.identity.clone();
        let candidates = vp_endpoint_scanner::catalog::candidates(
            &registration.endpoints().map_err(|_| "Endpoints")?,
            None,
        );
        println!(
            "Saved identity; {} catalog endpoints; <=4 parallel; 30s handshake budget",
            candidates.len()
        );
        let ranked = vp_endpoint_scanner::search::scan(
            candidates,
            move |slot, endpoint, cancel| {
                let socket = pool[slot].try_clone();
                let identity = identity.clone();
                async move {
                    let udp = tokio::net::UdpSocket::from_std(
                        socket.map_err(|_| vp_endpoint_scanner::ProbeError::Io)?,
                    )
                    .map_err(|_| vp_endpoint_scanner::ProbeError::Io)?;
                    vp_endpoint_scanner::probe(udp, endpoint, &identity, peer, cancel)
                        .await
                        .map(|m| m.rtt)
                }
            },
            CancellationToken::new(),
            std::time::Duration::from_secs(30),
            |s| println!("{}: {:?}", s.endpoint, s.rtt),
        )
        .await
        .map_err(|_| "Scan cancelled")?;
        for best in ranked.into_iter().take(3) {
            println!(
                "Finalist {}: {}/{}; median={}ms; jitter={}ms",
                best.endpoint,
                best.successes,
                best.attempts,
                best.median.as_millis(),
                best.jitter.as_millis()
            );
            let variant = registration
                .at_endpoint(best.endpoint)
                .map_err(|_| "Endpoint")?;
            let socket = tokio::net::UdpSocket::bind("0.0.0.0:0").await?;
            if support::https::verify(&variant, socket).await.is_ok() {
                println!("SCANNER PASS: measured endpoint plus TLS/HTTPS warp=on");
                return Ok(());
            }
        }
        return Err(
            "No measured finalist passed HTTPS warp=on; no fabricated recommendation".into(),
        );
    }
    let (peer, endpoint) = registration
        .peer()
        .map_err(|_| "Peer schema invalid; encrypted response retained")?;
    let socket = tokio::net::UdpSocket::bind("0.0.0.0:0").await?;
    match vp_endpoint_scanner::probe(
        socket,
        endpoint,
        &registration.identity,
        peer,
        CancellationToken::new(),
    )
    .await
    {
        Ok(m) => println!(
            "Authenticated handshake: {} ms; HTTPS not yet confirmed",
            m.rtt.as_millis()
        ),
        Err(e) => println!("Handshake: {e:?}; saved registration retained; no new POST"),
    }
    let verified_socket = tokio::net::UdpSocket::bind("0.0.0.0:0").await?;
    support::https::verify(&registration, verified_socket).await?;
    Ok(())
}
