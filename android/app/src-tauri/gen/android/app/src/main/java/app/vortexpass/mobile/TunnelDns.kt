package app.vortexpass.mobile
import android.net.Network
import android.os.SystemClock
import java.net.*
import java.io.*
import java.util.concurrent.*
import java.util.concurrent.atomic.AtomicInteger
import javax.net.ssl.*
object TunnelDns{
 private val jobs=ThreadPoolExecutor(2,2,10,TimeUnit.SECONDS,ArrayBlockingQueue<Runnable>(32)).apply{allowCoreThreadTimeOut(true)}
 private val active=ConcurrentHashMap.newKeySet<Socket>()
 @Volatile private var run=0L;@Volatile private var network:Network?=null
 private val completed=AtomicInteger(0);private val failed=AtomicInteger(0)
 @Synchronized fun start(id:Long,vpn:Network){stop();run=id;network=vpn;completed.set(0);failed.set(0)}
 @Synchronized fun stop(){run=0;network=null;jobs.queue.clear();active.forEach{runCatching{it.close()}};active.clear()}
 fun counts()="DNS HTTPS: ответов ${completed.get()}, ошибок ${failed.get()}, очередь ${jobs.queue.size}"
 @JvmStatic fun enqueue(id:Long,packet:ByteArray):Boolean{val n=network?:return false;if(id!=run)return false;return try{jobs.execute{if(id!=run)return@execute;val answer=try{val h=(packet[0].toInt()and 15)*4;val query=packet.copyOfRange(h+8,h+((packet[h+4].toInt()and 255)*256+(packet[h+5].toInt()and 255)));doh(n,query,id)}catch(_:Exception){failed.incrementAndGet();ByteArray(0)};if(id==run){if(answer.isNotEmpty())completed.incrementAndGet();Native.dnsReply(id,packet,answer)}};true}catch(_:RejectedExecutionException){false}}
 private fun doh(vpn:Network,query:ByteArray,id:Long):ByteArray{
  val raw=vpn.socketFactory.createSocket();active.add(raw)
  try{raw.soTimeout=4000;raw.connect(InetSocketAddress(InetAddress.getByAddress(byteArrayOf(1,1,1,1)),443),4000);check(id==run)
   val tls=(SSLSocketFactory.getDefault()as SSLSocketFactory).createSocket(raw,"cloudflare-dns.com",443,true)as SSLSocket
   tls.use{socket->socket.soTimeout=4000;val params=socket.sslParameters;params.endpointIdentificationAlgorithm="HTTPS";socket.sslParameters=params;socket.startHandshake();socket.outputStream.write(("POST /dns-query HTTP/1.1\r\nHost: cloudflare-dns.com\r\nContent-Type: application/dns-message\r\nAccept: application/dns-message\r\nContent-Length: "+query.size+"\r\nConnection: close\r\n\r\n").toByteArray());socket.outputStream.write(query);socket.outputStream.flush();val input=socket.inputStream;val header=ByteArrayOutputStream();while(header.size()<8192){val b=input.read();check(b>=0);header.write(b);if(header.size()>=4&&header.toString("ISO-8859-1").endsWith("\r\n\r\n"))break};check(header.size()<8192);val lines=header.toString("ISO-8859-1").split("\r\n");check(lines[0].startsWith("HTTP/1.1 200"));check(lines.any{it.lowercase().startsWith("content-type: application/dns-message")});val chunked=lines.any{it.lowercase().contains("transfer-encoding: chunked")};val out=ByteArrayOutputStream()
    if(chunked){while(true){val line=readLine(input);val size=line.substringBefore(';').trim().toInt(16);check(size>=0&&out.size()+size<=4096);if(size==0)break;copy(input,out,size);check(readLine(input).isEmpty())}}else{val len=lines.firstOrNull{it.lowercase().startsWith("content-length:")}?.substringAfter(':')?.trim()?.toInt();if(len!=null){check(len in 12..4096);copy(input,out,len)}else{val b=ByteArray(512);while(out.size()<=4096){val n=input.read(b);if(n<0)break;out.write(b,0,n)};check(out.size()<=4096)}}
    check(id==run);val answer=out.toByteArray();check(answer.size>=12&&answer[0]==query[0]&&answer[1]==query[1]);return answer
   }
  }finally{active.remove(raw);runCatching{raw.close()}}
 }
 private fun readLine(input:InputStream):String{val b=ByteArrayOutputStream();while(b.size()<128){val n=input.read();check(n>=0);if(n==10)return b.toString("US-ASCII").removeSuffix("\r");b.write(n)};error("HTTP line bound")}
 private fun copy(input:InputStream,out:ByteArrayOutputStream,count:Int){val b=ByteArray(512);var left=count;while(left>0){val n=input.read(b,0,minOf(left,b.size));check(n>0);out.write(b,0,n);left-=n}}
}
