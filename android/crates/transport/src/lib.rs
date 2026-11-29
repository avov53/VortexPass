use boringtun::{
    noise::Tunn,
    x25519::{PublicKey, StaticSecret},
};
use rand_core::OsRng;

/// Android Java DatagramSocket may be dual-stack IPv6 even for an IPv4 peer.
pub fn wire_address(
    local: std::net::SocketAddr,
    peer: std::net::SocketAddr,
) -> std::net::SocketAddr {
    match (local, peer) {
        (std::net::SocketAddr::V6(_), std::net::SocketAddr::V4(p)) => {
            std::net::SocketAddr::new(p.ip().to_ipv6_mapped().into(), p.port())
        }
        _ => peer,
    }
}

// No Debug/Serialize implementation: private material must not enter diagnostics/IPC.
#[derive(Clone)]
pub struct Identity {
    secret: StaticSecret,
}
impl Default for Identity {
    fn default() -> Self {
        Self::generate()
    }
}
impl Identity {
    /// Sensitive bytes for an OS-encrypted vault only. Never pass through UI/logs.
    pub fn vault_bytes(&self) -> [u8; 32] {
        self.secret.to_bytes()
    }
    pub fn from_vault(bytes: [u8; 32]) -> Self {
        Self {
            secret: bytes.into(),
        }
    }
    pub fn generate() -> Self {
        Self {
            secret: StaticSecret::random_from_rng(OsRng),
        }
    }
    pub fn public_key(&self) -> [u8; 32] {
        PublicKey::from(&self.secret).to_bytes()
    }
    pub fn tunnel(&self, peer: [u8; 32], index: u32) -> Tunn {
        Tunn::new(self.secret.clone(), peer.into(), None, None, index, None)
    }
}
// Future transports implement this lifecycle; no AWG/VLESS implementation is implied.
pub trait TransportLifecycle {
    fn stop(&mut self);
    fn counters(&self) -> (u64, u64);
    fn healthy(&self) -> bool;
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn android_dual_stack_socket_maps_ipv4_peer() {
        let peer = "162.159.192.1:2408".parse().unwrap();
        assert_eq!(
            wire_address("[::]:1234".parse().unwrap(), peer),
            "[::ffff:162.159.192.1]:2408".parse().unwrap()
        );
        assert_eq!(wire_address("0.0.0.0:1234".parse().unwrap(), peer), peer);
    }
    use boringtun::noise::TunnResult;
    #[test]
    fn authenticated_roundtrip() {
        let a = Identity::generate();
        let b = Identity::generate();
        let mut ta = a.tunnel(b.public_key(), 1);
        let mut tb = b.tunnel(a.public_key(), 2);
        let mut x = [0u8; 2048];
        let mut y = [0u8; 2048];
        let init = match ta.format_handshake_initiation(&mut x, false) {
            TunnResult::WriteToNetwork(p) => p.to_vec(),
            _ => panic!("init"),
        };
        let response = match tb.decapsulate(None, &init, &mut y) {
            TunnResult::WriteToNetwork(p) => p.to_vec(),
            _ => panic!("response"),
        };
        assert!(matches!(
            ta.decapsulate(None, &response, &mut x),
            TunnResult::WriteToNetwork(_)
        ));
        let mut ip = [0u8; 20];
        ip[0] = 0x45;
        ip[2..4].copy_from_slice(&20u16.to_be_bytes());
        let encrypted = match ta.encapsulate(&ip, &mut x) {
            TunnResult::WriteToNetwork(p) => p.to_vec(),
            _ => panic!("encrypt"),
        };
        match tb.decapsulate(None, &encrypted, &mut y) {
            TunnResult::WriteToTunnelV4(p, _) => assert_eq!(p, ip),
            _ => panic!("decrypt"),
        }
        let mut corrupted = encrypted;
        corrupted[20] ^= 1;
        assert!(matches!(
            tb.decapsulate(None, &corrupted, &mut y),
            TunnResult::Err(_)
        ));
    }
}
pub mod session;
pub mod dns_bridge;
pub mod tun_queue;
pub mod packet;
pub mod packet_trace;
pub mod scope;
pub mod admission;
pub mod handoff;
