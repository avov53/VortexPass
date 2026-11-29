package app.vortexpass.mobile
@androidx.annotation.Keep
object Native {
 init { System.loadLibrary("app_lib") }
 @JvmStatic external fun configure(run:Long,options:String,budget:Long)
 @JvmStatic external fun cancelPreparation()
 @JvmStatic external fun pathResult():String
 @JvmStatic fun markPostStarted(run:Long):Boolean=VortexVpnService.markPost(run)
 @JvmStatic fun appendLog(message:String){AppLog.record(message)}
 @JvmStatic fun protectConnectedSocket(fd:Int):Boolean=VortexVpnService.protectConnected(fd)
 @JvmStatic fun prepareSocket(fd:Int):Boolean=VortexVpnService.protectAndBind(fd)
 @JvmStatic external fun masqueIdentity():String
 @JvmStatic external fun enrollMasque(base:String,key:String):String
 @JvmStatic external fun startMasque(tun:Int,snapshot:String):String
 @JvmStatic external fun identity(): String
 @JvmStatic external fun register(key: String, time: String): String
 @JvmStatic external fun address(snapshot: String): String
 @JvmStatic external fun start(tun: Int, udp: Int, snapshot: String, cached: String, scanSockets: IntArray): String
 @JvmStatic external fun stop()
 @JvmStatic fun enqueueDns(run:Long,packet:ByteArray):Boolean=TunnelDns.enqueue(run,packet)
 @JvmStatic external fun dnsReply(run:Long,original:ByteArray,answer:ByteArray)
 @JvmStatic external fun rejectCurrentRoute()
 @JvmStatic external fun requestRecheck()
 @JvmStatic external fun recheckResult():String
 @JvmStatic external fun packetTrace():String
 @JvmStatic external fun enableDnsCheck(run:Long):Boolean
 @JvmStatic external fun confirmAndroidRoute(run:Long,ipv6:Boolean):Boolean
 @JvmStatic external fun attachTun(run:Long,fd:Int):Boolean
 @JvmStatic external fun statistics():String
 @JvmStatic external fun status(): String
 @JvmStatic external fun confirmedEndpoint():String
}





