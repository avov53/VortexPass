package app.vortexpass.mobile
import java.security.MessageDigest
object NetworkIdentityPolicy{
 data class Key(val value:String,val persistent:Boolean)
 fun key(salt:String,kind:String,identity:String?,session:Long,alias:String):Key{val source=if(alias.isNotBlank())"manual:"+alias.trim().take(64)else identity?.takeIf{it.isNotBlank()}?.let{"$kind:$it"};val material=salt+":"+(source?:"session:$session");return Key(MessageDigest.getInstance("SHA-256").digest(material.toByteArray()).joinToString(""){"%02x".format(it)},source!=null)}
}
