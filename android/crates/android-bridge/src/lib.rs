//! Platform contracts only until the real Cloudflare data-plane gate passes.
//! No fake JNI exports, VPN connection or success states.
pub trait AndroidPlatform {
    type Error;
    fn protect_socket(&self, fd: i32) -> Result<(), Self::Error>;
    fn bind_physical_network(&self, fd: i32) -> Result<(), Self::Error>;
    fn installed_allowed_apps(&self) -> Result<Vec<String>, Self::Error>;
    fn encrypt_registration(&self, plaintext: &[u8]) -> Result<Vec<u8>, Self::Error>;
}

#[cfg(target_os = "android")]
mod https;
#[cfg(target_os = "android")]
mod native;
