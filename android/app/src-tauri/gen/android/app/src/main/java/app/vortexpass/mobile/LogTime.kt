package app.vortexpass.mobile
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
object LogTime {
 private val format=DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm:ss.SSS XXX")
 fun local(utc:String,zone:ZoneId=ZoneId.systemDefault()):String=runCatching{format.format(Instant.parse(utc).atZone(zone))}.getOrDefault(utc)
}
