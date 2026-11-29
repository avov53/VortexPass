package app.vortexpass.mobile
import android.content.Context
import android.net.*
import android.net.wifi.WifiManager
import android.telephony.TelephonyManager
import org.json.*
import java.security.*
import android.util.AtomicFile
import java.io.File
class NetworkStore(private val context:Context){
 companion object{const val VERSION=3;private val lock=Any()}
 fun hint(n:Network?):String=if(n==null)"offline"else android.provider.Settings.Global.getInt(context.contentResolver,"boot_count",0).toString()+":"+n.networkHandle
 data class Identity(val id:String,val name:String,val persistent:Boolean)
 private fun salt():String{synchronized(lock){val vault=Vault(context);return vault.read("network-salt")?:ByteArray(32).also{SecureRandom().nextBytes(it)}.joinToString(""){"%02x".format(it)}.also{vault.write("network-salt",it)}}}
 fun identify(n:Network,label:String=""):Identity{val cm=context.getSystemService(ConnectivityManager::class.java);val caps=cm.getNetworkCapabilities(n);val wifi=caps?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)==true;val raw=if(label.isNotBlank())"manual:"+label.trim().take(64)else if(wifi){val info=(context.applicationContext.getSystemService(Context.WIFI_SERVICE)as WifiManager).connectionInfo;val ssid=runCatching{info.ssid}.getOrNull();val bssid=runCatching{info.bssid}.getOrNull();if(!ssid.isNullOrBlank()&&ssid!="<unknown ssid>"&&!bssid.isNullOrBlank()&&bssid!="02:00:00:00:00:00")"wifi:$ssid:$bssid" else null}else if(caps?.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)==true){val op=runCatching{context.getSystemService(TelephonyManager::class.java).networkOperator}.getOrNull();op?.takeIf{it.length>=5}?.let{"mobile:$it"}}else null;val key=NetworkIdentityPolicy.key(salt(),"android",raw,n.networkHandle,"");return Identity(key.value,if(label.isNotBlank())label.trim().take(64)else if(wifi)"Wi-Fi"else"Мобильная сеть",key.persistent)}
 private fun read():JSONArray=runCatching{JSONArray(Vault(context).read("networks-v2")?:"[]")}.getOrElse{AppLog.record("Кэш сетей повреждён; регистрации сохранены");JSONArray()}
 fun list():JSONArray=synchronized(lock){read()}
 fun clear(id:String){synchronized(lock){val rows=read();val out=JSONArray();for(i in 0 until rows.length())if(rows.getJSONObject(i).optString("id")!=id)out.put(rows.getJSONObject(i));Vault(context).write("networks-v2",out.toString())}}
 fun options(network:Identity,protocol:String):JSONObject=synchronized(lock){
  val rows=read();var current:JSONObject?=null;val others=mutableListOf<JSONObject>()
  for(i in 0 until rows.length()){val row=rows.optJSONObject(i)?:continue;val p=row.optJSONObject(protocol)?:continue;if(row.optString("id")==network.id)current=p else if(p.optLong("lastSuccess")>0)others.add(p)}
  val ordered=mutableListOf<JSONObject>();current?.let{ordered.add(it);val h=it.optJSONArray("history")?:JSONArray();for(i in 0 until minOf(2,h.length()))h.optJSONObject(i)?.let{p->ordered.add(p)}}
  others.maxByOrNull{it.optLong("lastSuccess")}?.let{ordered.add(it)}
  runCatching{val common=JSONArray(Vault(context).read("common-route-candidates")?:"[]");(0 until common.length()).mapNotNull{common.optJSONObject(it)}.firstOrNull{it.optString("protocol")==protocol}?.let{ordered.add(it)}}
  val endpoints=mutableListOf<String>();val api=mutableListOf<String>();val masque=mutableListOf<String>()
  for(p in ordered){val endpoint=p.optString("endpoint");if(endpoint.isNotBlank()&&!endpoints.contains(endpoint))endpoints.add(endpoint);val a=p.optString("api");if(a in listOf("direct","tcp-split","record-split")&&!api.contains(a))api.add(a);val m=p.optString("masque");if(m in listOf("direct","tcp-split","record-split")&&!masque.contains(m))masque.add(m)}
  val result=JSONObject();api.firstOrNull()?.let{result.put("api",it)};masque.firstOrNull()?.let{result.put("masque",it)}
  result.put("fallbacks",JSONArray((api.drop(1)+masque.drop(1)).distinct().take(3))).put("endpoints",JSONArray(endpoints.take(4)))
 }
 fun save(network:Identity,protocol:String,paths:JSONObject,endpoint:String?,success:Boolean,error:String=""){
  if(success){synchronized(lock){val candidate=JSONObject(paths.toString()).apply{remove("evidence");put("protocol",protocol);put("lastSuccess",System.currentTimeMillis());if(!endpoint.isNullOrBlank())put("endpoint",endpoint)};val prev=runCatching{JSONArray(Vault(context).read("common-route-candidates")?:"[]")}.getOrDefault(JSONArray());val out=JSONArray().put(candidate);for(i in 0 until minOf(2,prev.length()))out.put(prev.getJSONObject(i));Vault(context).write("common-route-candidates",out.toString())}}
  if(!network.persistent)return
  synchronized(lock){
   val rows=read();var row:JSONObject?=null;val out=JSONArray()
   for(i in 0 until rows.length()){
    val x=rows.getJSONObject(i)
    if(x.optString("id")==network.id)row=x else out.put(x)
   }
   val r=row?:JSONObject().put("id",network.id).put("name",network.name)
   val old=r.optJSONObject(protocol)?:JSONObject()
   if(success){
    if(old.optLong("lastSuccess")>0){val history=JSONArray();history.put(JSONObject(old.toString()).apply{remove("history");remove("evidence")});val previous=old.optJSONArray("history")?:JSONArray();for(i in 0 until minOf(1,previous.length()))history.put(previous.getJSONObject(i));old.put("history",history)}
    old.put("routeConfirmed",true)
    if(paths.opt("api") is String)old.put("api",paths.getString("api"))
    if(paths.opt("masque") is String)old.put("masque",paths.getString("masque"))
    if(!endpoint.isNullOrBlank())old.put("endpoint",endpoint)
    old.put("lastSuccess",System.currentTimeMillis()).put("version",VERSION)
   }else if(paths.opt("api") is String){
    old.put("api",paths.getString("api")).put("version",VERSION)
   }
   old.put("error",error.take(200)).put("evidence",paths.optJSONArray("evidence")?:JSONArray())
   r.put(protocol,old).put("updated",System.currentTimeMillis());out.put(r)
   val sorted=(0 until out.length()).map{out.getJSONObject(it)}.sortedByDescending{it.optLong("updated")}.take(50)
   Vault(context).write("networks-v2",JSONArray(sorted).toString())
  }
 }
}




