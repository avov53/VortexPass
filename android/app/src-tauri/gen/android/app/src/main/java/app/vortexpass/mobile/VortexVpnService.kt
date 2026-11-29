package app.vortexpass.mobile
import android.app.*
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.*
import android.os.*
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.time.Instant
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.TimeUnit
import org.json.JSONObject
class VortexVpnService:VpnService(){
 companion object{
  @Volatile private var instance:VortexVpnService?=null
  @Volatile var activeProtocol="wireguard";@Volatile var message="Не подключён";@Volatile var running=false;@Volatile var routeReady=false;@Volatile var confirmed=false;@Volatile var activeApps:Set<String> = emptySet()
  fun protectAndBind(fd:Int):Boolean{val s=instance?:return false;return runCatching{SocketRoute.prepare({ParcelFileDescriptor.fromFd(fd).use{s.currentNetwork?.bindSocket(it.fileDescriptor)?:error("Нет физической сети")}}, {s.protect(fd)});true}.getOrDefault(false)}
  fun protectConnected(fd:Int):Boolean{val s=instance?:return false;return runCatching{s.protect(fd)}.getOrDefault(false)}
  fun markPost(run:Long):Boolean{val s=instance?:return false;if(!running||run!=s.currentRun)return false;return runCatching{Vault(s).write(s.pendingName,"uncertain");true}.getOrDefault(false)}
 }
 private val executor=Executors.newSingleThreadExecutor();private val timer=Executors.newSingleThreadScheduledExecutor();private val lifecycle=Any();private val generation=AtomicInteger(0)
 @Volatile private var currentNetwork:Network?=null;@Volatile private var currentRun=0L
 private var pendingBuilder:Builder?=null;private var tun:ParcelFileDescriptor?=null;private var snapshot:String?=null;private var sockets=mutableListOf<DatagramSocket>();private var descriptors=mutableListOf<ParcelFileDescriptor>()
 private lateinit var cm:ConnectivityManager;private lateinit var store:NetworkStore;private var networkIdentity:NetworkStore.Identity?=null;private var label="";private var labelHint="";private var force=false;private var deadline=0L;private var callback:ConnectivityManager.NetworkCallback?=null;private var pendingName="attempt-state"
 private fun closeSockets(){TunnelDns.stop();descriptors.forEach{runCatching{it.close()}};sockets.forEach{it.close()};descriptors.clear();sockets.clear()}
 override fun onCreate(){super.onCreate();Migration015.run(this);instance=this;AppLog.init(this);cm=getSystemService(ConnectivityManager::class.java);store=NetworkStore(this)}
 private fun phase(s:String){message=s;AppLog.record("Попытка $currentRun · $s")}
 private fun checkRun(g:Int){check(running&&generation.get()==g&&SystemClock.elapsedRealtime()<deadline){"Подключение отменено или истёк бюджет 120 с"}}
 private fun configure(n:Network,g:Int){checkRun(g);currentRun=SystemClock.elapsedRealtimeNanos();networkIdentity=store.identify(n,if(labelHint==store.hint(n))label else "");val identity=networkIdentity!!;val options=if(force)JSONObject()else store.options(identity,activeProtocol);if(force){options.remove("api");options.remove("masque");options.remove("endpoint")};Native.configure(currentRun,options.toString(),(deadline-SystemClock.elapsedRealtime()).coerceAtLeast(1));phase(if(identity.persistent)"Проверяем сохранённый маршрут сети"else"Сеть не определена однозначно; для сохранения задайте имя в настройках")}
 private fun savePaths(success:Boolean,error:String=""){val identity=networkIdentity?:return;val paths=runCatching{JSONObject(Native.pathResult())}.getOrDefault(JSONObject());store.save(identity,activeProtocol,paths,if(success&&activeProtocol=="wireguard")Native.confirmedEndpoint()else null,success,error)}
 override fun onStartCommand(intent:Intent?,flags:Int,startId:Int):Int{
  if(intent?.action=="stop"){shutdown();return START_NOT_STICKY}
  if(running){return START_NOT_STICKY}
  recoveryUsed=false;lastHealthRx=0;lastHealthTx=0;unansweredSince=0;activeProtocol=intent?.getStringExtra("protocol")?:"wireguard";label=intent?.getStringExtra("networkName")?:"";labelHint=intent?.getStringExtra("networkHint")?:"";force=intent?.getBooleanExtra("force",false)==true;running=true;confirmed=false;val g=generation.incrementAndGet();deadline=SystemClock.elapsedRealtime()+120000;foreground();phase("Подготовка WARP")
  val apps=intent?.getStringArrayExtra("apps")?.toList()?:emptyList()
  timer.schedule({if(generation.get()==g&&running&&!confirmed&&SystemClock.elapsedRealtime()>=deadline){phase("Ошибка: истёк бюджет подключения 120 с");Native.cancelPreparation();Native.stop();terminalFailure();}},120,java.util.concurrent.TimeUnit.SECONDS)
  executor.execute{try{
   require(apps.none{it==packageName});apps.forEach{packageManager.getPackageInfo(it,0)};activeApps=apps.toSet()
   val network=physicalNetwork()?:error("Нет физической сети");currentNetwork=network;Native.stop();configure(network,g)
   val vault=Vault(this);val reg=if(activeProtocol=="masque")"masque-registration"else"registration";var saved=vault.read(reg)
   if(saved==null){require(intent?.getBooleanExtra("accepted",false)==true){"Нужно принять условия Cloudflare"};val attempt=if(activeProtocol=="masque")"masque-attempt"else"attempt";pendingName="$attempt-state"
    // A pending POST is never repeated without an explicit user acknowledgement.
    if(vault.read(attempt)!=null&&vault.read(pendingName)==null&&!(activeProtocol=="masque"&&vault.read("masque-base")!=null))vault.write(pendingName,"uncertain")
    if(vault.read(pendingName)=="uncertain"&&intent?.getBooleanExtra("retryRegistration",false)!=true)error("Результат прежнего POST неизвестен. Подтвердите ручной повтор регистрации в настройках; ключ сохранён")
    val identity=vault.read(attempt)?:Native.identity().also{vault.write(attempt,it);vault.write(pendingName,"ready")}
    var base=if(activeProtocol=="masque")vault.read("masque-base")else null
    if(base==null){phase("Проверяем API регистрации");base=Native.register(identity,Instant.now().toString());if(activeProtocol=="masque")vault.write("masque-base",base);checkRun(g)}
    saved=if(activeProtocol=="masque"){val key=vault.read("masque-key")?:Native.masqueIdentity().also{vault.write("masque-key",it)};phase("MASQUE · регистрация сохранённого P-256 ключа");Native.enrollMasque(base,key)}else base
    vault.write(reg,saved);vault.write(pendingName,"saved");phase("Регистрация сохранена в Keystore");savePaths(false)
   }
   checkRun(g);snapshot=saved
   val addresses=JSONObject(saved).getJSONObject("response").getJSONObject("config").getJSONObject("interface").getJSONObject("addresses");val v6=addresses.optString("v6")
   val builder=Builder().setSession("VortexPass · WARP").setMtu(1280).setBlocking(false).addAddress(addresses.getString("v4"),32).addRoute("0.0.0.0",0).addDnsServer("1.1.1.1").addDnsServer("1.0.0.1").addAddress(if(v6.isNotBlank())v6 else"fd00:5650::1",128).addRoute("::",0)
   apps.forEach{builder.addDisallowedApplication(it)}
   synchronized(lifecycle){checkRun(g);pendingBuilder=builder;routeReady=false};AppLog.record("Подготовка WARP начата без созданного Android TUN")
   val cb=object:ConnectivityManager.NetworkCallback(){
    override fun onAvailable(n:Network){if(generation.get()!=g||n==currentNetwork)return;val caps=cm.getNetworkCapabilities(n);if(caps?.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)!=true||physicalNetwork()!=n)return;scheduleNetwork(g,n)}
    override fun onCapabilitiesChanged(n:Network,c:NetworkCapabilities){if(generation.get()!=g)return;if(n==currentNetwork&&!c.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)){physicalNetwork()?.takeIf{it!=n}?.let{scheduleNetwork(g,it)}}else if(n!=currentNetwork&&c.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)&&physicalNetwork()==n)scheduleNetwork(g,n)}
    override fun onLost(n:Network){if(generation.get()==g&&currentNetwork==n){Native.cancelPreparation();Native.stop();synchronized(lifecycle){closeSockets();currentNetwork=null;confirmed=false};val next=physicalNetwork()?.takeIf{it!=n};if(next!=null)scheduleNetwork(g,next)else phase("Ожидаем сеть · трафик VPN приостановлен")}}
   };callback=cb;cm.registerNetworkCallback(NetworkRequest.Builder().addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET).addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN).build(),cb)
   connectNetwork(g,network)
  }catch(e:Exception){if(generation.get()==g&&running){savePaths(false,safe(e));phase("Ошибка: ${safe(e)}");Native.cancelPreparation();Native.stop();terminalFailure();}}}
  return START_NOT_STICKY
 }
 private fun scheduleNetwork(g:Int,n:Network){if(!running||generation.get()!=g)return;Native.cancelPreparation();Native.stop();synchronized(lifecycle){closeSockets();currentNetwork=n;confirmed=false;deadline=SystemClock.elapsedRealtime()+60000};executor.execute{if(generation.get()==g)try{configure(n,g);connectNetwork(g,n)}catch(e:Exception){if(generation.get()==g){phase("Ошибка восстановления: ${safe(e)}");Native.cancelPreparation();Native.stop();terminalFailure()}}}}
 private fun connectNetwork(g:Int,n:Network,round:Int=0){checkRun(g);val s=snapshot?:return;val tunFd=tun?.fd?:-1;Native.stop();synchronized(lifecycle){closeSockets();currentNetwork=n};val identity=networkIdentity?:return;val options=if(force)JSONObject()else store.options(identity,activeProtocol)
  AppLog.record("Физическая сеть · netId=${n.networkHandle ushr 32}; MTU=${cm.getLinkProperties(n)?.mtu?:0}; Wi-Fi=${cm.getNetworkCapabilities(n)?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)==true}");if(tun!=null)setUnderlyingNetworks(arrayOf(n))
  phase("Проверяем туннель ${if(activeProtocol=="masque")"MASQUE HTTP/2"else"WireGuard"}")
  if(activeProtocol=="masque"){Native.startMasque(tunFd,s)}else{
   repeat(5){val sock=DatagramSocket(null);sockets.add(sock);SocketRoute.prepare({n.bindSocket(sock)},{protect(sock)});sock.bind(InetSocketAddress(0));descriptors.add(ParcelFileDescriptor.fromDatagramSocket(sock))}
   Native.start(tunFd,descriptors[0].fd,s,(options.optJSONArray("endpoints")?:org.json.JSONArray()).toString(),descriptors.drop(1).map{it.fd}.toIntArray())
  }
  var submittedTun=false;while(running&&generation.get()==g&&currentNetwork==n){checkRun(g);val state=Native.status();if(state.startsWith("WARP подготовлен без TUN")&&!submittedTun){synchronized(lifecycle){checkRun(g);check(currentNetwork==n);if(tun==null){tun=pendingBuilder?.establish()?:error("Android не разрешил VPN");setUnderlyingNetworks(arrayOf(n));routeReady=true;AppLog.record("Android TUN создан после двух проверок WARP");};check(Native.attachTun(currentRun,tun!!.fd)){"Не удалось передать TUN подготовленному сеансу"};submittedTun=true}};if(state.startsWith("Транспорт готов")){phase("Проверяем Android VPN: TCP, TLS, затем DNS");val vpn=awaitVpn(g);TunnelDns.start(currentRun,vpn);val before=JSONObject(Native.statistics());val result=RouteProbe.check(vpn,deadline,currentRun){running&&generation.get()==g};AppLog.record(result.detail);if(!result.ipv4&&round==0&&deadline-SystemClock.elapsedRealtime()>9500){AppLog.record("Повторная контрольная проверка в том же туннеле после отказа Android");Native.requestRecheck();val recheckEnd=SystemClock.elapsedRealtime()+9000;while(Native.recheckResult().isEmpty()&&SystemClock.elapsedRealtime()<recheckEnd){checkRun(g);Thread.sleep(100)};if(Native.recheckResult().isEmpty())AppLog.record("Повторная проверка: рабочий цикл не ответил за 9 с")};Native.packetTrace().lineSequence().filter{it.isNotBlank()}.forEach{val item=it.split("§",limit=2);val utc=item.firstOrNull()?.toLongOrNull();if(utc!=null&&item.size==2)AppLog.record(item[1],Instant.ofEpochMilli(utc))else AppLog.record(it)};AppLog.recordStats(Native.statistics());AppLog.record(TunnelDns.counts());val links=cm.getLinkProperties(vpn);AppLog.record("VPN DNS: серверов "+(links?.dnsServers?.size?:0)+", private DNS="+(links?.isPrivateDnsActive?:false));if(!result.ipv4&&round<2&&deadline-SystemClock.elapsedRealtime()>20000){Native.rejectCurrentRoute();phase("Android VPN не прошёл проверку; проверяем другой маршрут того же протокола · ${round+2}/3");Native.stop();closeSockets();connectNetwork(g,n,round+1);return};check(result.ipv4){result.detail};var after=JSONObject(Native.statistics());for(i in 0..20){if(after.optLong("tun_rx_packets")>before.optLong("tun_rx_packets")&&after.optLong("tun_tx_packets")>before.optLong("tun_tx_packets"))break;checkRun(g);Thread.sleep(100);after=JSONObject(Native.statistics())};check(ConnectionReadiness.confirmed(true,result.ipv4,after.optLong("run")==currentRun,after.optLong("tun_rx_packets")>before.optLong("tun_rx_packets"),after.optLong("tun_tx_packets")>before.optLong("tun_tx_packets"))){"HTTPS ответил, но обмен через текущий Android TUN не подтверждён"};synchronized(lifecycle){checkRun(g);check(Native.confirmAndroidRoute(currentRun,result.ipv6)){"Контекст Android VPN изменился"};confirmed=true;message="Подключён · Android VPN подтверждён";savePaths(true);phase(message)};watchHealth(g,n);return};if(state.startsWith("Ошибка")){savePaths(false,state);phase(state);Native.cancelPreparation();Native.stop();terminalFailure();return};Thread.sleep(100)}
 }
 private fun terminalFailure(){synchronized(lifecycle){confirmed=false;running=false;routeReady=false;generation.incrementAndGet();callback?.let{runCatching{cm.unregisterNetworkCallback(it)}};callback=null;closeSockets();tun?.close();tun=null;pendingBuilder=null;snapshot=null;activeApps=emptySet();stopForeground(STOP_FOREGROUND_REMOVE);stopSelf()}}
 private fun physicalNetwork():Network?=PhysicalNetwork.choose(cm)
 private fun awaitVpn(g:Int):Network{for(i in 0..30){checkRun(g);cm.allNetworks.firstOrNull{cm.getNetworkCapabilities(it)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN)==true}?.let{return it};Thread.sleep(100)};error("Android VPN network не опубликован")}
 private var recoveryUsed=false;private var lastHealthRx=0L;private var lastHealthTx=0L;private var unansweredSince=0L
 private fun watchHealth(g:Int,n:Network){timer.schedule({if(!running||generation.get()!=g||!confirmed||currentNetwork!=n)return@schedule;val state=Native.status();val c=runCatching{JSONObject(Native.statistics())}.getOrDefault(JSONObject());val now=SystemClock.elapsedRealtime();val rx=c.optLong("transport_tx_packets");val tx=c.optLong("transport_rx_packets");if(rx>lastHealthRx&&unansweredSince==0L)unansweredSince=now;if(tx>lastHealthTx)unansweredSince=0L;lastHealthRx=rx;lastHealthTx=tx;val activity=unansweredSince>0&&now-unansweredSince>20000;val failed=state.startsWith("Ошибка");if(failed||activity){executor.execute{if(generation.get()==g&&running){if(recoveryUsed){phase("Ошибка: рабочий маршрут потерян; повторите вручную");Native.cancelPreparation();Native.stop();terminalFailure()}else{recoveryUsed=true;confirmed=false;deadline=SystemClock.elapsedRealtime()+60000;phase("Восстанавливаем маршрут · один цикл до 60 с");try{Native.cancelPreparation();Native.stop();configure(n,g);connectNetwork(g,n)}catch(e:Exception){phase("Ошибка восстановления: "+safe(e));Native.cancelPreparation();Native.stop();terminalFailure()}}}}}else{AppLog.recordStats(c.toString());watchHealth(g,n)}},5,TimeUnit.SECONDS)}
 private fun safe(e:Exception):String{val msg=e.message?:(e.javaClass.simpleName);return LogSanitizer.clean(msg).take(240)}
 private fun foreground(){val manager=getSystemService(NotificationManager::class.java);manager.createNotificationChannel(NotificationChannel("vpn","VPN подключение",NotificationManager.IMPORTANCE_LOW));val stop=PendingIntent.getService(this,2,Intent(this,VortexVpnService::class.java).setAction("stop"),PendingIntent.FLAG_IMMUTABLE);val open=PendingIntent.getActivity(this,1,Intent(this,MainActivity::class.java),PendingIntent.FLAG_IMMUTABLE);val notification=Notification.Builder(this,"vpn").setSmallIcon(android.R.drawable.ic_lock_lock).setContentTitle("VortexPass").setContentText("WARP · состояние в приложении").setContentIntent(open).setOngoing(true).addAction(Notification.Action.Builder(null,"Отключить",stop).build()).build();if(Build.VERSION.SDK_INT>=34)startForeground(1,notification,ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)else startForeground(1,notification)}
 private fun shutdown(){synchronized(lifecycle){if(!running&&tun==null)return;running=false;confirmed=false;routeReady=false;generation.incrementAndGet();Native.cancelPreparation();callback?.let{runCatching{cm.unregisterNetworkCallback(it)}};callback=null;Native.stop();closeSockets();tun?.close();tun=null;snapshot=null;currentNetwork=null;activeApps=emptySet();message="Не подключён";AppLog.record("Отключено · обычный маршрут восстановлен");stopForeground(STOP_FOREGROUND_REMOVE);stopSelf()}}
 override fun onRevoke(){shutdown();super.onRevoke()}
 override fun onDestroy(){shutdown();instance=null;executor.shutdownNow();timer.shutdownNow();super.onDestroy()}
}







