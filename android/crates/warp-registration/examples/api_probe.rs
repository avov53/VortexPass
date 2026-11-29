#[tokio::main]
async fn main() {
    match vp_warp_registration::api_client().await {
        Ok(_) => println!("API TLS path verified; no registration POST performed"),
        Err(e) => println!("API path not confirmed: {e:?}"),
    }
}
