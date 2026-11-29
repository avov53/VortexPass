//! One separate test device; encrypted identity before POST, never a silent retry.
mod support;
use base64::{engine::general_purpose::STANDARD, Engine};
use serde_json::{json, Value};
fn main() {
    std::thread::Builder::new()
        .stack_size(16 * 1024 * 1024)
        .spawn(|| {
            let rt = tokio::runtime::Builder::new_current_thread()
                .enable_all()
                .build()
                .unwrap();
            if let Err(e) = rt.block_on(run()) {
                eprintln!("{e}");
                std::process::exit(1)
            }
        })
        .unwrap()
        .join()
        .unwrap();
}
async fn run() -> Result<(), Box<dyn std::error::Error>> {
    let root = std::path::PathBuf::from(std::env::var("VP_RESEARCH_VAULT")?);
    std::fs::create_dir_all(&root)?;
    let read = |name: &str| -> Result<Value, Box<dyn std::error::Error>> {
        Ok(serde_json::from_slice(&support::crypt(
            &std::fs::read(root.join(name))?,
            true,
        )?)?)
    };
    let s = if root.join("masque.dpapi").exists() {
        read("masque.dpapi")?
    } else {
        let base = if root.join("base.dpapi").exists() {
            read("base.dpapi")?
        } else {
            let terms = std::env::var("VP_ACCEPTED_AT")?;
            let id = vp_transport::Identity::generate();
            support::save_new(
                &root.join("attempt.dpapi"),
                &serde_json::to_vec(
                    &json!({"private_key":STANDARD.encode(id.vault_bytes()),"accepted_at":terms}),
                )?,
            )?;
            println!("Separate test key encrypted before one registration POST");
            let r = vp_warp_registration::Registrar::new()?
                .register_identity(Some(&terms), tokio_util::sync::CancellationToken::new(), id)
                .await
                .map_err(|_| {
                    "Registration failed; encrypted attempt retained, no automatic repeat"
                })?;
            let base = r.vault_snapshot();
            support::save_new(&root.join("base.dpapi"), &serde_json::to_vec(&base)?)?;
            base
        };
        let key = if root.join("p256.dpapi").exists() {
            read("p256.dpapi")?
        } else {
            let k: Value = serde_json::from_str(&vp_masque::identity().map_err(|_| "P256")?)?;
            support::save_new(&root.join("p256.dpapi"), &serde_json::to_vec(&k)?)?;
            k
        };
        println!("MASQUE enrollment with preserved P256 identity");
        let s = vp_masque::enroll(&base, &key)
            .await
            .map_err(|_| "MASQUE enrollment failed; preserved base and P256 retained")?;
        let s: Value = serde_json::from_str(&s)?;
        support::save_new(&root.join("masque.dpapi"), &serde_json::to_vec(&s)?)?;
        s
    };
    println!("Encrypted MASQUE configuration loaded; connecting H2 with TLS signature and peer pin verification");
    let tcp = tokio::net::TcpStream::connect("162.159.198.2:443").await?;
    tcp.set_nodelay(true)?;
    let mut session = tokio::time::timeout(
        std::time::Duration::from_secs(20),
        vp_masque::connect(&s, tcp),
    )
    .await?
    .map_err(|e| format!("MASQUE TLS/CONNECT-IP: {e}"))?;
    let ip = s["response"]["config"]["interface"]["addresses"]["v4"]
        .as_str()
        .ok_or("IPv4")?
        .parse()?;
    support::https::verify_masque(&mut session, ip).await?;
    println!("CONFIRMED: real MASQUE HTTP/2 with certificate-validated HTTPS warp=on; no Windows route changes");
    Ok(())
}
