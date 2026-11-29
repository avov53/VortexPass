use serde::{Deserialize, Serialize};

/// Direct-route exceptions. An empty list means WARP for all apps (except VortexPass itself).
pub fn validate_apps(apps: &[String]) -> Result<(), &'static str> {
    if apps.len() > 4096
        || apps.iter().any(|p| {
            p.is_empty()
                || p == "app.vortexpass.mobile"
                || !p
                    .bytes()
                    .all(|c| c.is_ascii_alphanumeric() || c == b'_' || c == b'.')
        })
    {
        return Err("Invalid direct-route exception");
    }
    Ok(())
}
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub enum Phase {
    Idle,
    Registering,
    Scanning,
    Connecting,
    Connected,
    Failed,
}
#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Status {
    pub session: u64,
    pub sequence: u64,
    pub phase: Phase,
}
#[derive(Clone, Debug, Serialize, Deserialize)]
pub enum Command {
    Prepare,
    Connect,
    Disconnect,
    Scan,
    GetStatus,
    SetAllowedApps(Vec<String>),
    ExportDiagnostics,
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn direct_exceptions_support_all_apps_default() {
        assert!(validate_apps(&[]).is_ok());
        assert!(validate_apps(&["com.android.chrome".into()]).is_ok());
        assert!(validate_apps(&["*".into()]).is_err());
        assert!(validate_apps(&["app.vortexpass.mobile".into()]).is_err());
    }
}
