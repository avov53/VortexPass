use vp_transport::tun_queue::flush as flush_tun;
use base64::{engine::general_purpose::STANDARD, Engine};
use boringtun::noise::TunnResult;
use jni::{
    objects::{GlobalRef, JClass, JIntArray, JString},
    sys::{jint, jstring},
    JNIEnv,
};
use std::{
    io::{Read, Write},
    os::fd::{AsRawFd, FromRawFd},
    sync::{Mutex, OnceLock},
    time::{Duration, Instant},
};
use tokio_util::sync::CancellationToken;
use vp_warp_registration::{Registrar, Registration};
struct Worker {
    cancel: CancellationToken,
    join: std::thread::JoinHandle<()>,
}
static WORKER: Mutex<Option<Worker>> = Mutex::new(None);
static STATUS: OnceLock<Mutex<String>> = OnceLock::new();
static LOGGER: OnceLock<(jni::JavaVM, GlobalRef)> = OnceLock::new();
static CONFIRMED: Mutex<String> = Mutex::new(String::new());
fn init_logger(e: &mut JNIEnv, class: &JClass) {
    if LOGGER.get().is_none() {
        if let (Ok(vm), Ok(c)) = (e.get_java_vm(), e.new_global_ref(class)) {
            let _ = LOGGER.set((vm, c));
        }
    }
}
pub(crate) fn log(s: &str) {
    if let Some((vm, class)) = LOGGER.get() {
        if let Ok(mut env) = vm.attach_current_thread() {
            if let Ok(value) = env.new_string(s) {
                let class: &JClass = class.as_obj().into();
                let _ = env.call_static_method(
                    class,
                    "appendLog",
                    "(Ljava/lang/String;)V",
                    &[jni::objects::JValue::Object(value.as_ref())],
                );
                if env.exception_check().unwrap_or(false) {
                    let _ = env.exception_clear();
                }
            }
        }
    }
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_confirmedEndpoint(
    mut e: JNIEnv,
    _: JClass,
) -> jstring {
    let s = CONFIRMED.lock().map(|s| s.clone()).unwrap_or_default();
    text(&mut e, &s)
}
fn status(s: &str) {
    let changed = if let Ok(mut v) = STATUS
        .get_or_init(|| Mutex::new("Не подключён".into()))
        .lock()
    {
        let changed = *v != s;
        *v = s.into();
        changed
    } else {
        false
    };
    if changed {
        log(s);
    }
}
fn text(env: &mut JNIEnv, s: &str) -> jstring {
    env.new_string(s)
        .map(|v| v.into_raw())
        .unwrap_or(std::ptr::null_mut())
}
fn get(env: &mut JNIEnv, s: &JString) -> Result<String, String> {
    env.get_string(s)
        .map(|v| v.into())
        .map_err(|_| "JNI string".into())
}
fn stop() {
    if let Ok(mut slot) = WORKER.lock() {
        if let Some(w) = slot.take() {
            w.cancel.cancel();
            let _ = w.join.join();
        }
    }
    if let Some(q)=DNS_REPLIES.get(){if let Ok(mut q)=q.lock(){q.clear()}}
    PENDING_TUN.lock().unwrap().cancel();
    status("Не подключён");
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_status(
    mut e: JNIEnv,
    _: JClass,
) -> jstring {
    let s = STATUS
        .get_or_init(|| Mutex::new("Не подключён".into()))
        .lock()
        .map(|s| s.clone())
        .unwrap_or_else(|_| "Ошибка состояния".into());
    text(&mut e, &s)
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_stop(_: JNIEnv, _: JClass) {
    stop();
    publish_stats(serde_json::json!({}));
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_identity(
    mut e: JNIEnv,
    _: JClass,
) -> jstring {
    let key = vp_transport::Identity::generate();
    text(&mut e, &STANDARD.encode(key.vault_bytes()))
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_register(
    mut e: JNIEnv,
    class: JClass,
    key: JString,
    time: JString,
) -> jstring {
    init_logger(&mut e, &class);
    let attempt = vp_https_path::context();
    let result = (|| -> Result<String, String> {
        let key = get(&mut e, &key)?;
        let timestamp = get(&mut e, &time)?;
        let bytes: [u8; 32] = STANDARD
            .decode(key)
            .map_err(|_| "Key")?
            .try_into()
            .map_err(|_| "Key size")?;
        std::thread::Builder::new()
            .name("vp-register".into())
            .stack_size(8 * 1024 * 1024)
            .spawn(move || -> Result<String, String> {
                let rt = tokio::runtime::Builder::new_current_thread()
                    .enable_all()
                    .build()
                    .map_err(|_| "Runtime")?;
                let r = rt
                    .block_on(Registrar::new().map_err(|_| "TLS init")?.register_identity(
                        Some(&timestamp),
                        CancellationToken::new(),
                        vp_transport::Identity::from_vault(bytes),
                    ))
                    .map_err(|err| format!("Registration: {err:?}"))?;
                serde_json::to_string(&r.vault_snapshot()).map_err(|_| "Encoding".into())
            })
            .map_err(|_| "Registration thread")?
            .join()
            .map_err(|_| "Registration worker failed")?
    })();
    match result {
        Ok(s) => text(&mut e, &s),
        Err(err) => {
            if !attempt.cancel.is_cancelled() {
                status(&format!("Ошибка регистрации API: {err}"));
            }
            let _ = e.throw_new("java/lang/IllegalStateException", err);
            std::ptr::null_mut()
        }
    }
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_address(
    mut e: JNIEnv,
    _: JClass,
    snapshot: JString,
) -> jstring {
    let result = (|| -> Result<String, String> {
        let s = get(&mut e, &snapshot)?;
        let r = Registration::from_vault(serde_json::from_str(&s).map_err(|_| "JSON")?)
            .map_err(|_| "Vault")?;
        r.ipv4().map(|ip| ip.to_string()).map_err(|_| "IPv4".into())
    })();
    match result {
        Ok(s) => text(&mut e, &s),
        Err(err) => {
            let _ = e.throw_new("java/lang/IllegalStateException", err);
            std::ptr::null_mut()
        }
    }
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_start(
    mut e: JNIEnv,
    class: JClass,
    tun: jint,
    udp: jint,
    snapshot: JString,
    cached: JString,
    scan_sockets: JIntArray,
) -> jstring {
    init_logger(&mut e, &class);
    stop();
    publish_stats(serde_json::json!({}));
    publish_stats(serde_json::json!({}));
    if let Ok(mut value) = CONFIRMED.lock() {
        value.clear();
    }
    let result = (|| -> Result<(), String> {
        let s = get(&mut e, &snapshot)?;
        let r = Registration::from_vault(serde_json::from_str(&s).map_err(|_| "JSON")?)
            .map_err(|_| "Vault")?;
        r.peer().map_err(|_| "Peer")?;
        let raw = get(&mut e, &cached)?;
        let cached: Vec<std::net::SocketAddr> = serde_json::from_str::<Vec<String>>(&raw)
            .unwrap_or_else(|_| vec![raw])
            .into_iter()
            .filter_map(|s| s.parse().ok())
            .collect();
        if e.get_array_length(&scan_sockets)
            .map_err(|_| "Scan descriptors")?
            != 4
        {
            return Err("Four protected scanner sockets required".into());
        }
        let mut scan_fds = [0i32; 4];
        e.get_int_array_region(&scan_sockets, 0, &mut scan_fds)
            .map_err(|_| "Scan descriptors")?;
        let mut scan_pool = Vec::new();
        for fd in scan_fds {
            let owned = unsafe { libc::dup(fd) };
            if owned < 0 {
                return Err("Scan dup".into());
            }
            let socket = unsafe { std::net::UdpSocket::from_raw_fd(owned) };
            socket
                .set_nonblocking(true)
                .map_err(|_| "Scan nonblocking")?;
            scan_pool.push(socket);
        }
        let scan_pool = std::sync::Arc::new(scan_pool);
        // Duplicate borrowed Java descriptors. Worker owns only the duplicates.
        log(&format!("Подготовка шлюза: Android TUN уже существует={}",tun>=0));let tf=if tun>=0{Some(tun_file(tun)?)}else{None};
        let u = unsafe { libc::dup(udp) };
        if u < 0 {
            return Err("UDP dup".into());
        }
        let sock = unsafe { std::net::UdpSocket::from_raw_fd(u) };
        sock.set_nonblocking(true).map_err(|_| "UDP nonblocking")?;
        let cancel = CancellationToken::new();
        let token = cancel.clone();
        let ctx = vp_https_path::context();
        let join=std::thread::Builder::new().name("vp-tunnel".into()).stack_size(8*1024*1024).spawn(move||{
         let rt=tokio::runtime::Builder::new_current_thread().enable_all().build();
         let result=if let Ok(rt)=rt{rt.block_on(async{
          let select=async{
           let peer=r.peer().map_err(|_|"WireGuard peer")?.0;let rejected=rejected_routes(ctx.run).0;
           let candidates=vp_endpoint_scanner::catalog::candidates(&r.endpoints().map_err(|_|"Endpoints")?,cached.first().copied());
           let mut attempted=Vec::new();let mut serial=20u32;
           for endpoint in cached.into_iter().take(4){if !vp_endpoint_scanner::catalog::allowed(endpoint.ip())||attempted.contains(&endpoint)||rejected.contains(&endpoint){continue}attempted.push(endpoint);status(&format!("Проверяем сохранённый маршрут · {endpoint}"));let socket=tokio::net::UdpSocket::from_std(sock.try_clone().map_err(|_|"UDP clone")?).map_err(|_|"UDP runtime")?;serial+=1;if let Ok(session)=verified_session(&r,socket,endpoint,serial).await{return Ok(session)}log("Кандидат кэша не подтверждён; проверяем следующий")}
           let list=candidates.into_iter().filter(|p|!attempted.contains(p)&&!rejected.contains(p)).collect::<Vec<_>>();
           for batch in list.chunks(4){status("Проверяем готовые endpoints · до 4 одновременно");let mut jobs=tokio::task::JoinSet::new();for(slot,endpoint)in batch.iter().copied().enumerate(){let id=r.identity.clone();let socket=scan_pool[slot].try_clone().map_err(|_|"Scan clone")?;let cancel=token.clone();jobs.spawn(async move{let socket=tokio::net::UdpSocket::from_std(socket).map_err(|_|vp_endpoint_scanner::ProbeError::Io)?;vp_endpoint_scanner::probe(socket,endpoint,&id,peer,cancel).await.map(|v|(endpoint,v.rtt))});}
            // Finish all handshake probes before creating the retained session: no later probe may rotate its peer state.
            let mut good=Vec::new();while let Some(answer)=jobs.join_next().await{if let Ok(Ok(v))=answer{good.push(v)}}good.sort_by_key(|v|v.1);
            for(endpoint,rtt)in good{status(&format!("Handshake подтверждён · {} мс; проверяем рабочий сеанс",rtt.as_millis()));let socket=tokio::net::UdpSocket::from_std(sock.try_clone().map_err(|_|"UDP clone")?).map_err(|_|"UDP runtime")?;serial+=1;if let Ok(session)=verified_session(&r,socket,endpoint,serial).await{return Ok(session)}}
           }Err::<vp_transport::session::Session,String>("Ни один готовый маршрут не передаёт подтверждённый HTTPS".into())
          };
          let mut session=tokio::select!{biased;_=token.cancelled()=>return Ok(()),r=vp_https_path::bounded(&ctx,select)=>r.map_err(str::to_owned)??};
          let mut tf=receive_tun(tf,&token).await?;protect_connected(session.socket_fd(),"WireGuard after TUN attach")?;
          *EXPECTED_V6.lock().unwrap()=r.ipv6();*EXPECTED_IP.lock().unwrap()=r.ipv4().map_err(|_|"IPv4")?.octets();
          if let Ok(mut v)=CONFIRMED.lock(){*v=session.endpoint().to_string()}
          begin_data_plane(ctx.run);status("Транспорт готов · тот же WireGuard-сеанс; проверяем Android VPN");let mut input=vec![0;65536];let mut audit=vp_transport::packet::Audit::default();let mut held_packets=0u64;let mut scope=vp_transport::scope::Scope::default();let own4=std::net::Ipv4Addr::from(*EXPECTED_IP.lock().unwrap());let own6=EXPECTED_V6.lock().unwrap().clone();let(mut tun_rx,mut tun_tx,mut received,mut sent)=(0u64,0u64,0u64,0u64);let mut output=std::collections::VecDeque::<Vec<u8>>::new();let mut last=Instant::now();
          loop{
           if take_recheck(ctx.run){let proof=tokio::select!{biased;_=token.cancelled()=>return Ok(()),r=tokio::time::timeout(Duration::from_secs(8),crate::https::verify_session(&mut session,r.ipv4().map_err(|_|"IPv4")?))=>matches!(r,Ok(Ok(())))};finish_recheck(ctx.run,proof);}
           tokio::select!{biased;_=token.cancelled()=>return Ok::<(),String>(()),p=session.recv_ip(),if output.len()<128=>{let p=p.map_err(|e|format!("WireGuard receive: {e}"))?;if output.len()>=128{return Err("Очередь записи TUN переполнена".into())}trace_header(&p,"WG-in");output.push_back(p)},_=tokio::time::sleep(Duration::from_millis(5))=>{}}
           for _ in 0..64{if output.len()>=120{break}match session.try_recv_ip().map_err(|e|format!("WireGuard receive: {e}"))?{Some(p)=>{trace_header(&p,"WG-in");output.push_back(p)},None=>break}}
           flush_tun(&mut tf,&mut output,&mut tun_tx,&mut sent)?;
           for _ in 0..32{if output.len()>=120{break}match tf.read(&mut input){Ok(n)if n>0=>{tun_rx+=1;received+=n as u64;if !vp_transport::packet::prepare(&mut input[..n],&mut audit){continue}let mask=admission_mask(ctx.run);if mask&1!=0&&mask&2==0&&input[0]>>4==6{held_packets+=1;if output.len()<128{if let Some(error)=vp_transport::admission::ipv6_unreachable(&input[..n]){output.push_back(error)}}continue}if !scope.allow(&input[..n],own4,own6){continue}if !vp_transport::admission::allows_phase(&input[..n],mask){held_packets+=1;if mask&1!=0&&input[0]>>4==6&&output.len()<128{if let Some(error)=vp_transport::admission::ipv6_unreachable(&input[..n]){output.push_back(error)}}continue}if enqueue_dns(&input[..n]){continue}trace_header(&input[..n],"WG-enqueue");session.send_ip(&input[..n]).map_err(|e|format!("WireGuard send: {e}"))?;while output.len()<120{match session.try_recv_ip().map_err(|e|format!("WireGuard receive: {e}"))?{Some(p)=>{trace_header(&p,"WG-in");output.push_back(p)},None=>break}};flush_tun(&mut tf,&mut output,&mut tun_tx,&mut sent)?},Err(e)if e.kind()==std::io::ErrorKind::WouldBlock=>break,Ok(_)=>break,Err(e)=>return Err(format!("TUN read: {e}"))}}
           while output.len()<128{match take_dns(ctx.run){Some(p)=>output.push_back(p),None=>break}}
           flush_tun(&mut tf,&mut output,&mut tun_tx,&mut sent)?;
           if last.elapsed()>=Duration::from_secs(1){let mark=socket_mark(session.socket_fd());if let Ok(mark)=mark{if mark&0x20000==0{protect_connected(session.socket_fd(),"WireGuard mark repair")?;}}let c=session.counters();publish_stats(serde_json::json!({"startup_or_ipv6_filtered":held_packets,"admission_mask":admission_mask(ctx.run),"rejected_source_packets":scope.wrong_source,"local_control_packets":scope.local_control,"tun_ipv4":audit.ipv4,"tun_ipv6":audit.ipv6,"ip_checksum_fixed":audit.ip_fixed,"transport_checksum_fixed":audit.transport_fixed,"malformed_packets":audit.malformed,"tun_rx_packets":tun_rx,"tun_tx_packets":tun_tx,"tun_rx_bytes":received,"tun_tx_bytes":sent,"outer_socket_mark":mark.unwrap_or(0),"outer_mark_readable":mark.is_ok(),"wire_tx_bytes":c.wire_tx,"wire_rx_bytes":c.wire_rx,"transport_tx_packets":c.inner_tx,"transport_rx_packets":c.inner_rx,"auth_errors":c.invalid,"dropped_packets":c.dropped,"queued_packets":c.queued+output.len(),"last_rx_age_ms":c.last_rx_age_ms.min(i64::MAX as u64)}));last=Instant::now();}
          }
         })}else{Err("WireGuard runtime".into())};if let Err(err)=result{if !token.is_cancelled(){status(&format!("Ошибка транспорта: {err}"));}}
        }).map_err(|_|"Worker spawn")?;
        *WORKER.lock().map_err(|_| "Worker lock")? = Some(Worker { cancel, join });
        Ok(())
    })();
    match result {
        Ok(()) => text(&mut e, "Проверяем маршрут"),
        Err(err) => {
            status(&format!("Ошибка: {err}"));
            text(&mut e, &format!("Ошибка: {err}"))
        }
    }
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_masqueIdentity(
    mut e: JNIEnv,
    _: JClass,
) -> jstring {
    match vp_masque::identity() {
        Ok(s) => text(&mut e, &s),
        Err(_) => {
            let _ = e.throw_new("java/lang/IllegalStateException", "MASQUE identity");
            std::ptr::null_mut()
        }
    }
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_enrollMasque(
    mut e: JNIEnv,
    class: JClass,
    base: JString,
    key: JString,
) -> jstring {
    init_logger(&mut e, &class);
    let result = (|| -> Result<String, String> {
        let b: serde_json::Value =
            serde_json::from_str(&get(&mut e, &base)?).map_err(|_| "MASQUE base")?;
        let k = serde_json::from_str(&get(&mut e, &key)?).map_err(|_| "MASQUE key")?;
        std::thread::Builder::new()
            .name("vp-masque-register".into())
            .stack_size(8 * 1024 * 1024)
            .spawn(move || {
                let rt = tokio::runtime::Builder::new_current_thread()
                    .enable_all()
                    .build()
                    .map_err(|_| "Runtime".to_string())?;
                rt.block_on(async {
                    let ctx = vp_https_path::context();
                    vp_https_path::bounded(&ctx, vp_masque::enroll(&b, &k))
                        .await
                        .map_err(|_| ())
                        .and_then(|r| r.map_err(|_| ()))
                })
                .map_err(|_| "MASQUE API: enrollment or pinned configuration failed".to_string())
            })
            .map_err(|_| "Thread")?
            .join()
            .map_err(|_| "Worker")?
    })();
    match result {
        Ok(s) => text(&mut e, &s),
        Err(s) => {
            log(&s);
            let _ = e.throw_new("java/lang/IllegalStateException", s);
            std::ptr::null_mut()
        }
    }
}
fn protect_tcp(fd: i32) -> Result<(), String> {
    let (vm, class) = LOGGER.get().ok_or("JNI unavailable")?;
    let mut env = vm.attach_current_thread().map_err(|_| "JNI attach")?;
    let c: &JClass = class.as_obj().into();
    let ok = env
        .call_static_method(c, "prepareSocket", "(I)Z", &[jni::objects::JValue::Int(fd)])
        .and_then(|v| v.z())
        .unwrap_or(false);
    if env.exception_check().unwrap_or(false) {
        let _ = env.exception_clear();
    }
    if ok {
        Ok(())
    } else {
        Err("Protect/bind MASQUE TCP failed".into())
    }
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_startMasque(
    mut e: JNIEnv,
    class: JClass,
    tun: jint,
    snapshot: JString,
) -> jstring {
    init_logger(&mut e, &class);
    stop();
    publish_stats(serde_json::json!({}));
    let result = (|| -> Result<(), String> {
        let s: serde_json::Value =
            serde_json::from_str(&get(&mut e, &snapshot)?).map_err(|_| "MASQUE snapshot")?;
        log(&format!("Подготовка шлюза: Android TUN уже существует={}",tun>=0));let tf=if tun>=0{Some(tun_file(tun)?)}else{None};
        let cancel = CancellationToken::new();
        let token = cancel.clone();
        let join=std::thread::Builder::new().name("vp-masque".into()).stack_size(8*1024*1024).spawn(move||{
 let ctx=vp_https_path::context();
 let work=async{
  let attempts=async{let mut last="MASQUE: ни один путь не подтверждён".to_string();let rejected=rejected_routes(ctx.run).1;let mut modes=std::collections::VecDeque::from(ctx.route_candidates(&rejected));let mut tried=Vec::new();while let Some(mode)=modes.pop_front(){if tried.len()>=3{break}if tried.contains(&mode)||rejected.contains(&mode){continue}tried.push(mode);if token.is_cancelled(){return Err("Отменено".into())}let begin=Instant::now();status(&format!("Подбираем локальный обход MASQUE · {}",vp_https_path::name(mode)));
   let attempt=async{let socket=tokio::net::TcpSocket::new_v4().map_err(|_|"TCP socket")?;protect_tcp(socket.as_raw_fd())?;let tcp=socket.connect("162.159.198.2:443".parse().unwrap()).await.map_err(|_|"MASQUE TCP transport")?;protect_connected(tcp.as_raw_fd(),"MASQUE connected")?;tcp.set_nodelay(true).map_err(|_|"TCP option")?;let copy=unsafe{libc::dup(tcp.as_raw_fd())};if copy<0{return Err("MASQUE socket guard dup".into())}let outer_guard=unsafe{std::fs::File::from_raw_fd(copy)};let stream=vp_https_path::wrap(tcp,mode,ctx.cancel.clone());let mut session=vp_masque::connect(&s,stream).await.map_err(|e|format!("MASQUE TLS/CONNECT-IP: {e}"))?;status("Проверяем туннель MASQUE · HTTPS warp=on");let ip=s["response"]["config"]["interface"]["addresses"]["v4"].as_str().ok_or("IPv4")?.parse().map_err(|_|"IPv4")?;crate::https::verify_masque(&mut session,ip).await.map_err(|e|format!("HTTPS warp=on не подтверждён: {e}"))?;log("Первый MASQUE HTTPS подтверждён; повторяем до чтения Android TUN");tokio::time::sleep(Duration::from_secs(1)).await;crate::https::verify_masque(&mut session,ip).await.map_err(|e|format!("MASQUE контроль ДО чтения Android TUN: {e}"))?;log("Два MASQUE HTTPS подряд подтверждены до чтения TUN");Ok::<_,String>((session,outer_guard))};
   match tokio::time::timeout(Duration::from_secs(18),attempt).await{Ok(Ok(session))=>{*ctx.masque_result.lock().unwrap()=Some(mode);ctx.emit("MASQUE HTTPS warp=on","verified",begin);return Ok(session)},Ok(Err(e))=>{ctx.emit("MASQUE attempt",&e,begin);last=e},Err(_)=>{ctx.emit("MASQUE attempt","timeout",begin);last="MASQUE timeout 18s".into()}}

  }Err(last)};
  let(mut session,outer_guard)=vp_https_path::bounded(&ctx,attempts).await.map_err(str::to_owned)??;
  let mut tf=receive_tun(tf,&token).await?;protect_connected(outer_guard.as_raw_fd(),"MASQUE after TUN attach")?;
  *EXPECTED_V6.lock().unwrap()=s["response"]["config"]["interface"]["addresses"]["v6"].as_str().and_then(|v|v.parse().ok());*EXPECTED_IP.lock().unwrap()=s["response"]["config"]["interface"]["addresses"]["v4"].as_str().ok_or("IPv4")?.parse::<std::net::Ipv4Addr>().map_err(|_|"IPv4")?.octets();
  begin_data_plane(ctx.run);status("Транспорт готов · MASQUE HTTP/2; проверяем Android VPN");let mut input=vec![0;65536];let mut audit=vp_transport::packet::Audit::default();let mut held_packets=0u64;let mut scope=vp_transport::scope::Scope::default();let own4=std::net::Ipv4Addr::from(*EXPECTED_IP.lock().unwrap());let own6=*EXPECTED_V6.lock().unwrap();let(mut tun_rx,mut tun_tx,mut rx_bytes,mut tx_bytes)=(0u64,0u64,0u64,0u64);let mut last_rx=Instant::now();let mut remote_rx=0u64;let mut remote_tx=0u64;let mut output=std::collections::VecDeque::new();loop{if take_recheck(ctx.run){let ip=s["response"]["config"]["interface"]["addresses"]["v4"].as_str().ok_or("IPv4")?.parse().map_err(|_|"IPv4")?;let proof=tokio::select!{biased;_=token.cancelled()=>return Ok(()),r=tokio::time::timeout(Duration::from_secs(8),crate::https::verify_masque(&mut session,ip))=>matches!(r,Ok(Ok(())))};finish_recheck(ctx.run,proof);}flush_tun(&mut tf,&mut output,&mut tun_tx,&mut tx_bytes)?;tokio::select!{biased;_=token.cancelled()=>return Ok::<(),String>(()),p=session.read(),if output.len()<128=>{let p=p.ok_or("MASQUE поток закрыт")?;if output.len()>=128{return Err("MASQUE TUN queue bound".into())}trace_header(&p,"MASQUE-in");output.push_back(p.to_vec());remote_rx+=1;last_rx=Instant::now();},_=tokio::time::sleep(Duration::from_millis(5))=>{}}for _ in 0..32{if output.len()>=120{break}match tf.read(&mut input){Ok(n)if n>0=>{tun_rx+=1;rx_bytes+=n as u64;if !vp_transport::packet::prepare(&mut input[..n],&mut audit){continue}let mask=admission_mask(ctx.run);if mask&1!=0&&mask&2==0&&input[0]>>4==6{held_packets+=1;if output.len()<128{if let Some(error)=vp_transport::admission::ipv6_unreachable(&input[..n]){output.push_back(error)}}continue}if !scope.allow(&input[..n],own4,own6){continue}if !vp_transport::admission::allows_phase(&input[..n],mask){held_packets+=1;if mask&1!=0&&input[0]>>4==6&&output.len()<128{if let Some(error)=vp_transport::admission::ipv6_unreachable(&input[..n]){output.push_back(error)}}continue}if enqueue_dns(&input[..n]){continue}trace_header(&input[..n],"MASQUE-enqueue");tokio::select!{biased;_=token.cancelled()=>return Ok(()),r=session.write(&input[..n])=>r.map_err(|_|"MASQUE send")?};remote_tx+=1},Err(e)if e.kind()==std::io::ErrorKind::WouldBlock=>break,Ok(_)=>break,Err(_)=>return Err("TUN read".into())}}while output.len()<128{match take_dns(ctx.run){Some(p)=>output.push_back(p),None=>break}}flush_tun(&mut tf,&mut output,&mut tun_tx,&mut tx_bytes)?;publish_stats(serde_json::json!({"startup_or_ipv6_filtered":held_packets,"admission_mask":admission_mask(ctx.run),"rejected_source_packets":scope.wrong_source,"local_control_packets":scope.local_control,"tun_ipv4":audit.ipv4,"tun_ipv6":audit.ipv6,"ip_checksum_fixed":audit.ip_fixed,"transport_checksum_fixed":audit.transport_fixed,"malformed_packets":audit.malformed,"tun_rx_packets":tun_rx,"tun_tx_packets":tun_tx,"tun_rx_bytes":rx_bytes,"tun_tx_bytes":tx_bytes,"outer_socket_mark":socket_mark(outer_guard.as_raw_fd()).unwrap_or(0),"transport_tx_packets":remote_tx,"transport_rx_packets":remote_rx,"queued_packets":output.len(),"last_rx_age_ms":last_rx.elapsed().as_millis()as u64}));}
 };
 let rt=tokio::runtime::Builder::new_current_thread().enable_all().build();if let Ok(rt)=rt{let result=rt.block_on(async{tokio::select!{biased;_=token.cancelled()=>Ok(()),r=work=>r}});if let Err(err)=result{if !token.is_cancelled(){status(&format!("Ошибка MASQUE: {err}"));}}}
 }).map_err(|_|"Worker start")?;
        *WORKER.lock().map_err(|_| "Worker lock")? = Some(Worker { cancel, join });
        Ok(())
    })();
    match result {
        Ok(()) => text(&mut e, "Подготовка MASQUE HTTP/2"),
        Err(err) => {
            status(&format!("Ошибка MASQUE: {err}"));
            text(&mut e, &err)
        }
    }
}

fn path_event(s: &str) {
    let c = vp_https_path::context();
    if !c.cancel.is_cancelled() && s.starts_with(&format!("Попытка {} ·", c.run)) {
        status(s)
    }
}
fn before_post() -> bool {
    let ctx = vp_https_path::context();
    if ctx.cancel.is_cancelled() {
        return false;
    }
    let Some((vm, class)) = LOGGER.get() else {
        return false;
    };
    let Ok(mut env) = vm.attach_current_thread() else {
        return false;
    };
    let c: &JClass = class.as_obj().into();
    let ok = env
        .call_static_method(
            c,
            "markPostStarted",
            "(J)Z",
            &[jni::objects::JValue::Long(ctx.run as i64)],
        )
        .and_then(|v| v.z())
        .unwrap_or(false);
    let _ = env.exception_clear();
    ok
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_configure(
    mut e: JNIEnv,
    class: JClass,
    run: jni::sys::jlong,
    options: JString,
    budget: jni::sys::jlong,
) {
    init_logger(&mut e, &class);
    let v: serde_json::Value = get(&mut e, &options)
        .ok()
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default();
    vp_https_path::configure(vp_https_path::Context {
        run: run as u64,
        deadline: Instant::now() + Duration::from_millis(budget.clamp(1, 120000) as u64),
        api_cached: v["api"].as_str().and_then(vp_https_path::parse),
        fallbacks: v["fallbacks"]
            .as_array()
            .map(|a| {
                a.iter()
                    .filter_map(|s| s.as_str().and_then(vp_https_path::parse))
                    .take(3)
                    .collect()
            })
            .unwrap_or_default(),
        masque_cached: v["masque"].as_str().and_then(vp_https_path::parse),
        observer: path_event,
        before_post,
        ..Default::default()
    });
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_cancelPreparation(_: JNIEnv, _: JClass) {
    vp_https_path::cancel();
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_pathResult(
    mut e: JNIEnv,
    _: JClass,
) -> jstring {
    let c = vp_https_path::context();
    let api = c.api_result.lock().unwrap().map(vp_https_path::name);
    let masque = c.masque_result.lock().unwrap().map(vp_https_path::name);
    let evidence = c.evidence.lock().map(|v| v.clone()).unwrap_or_default();
    text(
        &mut e,
        &serde_json::json!({"api":api,"masque":masque,"evidence":evidence}).to_string(),
    )
}

static RUNTIME_STATS: OnceLock<Mutex<serde_json::Value>> = OnceLock::new();
fn publish_stats(mut v: serde_json::Value) {
    v["run"] = serde_json::json!(vp_https_path::context().run);
    if let Ok(mut s) = RUNTIME_STATS
        .get_or_init(|| Mutex::new(serde_json::json!({})))
        .lock()
    {
        *s = v
    }
}
#[unsafe(no_mangle)]
pub extern "system" fn Java_app_vortexpass_mobile_Native_statistics(
    mut e: JNIEnv,
    _: JClass,
) -> jstring {
    let s = RUNTIME_STATS
        .get_or_init(|| Mutex::new(serde_json::json!({})))
        .lock()
        .map(|v| v.to_string())
        .unwrap_or_else(|_| "{}".into());
    text(&mut e, &s)
}
async fn verified_session(
    r: &Registration,
    socket: tokio::net::UdpSocket,
    endpoint: std::net::SocketAddr,
    index: u32,
) -> Result<vp_transport::session::Session, String> {
    let peer = r.peer().map_err(|_| "peer")?.0;
    let ip = r.ipv4().map_err(|_| "IPv4")?;
    let mut s = vp_transport::session::Session::new(&r.identity, peer, index, socket, endpoint)
        .await
        .map_err(|e| format!("UDP: {e}"))?;
    protect_connected(s.socket_fd(),"WireGuard connected")?;
    crate::https::verify_session(&mut s, ip)
        .await
        .map_err(|_| "HTTPS рабочего сеанса не подтверждён")?;
    log("Первый HTTPS подтверждён; проверяем сохранность сеанса без передачи пакетов Android");
    tokio::time::sleep(Duration::from_secs(1)).await;
    let before=s.counters();let second=crate::https::verify_session(&mut s,ip).await;let after=s.counters();log(&format!("WG повторный контроль: IP tx={}, IP rx={}, wire tx={}, wire rx={}, auth errors={}, queued={}",after.inner_tx.saturating_sub(before.inner_tx),after.inner_rx.saturating_sub(before.inner_rx),after.wire_tx.saturating_sub(before.wire_tx),after.wire_rx.saturating_sub(before.wire_rx),after.invalid.saturating_sub(before.invalid),after.queued));second.map_err(|_|{log("Повторный HTTPS отказал ДО чтения Android TUN");"Сеанс потерял передачу данных до допуска Android".to_owned()})?;
    log("Два HTTPS подряд в одном WireGuard-сеансе подтверждены до чтения TUN");
    Ok(s)
}
static DNS_REPLIES:OnceLock<Mutex<std::collections::VecDeque<(u64,Vec<u8>)>>>=OnceLock::new();
fn take_dns(run:u64)->Option<Vec<u8>>{let mut q=DNS_REPLIES.get_or_init(||Mutex::new(std::collections::VecDeque::new())).lock().ok()?;while let Some((id,p))=q.pop_front(){if id==run{return Some(p)}}None}
fn enqueue_dns(packet:&[u8])->bool{if vp_transport::dns_bridge::query(packet).is_none(){return false}let ctx=vp_https_path::context();let Some((vm,class))=LOGGER.get()else{return false};let Ok(mut env)=vm.attach_current_thread()else{return false};let Ok(data)=env.byte_array_from_slice(packet)else{return false};let c:&JClass=class.as_obj().into();let ok=env.call_static_method(c,"enqueueDns","(J[B)Z",&[jni::objects::JValue::Long(ctx.run as i64),jni::objects::JValue::Object(data.as_ref())]).and_then(|v|v.z()).unwrap_or(false);let _=env.exception_clear();ok}
#[unsafe(no_mangle)]pub extern "system" fn Java_app_vortexpass_mobile_Native_dnsReply(mut e:JNIEnv,_:JClass,run:jni::sys::jlong,original:jni::objects::JByteArray,answer:jni::objects::JByteArray){let ctx=vp_https_path::context();if ctx.cancel.is_cancelled()||ctx.run!=run as u64{return}let Ok(original)=e.convert_byte_array(original)else{return};let Ok(answer)=e.convert_byte_array(answer)else{return};if let Some(packet)=vp_transport::dns_bridge::response(&original,&answer){if let Ok(mut q)=DNS_REPLIES.get_or_init(||Mutex::new(std::collections::VecDeque::new())).lock(){if q.len()<128{q.push_back((run as u64,packet))}}}}

struct PacketTrace{run:u64,start:Instant,events:Vec<String>}
static TRACE_STATE:OnceLock<Mutex<PacketTrace>>=OnceLock::new();
static EXPECTED_IP:Mutex<[u8;4]>=Mutex::new([0;4]);
fn trace_header(p:&[u8],stage:&str){let run=vp_https_path::context().run;let mut state=TRACE_STATE.get_or_init(||Mutex::new(PacketTrace{run,start:Instant::now(),events:vec![]})).lock().unwrap();if state.run!=run{*state=PacketTrace{run,start:Instant::now(),events:vec![]}}if state.events.len()>=128||state.start.elapsed()>Duration::from_secs(15){return}if let Some(header)=vp_transport::packet_trace::describe(p,*EXPECTED_IP.lock().unwrap()){let ms=state.start.elapsed().as_millis();let utc=std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap_or_default().as_millis();state.events.push(format!("{utc}§Packet +{ms}ms · {stage} · {header}"));}}
#[unsafe(no_mangle)]pub extern "system" fn Java_app_vortexpass_mobile_Native_packetTrace(mut e:JNIEnv,_:JClass)->jstring{let run=vp_https_path::context().run;let messages=TRACE_STATE.get().and_then(|q|q.lock().ok()).filter(|q|q.run==run).map(|q|q.events.join("\n")).unwrap_or_default();text(&mut e,&messages)}

static RECHECK:Mutex<(u64,bool,String)>=Mutex::new((0,false,String::new()));
fn take_recheck(run:u64)->bool{let mut v=RECHECK.lock().unwrap();if v.0==run&&v.1{v.1=false;true}else{false}}
fn finish_recheck(run:u64,ok:bool){let text=if ok{"Внутренний HTTPS после отказа Android: warp=on подтверждён в том же сеансе"}else{"Внутренний HTTPS после отказа Android: ответ не получен в том же сеансе"};let mut v=RECHECK.lock().unwrap();if v.0==run{v.2=text.into();}drop(v);log(text);}
#[unsafe(no_mangle)]pub extern "system" fn Java_app_vortexpass_mobile_Native_requestRecheck(_:JNIEnv,_:JClass){*RECHECK.lock().unwrap()=(vp_https_path::context().run,true,String::new());}
#[unsafe(no_mangle)]pub extern "system" fn Java_app_vortexpass_mobile_Native_recheckResult(mut e:JNIEnv,_:JClass)->jstring{let v=RECHECK.lock().unwrap();let message=if v.0==vp_https_path::context().run{v.2.as_str()}else{""};text(&mut e,message)}

type RejectedRoutes=(u64,Vec<std::net::SocketAddr>,Vec<vp_https_path::Mode>);
static REJECTED:Mutex<RejectedRoutes>=Mutex::new((0,vec![],vec![]));
fn rejected_routes(run:u64)->(Vec<std::net::SocketAddr>,Vec<vp_https_path::Mode>){let mut s=REJECTED.lock().unwrap();if s.0!=run{*s=(run,vec![],vec![])}(s.1.clone(),s.2.clone())}
#[unsafe(no_mangle)]pub extern "system" fn Java_app_vortexpass_mobile_Native_rejectCurrentRoute(_:JNIEnv,_:JClass){let ctx=vp_https_path::context();let _=rejected_routes(ctx.run);let mut s=REJECTED.lock().unwrap();if let Ok(endpoint)=CONFIRMED.lock().unwrap().parse(){if !s.1.contains(&endpoint){s.1.push(endpoint)}}if let Some(mode)=*ctx.masque_result.lock().unwrap(){if !s.2.contains(&mode){s.2.push(mode)}}}

fn begin_data_plane(run:u64){ADMISSION.lock().unwrap().begin(run);*TRACE_STATE.get_or_init(||Mutex::new(PacketTrace{run,start:Instant::now(),events:vec![]})).lock().unwrap()=PacketTrace{run,start:Instant::now(),events:vec![]};}

static EXPECTED_V6:Mutex<Option<std::net::Ipv6Addr>>=Mutex::new(None);


fn socket_mark(fd:i32)->Result<u32,i32>{let mut mark=0u32;let mut len=std::mem::size_of_val(&mark)as libc::socklen_t;let code=unsafe{libc::getsockopt(fd,libc::SOL_SOCKET,libc::SO_MARK,&mut mark as *mut _ as *mut _,&mut len)};if code==0{Ok(mark)}else{Err(std::io::Error::last_os_error().raw_os_error().unwrap_or(-1))}}
fn protect_connected(fd:i32,stage:&str)->Result<(),String>{let before=socket_mark(fd);let(vm,class)=LOGGER.get().ok_or("JVM logger")?;let mut env=vm.attach_current_thread().map_err(|_|"JVM attach")?;let c:&JClass=class.as_obj().into();let ok=env.call_static_method(c,"protectConnectedSocket","(I)Z",&[jni::objects::JValue::Int(fd)]).and_then(|v|v.z()).unwrap_or(false);let _=env.exception_clear();let after=socket_mark(fd);log(&format!("Outer socket · {stage} · mark before={before:?} after={after:?}; protect={ok}"));if !ok{return Err("Android отказал в защите внешнего сокета".into())}if let Ok(mark)=after{if mark&0x20000==0{return Err("После protect внешний сокет остался без protectedFromVpn".into())}}Ok(())}

static ADMISSION:Mutex<vp_transport::admission::Gate>=Mutex::new(vp_transport::admission::Gate::new());
fn admission_mask(run:u64)->u8{ADMISSION.lock().unwrap().mask(run)}
#[unsafe(no_mangle)]pub extern "system" fn Java_app_vortexpass_mobile_Native_confirmAndroidRoute(_:JNIEnv,_:JClass,run:jni::sys::jlong,ipv6:jni::sys::jboolean)->jni::sys::jboolean{let ctx=vp_https_path::context();if ctx.run!=run as u64||ctx.cancel.is_cancelled(){return 0}if !ADMISSION.lock().unwrap().confirm(ctx.run,ipv6!=0){return 0}log("Открыта передача приложений после подтверждения Android VPN");1}

#[unsafe(no_mangle)]pub extern "system" fn Java_app_vortexpass_mobile_Native_enableDnsCheck(_:JNIEnv,_:JClass,run:jni::sys::jlong)->jni::sys::jboolean{let ctx=vp_https_path::context();if run as u64!=ctx.run||ctx.cancel.is_cancelled(){return 0}if !ADMISSION.lock().unwrap().enable_dns(ctx.run){return 0}log("Контроль TCP/TLS прошёл; допускаем DNS для проверки Android");1}

static PENDING_TUN:Mutex<vp_transport::handoff::Slot<std::fs::File>>=Mutex::new(vp_transport::handoff::Slot::new());
fn tun_file(fd:i32)->Result<std::fs::File,String>{let own=unsafe{libc::dup(fd)};if own<0{return Err("TUN dup".into())}let file=unsafe{std::fs::File::from_raw_fd(own)};let flags=unsafe{libc::fcntl(own,libc::F_GETFL)};if flags<0||unsafe{libc::fcntl(own,libc::F_SETFL,flags|libc::O_NONBLOCK)}<0{return Err("TUN nonblocking".into())}Ok(file)}
async fn receive_tun(initial:Option<std::fs::File>,cancel:&CancellationToken)->Result<std::fs::File,String>{if let Some(file)=initial{return Ok(file)}let rx=PENDING_TUN.lock().unwrap().arm(vp_https_path::context().run);status("WARP подготовлен без TUN · создаём Android VPN");tokio::select!{biased;_=cancel.cancelled()=>Err("Отменено".into()),r=tokio::time::timeout(Duration::from_secs(15),rx)=>r.map_err(|_|"Android не передал TUN за15 секунд".to_owned())?.map_err(|_|"Передача TUN закрыта".to_owned())}}
#[unsafe(no_mangle)]pub extern "system" fn Java_app_vortexpass_mobile_Native_attachTun(_:JNIEnv,_:JClass,run:jni::sys::jlong,fd:jint)->jni::sys::jboolean{let ctx=vp_https_path::context();if ctx.run!=run as u64||ctx.cancel.is_cancelled(){return 0}let mut slot=PENDING_TUN.lock().unwrap();if !slot.waiting(ctx.run){return 0}let Ok(file)=tun_file(fd)else{return 0};slot.deliver(ctx.run,file)as u8}

