use std::net::{IpAddr, SocketAddr};
/// Small explicit ingress sample, NOT a CIDR sweep. Every candidate still needs peer authentication.
pub const VERSION: u32 = 1;
const HOSTS: [&str; 8] = [
    "162.159.192.1",
    "162.159.192.2",
    "162.159.193.1",
    "162.159.195.1",
    "188.114.96.1",
    "188.114.97.1",
    "188.114.98.1",
    "188.114.99.1",
];
pub fn allowed(ip: IpAddr) -> bool {
    match ip {
        IpAddr::V4(ip) => {
            let o = ip.octets();
            (o[0..2] == [162, 159] && (192..=199).contains(&o[2]))
                || (o[0..2] == [188, 114] && (96..=99).contains(&o[2]))
        }
        IpAddr::V6(ip) => {
            let s = ip.segments();
            s[0] == 0x2606 && s[1] == 0x4700 && s[2] == 0x100
        }
    }
}
pub fn candidates(api: &[SocketAddr], cached: Option<SocketAddr>) -> Vec<SocketAddr> {
    let mut result = Vec::new();
    let mut add = |e: SocketAddr| {
        if allowed(e.ip()) && e.port() != 0 && !result.contains(&e) && result.len() < 32 {
            result.push(e);
        }
    };
    if let Some(e) = cached {
        add(e)
    }
    for e in api.iter().take(2) {
        add(*e)
    }
    let mut ips: Vec<IpAddr> = api
        .iter()
        .map(|e| e.ip())
        .filter(|ip| allowed(*ip))
        .collect();
    ips.extend(HOSTS.iter().map(|s| s.parse::<IpAddr>().unwrap()));
    ips.dedup();
    let mut ports = vec![2408, 500, 1701, 4500];
    for e in api.iter().take(4) {
        if !ports.contains(&e.port()) {
            ports.push(e.port());
        }
    }
    for port in ports {
        for ip in &ips {
            add(SocketAddr::new(*ip, port));
        }
    }
    result
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn bounded_unique_and_no_private_hosts() {
        let e = "162.159.192.1:2408".parse().unwrap();
        let c = candidates(&[e], Some("127.0.0.1:9".parse().unwrap()));
        assert_eq!(c.len(), 32);
        assert_eq!(c[0], e);
        let set: std::collections::HashSet<_> = c.iter().collect();
        assert_eq!(set.len(), c.len());
        assert!(c.iter().all(|e| allowed(e.ip())));
    }
}
