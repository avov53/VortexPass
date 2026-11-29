package app.vortexpass.mobile
import android.content.Context
import android.util.AtomicFile
import java.io.File
import java.time.Instant
import org.json.JSONArray
import org.json.JSONObject
object AppLog {
 private var file:AtomicFile?=null
 private val entries=ArrayList<JSONObject>()
 @Synchronized fun init(context:Context){
  if(file!=null)return
  file=AtomicFile(File(context.noBackupFilesDir,"diagnostics.json"))
  runCatching{val data=file!!.readFully();if(data.size<=1048576){val array=JSONArray(data.toString(Charsets.UTF_8));for(i in maxOf(0,array.length()-1200) until array.length())entries.add(array.getJSONObject(i))}}
  record("VortexPass Android ${BuildConfig.VERSION_NAME} · WireGuard / MASQUE HTTP2 · scanner v1 · Android API ${android.os.Build.VERSION.SDK_INT}")
 }
 @Synchronized fun record(raw:String,at:Instant=Instant.now()){
  // Only our own fixed diagnostic events enter here, never request/response bodies.
  val message=LogSanitizer.clean(raw)
  entries.add(JSONObject().put("time",at.toString()).put("message",message))
  while(entries.size>1200)entries.removeAt(0)
  val f=file?:return
  runCatching{val stream=f.startWrite();try{stream.write(JSONArray(entries).toString().toByteArray());f.finishWrite(stream)}catch(e:Exception){f.failWrite(stream)}}
 }
 @Synchronized fun export():String=entries.sortedBy{runCatching{Instant.parse(it.optString("time"))}.getOrDefault(Instant.EPOCH)}.joinToString("\n"){"${LogTime.local(it.optString("time"))} · ${it.optString("message")}"}
 fun recordStats(raw:String){runCatching{val data=JSONObject(raw);val values=mutableMapOf<String,Any>();val keys=data.keys();while(keys.hasNext()){val k=keys.next();values[k]=data.get(k)};val lines=StatsLines.format(values);lines.forEachIndexed{i,row->record("TUN ${i+1}/${lines.size} · $row")}}.onFailure{record("Счётчики TUN: некорректный снимок")}}
 @Synchronized fun clear(){entries.clear();file?.delete();record("Журнал очищен пользователем")}
}



