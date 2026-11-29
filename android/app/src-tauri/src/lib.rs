use tauri::Manager;
#[cfg(target_os="android")]
#[path="../../../crates/android-bridge/src/native.rs"]
mod native;
#[cfg(target_os="android")]
#[path="../../../crates/android-bridge/src/https.rs"]
mod https;
#[cfg(target_os="android")]
struct Vpn(tauri::plugin::PluginHandle<tauri::Wry>);
#[tauri::command]
fn vpn_action(app:tauri::AppHandle,action:String,apps:Vec<String>,accepted:bool,protocol:Option<String>,payload:Option<serde_json::Value>)->Result<String,String>{
 #[cfg(target_os="android")] {
  let response:serde_json::Value=app.state::<Vpn>().0.run_mobile_plugin("execute",serde_json::json!({"payload":payload,"action":action,"apps":apps,"accepted":accepted,"protocol":protocol.unwrap_or_else(||"wireguard".into())})).map_err(|e|e.to_string())?;
  Ok(response["status"].as_str().unwrap_or("Неизвестное состояние").into())
 }
 #[cfg(not(target_os="android"))] {let _=(app,action,apps,accepted,protocol,payload);Err("Android only".into())}
}
#[cfg_attr(mobile,tauri::mobile_entry_point)]
pub fn run(){
 tauri::Builder::default()
 .plugin(tauri::plugin::Builder::<tauri::Wry,()>::new("vpn").setup(|app,api|{
  #[cfg(target_os="android")]app.manage(Vpn(api.register_android_plugin("app.vortexpass.mobile","VpnPlugin")?));
  #[cfg(not(target_os="android"))]let _=(app,api);
  Ok(())
 }).build())
 .invoke_handler(tauri::generate_handler![vpn_action])
 .run(tauri::generate_context!()).expect("Android app failed");
}


