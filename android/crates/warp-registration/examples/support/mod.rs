// Research host vault only. Android uses Keystore, not this Windows adapter.
use std::{
    io::Write,
    path::Path,
    process::{Command, Stdio},
};
pub fn crypt(input: &[u8], decrypt: bool) -> Result<Vec<u8>, Box<dyn std::error::Error>> {
    use base64::{engine::general_purpose::STANDARD, Engine};
    let method = if decrypt { "Unprotect" } else { "Protect" };
    let script = format!("$ErrorActionPreference='Stop'; Add-Type -AssemblyName System.Security; $b=[Convert]::FromBase64String([Console]::In.ReadToEnd()); $r=[Security.Cryptography.ProtectedData]::{method}($b,$null,[Security.Cryptography.DataProtectionScope]::CurrentUser); [Console]::Out.Write([Convert]::ToBase64String($r))");
    let mut child = Command::new("powershell.exe")
        .args(["-NoProfile", "-NonInteractive", "-Command", &script])
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()?;
    child
        .stdin
        .take()
        .unwrap()
        .write_all(STANDARD.encode(input).as_bytes())?;
    let out = child.wait_with_output()?;
    if !out.status.success() {
        return Err("OS vault operation failed".into());
    }
    Ok(STANDARD.decode(String::from_utf8(out.stdout)?.trim())?)
}
pub fn save_new(path: &Path, bytes: &[u8]) -> Result<(), Box<dyn std::error::Error>> {
    let encrypted = crypt(bytes, false)?;
    let mut f = std::fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(path)?;
    f.write_all(&encrypted)?;
    f.sync_all()?;
    if crypt(&std::fs::read(path)?, true)? != bytes {
        return Err("Vault readback mismatch".into());
    }
    Ok(())
}
#[path = "../../../android-bridge/src/https.rs"]
pub mod https;
