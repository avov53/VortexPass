use boringtun::noise::TunnResult;
use std::{
    net::SocketAddr,
    time::{Duration, Instant},
};
use tokio::net::UdpSocket;
use tokio_util::sync::CancellationToken;
use vp_transport::Identity;
pub mod catalog;
pub mod search;

#[derive(Debug, Clone, PartialEq)]
pub enum ProbeError {
    Cancelled,
    Timeout,
    Io,
    Protocol,
}
// Handshake proof only. NEVER marks HTTPS/WARP data delivery as confirmed.
#[derive(Debug)]
pub struct HandshakeMeasurement {
    pub endpoint: SocketAddr,
    pub rtt: Duration,
}

// Caller must create/protect/bind socket to the physical Android Network before passing it here.
pub async fn probe(
    socket: UdpSocket,
    endpoint: SocketAddr,
    identity: &Identity,
    peer: [u8; 32],
    cancel: CancellationToken,
) -> Result<HandshakeMeasurement, ProbeError> {
    let operation = async {
        let address =
            vp_transport::wire_address(socket.local_addr().map_err(|_| ProbeError::Io)?, endpoint);
        socket.connect(address).await.map_err(|_| ProbeError::Io)?;
        let mut tunnel = identity.tunnel(peer, 1);
        let mut output = [0u8; 2048];
        let mut input = [0u8; 2048];
        let start = Instant::now();
        if let TunnResult::WriteToNetwork(packet) =
            tunnel.format_handshake_initiation(&mut output, false)
        {
            socket.send(packet).await.map_err(|_| ProbeError::Io)?;
        } else {
            return Err(ProbeError::Protocol);
        }
        loop {
            let size = socket.recv(&mut input).await.map_err(|_| ProbeError::Io)?;

            let is_response = size == 92 && input[..4] == [2, 0, 0, 0];
            match tunnel.decapsulate(Some(endpoint.ip()), &input[..size], &mut output) {
                TunnResult::WriteToNetwork(packet) => {
                    socket.send(packet).await.map_err(|_| ProbeError::Io)?;
                    if is_response {
                        return Ok(HandshakeMeasurement {
                            endpoint,
                            rtt: start.elapsed(),
                        });
                    }
                }
                TunnResult::Err(_) => continue,
                _ => {}
            }
        }
    };
    tokio::select! { biased;
        _ = cancel.cancelled() => Err(ProbeError::Cancelled),
        result = tokio::time::timeout(Duration::from_secs(3), operation) => result.unwrap_or(Err(ProbeError::Timeout))
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[tokio::test]
    async fn real_udp_requires_authenticated_peer() {
        let client = Identity::generate();
        let server = Identity::generate();
        let mut tunnel = server.tunnel(client.public_key(), 2);
        let peer = server.public_key();
        let listener = UdpSocket::bind("127.0.0.1:0").await.unwrap();
        let endpoint = listener.local_addr().unwrap();
        let task = tokio::spawn(async move {
            let mut input = [0u8; 2048];
            let mut output = [0u8; 2048];
            let (n, addr) = listener.recv_from(&mut input).await.unwrap();
            if let TunnResult::WriteToNetwork(p) =
                tunnel.decapsulate(Some(addr.ip()), &input[..n], &mut output)
            {
                listener.send_to(p, addr).await.unwrap();
            } else {
                panic!("no response");
            }
        });
        let socket = UdpSocket::bind("127.0.0.1:0").await.unwrap();
        let measured = probe(socket, endpoint, &client, peer, CancellationToken::new())
            .await
            .unwrap();
        assert_eq!(measured.endpoint, endpoint);
        task.await.unwrap();
    }
    #[tokio::test]
    async fn cancellation_is_not_success() {
        let c = CancellationToken::new();
        c.cancel();
        let s = UdpSocket::bind("127.0.0.1:0").await.unwrap();
        assert!(matches!(
            probe(
                s,
                "127.0.0.1:9".parse().unwrap(),
                &Identity::generate(),
                Identity::generate().public_key(),
                c
            )
            .await,
            Err(ProbeError::Cancelled)
        ));
    }
}
