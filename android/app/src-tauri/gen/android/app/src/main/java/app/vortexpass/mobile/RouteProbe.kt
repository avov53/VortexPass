package app.vortexpass.mobile
import android.net.Network
import java.net.*
import java.util.concurrent.*
import javax.net.ssl.*
object RouteProbe{
 data class Result(val ipv4:Boolean,val ipv6:Boolean,val detail:String)
 fun check(vpn:Network,deadline:Long,run:Long,alive:()->Boolean):Result{
  check(alive());val ipControl=InetAddress.getByAddress(byteArrayOf(1,1,1,1));if(!trace(vpn,ipControl,minOf(deadline,android.os.SystemClock.elapsedRealtime()+6000),alive))return Result(false,false,"HTTPS по IP через Android VPN не подтверждён (до DNS)");AppLog.record("HTTPS по IP через Android VPN: warp=on подтверждён");check(Native.enableDnsCheck(run)){ "Контекст проверки DNS изменился" };val signal=android.os.CancellationSignal();val latch=CountDownLatch(1);val answer=java.util.concurrent.atomic.AtomicReference<List<InetAddress>>(emptyList())
  val end=minOf(deadline,android.os.SystemClock.elapsedRealtime()+8000)
  try{
   android.net.DnsResolver.getInstance().query(vpn,"one.one.one.one",android.net.DnsResolver.TYPE_A,(android.net.DnsResolver.FLAG_NO_CACHE_LOOKUP or android.net.DnsResolver.FLAG_NO_CACHE_STORE),java.util.concurrent.Executor{it.run()},signal,object:android.net.DnsResolver.Callback<List<InetAddress>>{
    override fun onAnswer(addresses:List<InetAddress>,rcode:Int){if(rcode!=0)AppLog.record("Android resolver: DNS RCODE "+rcode);if(rcode==0)answer.set(addresses);latch.countDown()}
    override fun onError(error:android.net.DnsResolver.DnsException){AppLog.record("Android resolver: код "+error.code);latch.countDown()}
   })
   while(!latch.await(50,TimeUnit.MILLISECONDS)&&alive()&&android.os.SystemClock.elapsedRealtime()<end){}
  }catch(e:Exception){AppLog.record("Android resolver: "+LogSanitizer.clean(e.javaClass.simpleName+": "+(e.message?:"")));return Result(false,false,"DNS внутри VPN не подтверждён")}finally{signal.cancel()}
  val addresses=answer.get();if(addresses.isEmpty())return Result(false,false,"DNS внутри VPN не подтверждён")
  check(alive());val v4=addresses.filterIsInstance<Inet4Address>();if(v4.isEmpty())return Result(false,false,"DNS VPN: нет A-записи")
  val a=v4.take(2).any{trace(vpn,it,deadline,alive)};if(!a)return Result(false,false,"DNS VPN работает; HTTPS через Android TUN не подтверждён")
  val v6=trace(vpn,InetAddress.getByName("2606:4700:4700::1111"),minOf(deadline,android.os.SystemClock.elapsedRealtime()+3000),alive)
  return Result(true,v6,if(v6)"DNS, IPv4/IPv6, TLS и warp=on через Android VPN подтверждены"else"DNS и IPv4 через Android VPN подтверждены; IPv6 не подтверждён, прямого резерва нет")
 }
 private fun trace(vpn:Network,ip:InetAddress,deadline:Long,alive:()->Boolean):Boolean{
  if(!alive())return false;val remaining=(deadline-android.os.SystemClock.elapsedRealtime()).coerceIn(1,6000).toInt();var stage="создание сокета";var plain:java.net.Socket?=null
  return try{plain=vpn.socketFactory.createSocket();stage="TCP";plain.soTimeout=remaining;plain.connect(InetSocketAddress(ip,443),remaining)
   stage="TLS";val tls=(SSLSocketFactory.getDefault() as SSLSocketFactory).createSocket(plain,"one.one.one.one",443,true) as SSLSocket
   tls.use{socket->socket.soTimeout=remaining;val params=socket.sslParameters;params.endpointIdentificationAlgorithm="HTTPS";socket.sslParameters=params;socket.startHandshake();stage="HTTP trace";check(alive());socket.outputStream.write("GET /cdn-cgi/trace HTTP/1.1\r\nHost: one.one.one.one\r\nConnection: close\r\n\r\n".toByteArray());val bytes=java.io.ByteArrayOutputStream();val b=ByteArray(2048);while(bytes.size()<32768&&alive()&&android.os.SystemClock.elapsedRealtime()<deadline){val n=socket.inputStream.read(b);if(n<0)break;bytes.write(b,0,n);val text=bytes.toString("UTF-8");if(text.startsWith("HTTP/1.1 200")&&Regex("(?m)^warp=on\\r?$").containsMatchIn(text))return true};false}
  }catch(e:Exception){if(alive())AppLog.record("Android VPN ${if(ip is Inet4Address)"IPv4"else"IPv6"} · $stage: "+LogSanitizer.clean(e.javaClass.simpleName+": "+(e.message?:"без подробностей")));false}finally{runCatching{plain?.close()}}
 }
}



