package app.vortexpass.mobile
object LogSanitizer {
 fun clean(raw:String):String=raw
  .replace(Regex("(?i)(bearer\\s+\\S+|authorization[:=].*|private_key[:=].*|token[:=].*)"),"[скрыто]")
  .replace(Regex("https?://\\S+",RegexOption.IGNORE_CASE),"[URL скрыт]")
  .replace(Regex("[A-Za-z0-9_+/-]{40,}={0,2}"),"[скрыто]")
  .replace('\n',' ').replace('\r',' ').take(512)
}
