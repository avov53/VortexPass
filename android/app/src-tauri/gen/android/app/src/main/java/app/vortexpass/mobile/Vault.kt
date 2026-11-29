package app.vortexpass.mobile
import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.AtomicFile
import java.io.File
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec
class Vault(private val context: Context) {
 private fun key(): SecretKey {
  val store=KeyStore.getInstance("AndroidKeyStore").apply{load(null)}
  (store.getKey("vortexpass-registration",null) as? SecretKey)?.let{return it}
  return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES,"AndroidKeyStore").apply{
   init(KeyGenParameterSpec.Builder("vortexpass-registration",KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT).setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build())
  }.generateKey()
 }
 private fun file(name:String)=AtomicFile(File(context.noBackupFilesDir,"$name.enc"))
 fun read(name:String):String? {
  val f=file(name);if(!f.baseFile.exists())return null
  val bytes=f.readFully();require(bytes.size>=29)
  val c=Cipher.getInstance("AES/GCM/NoPadding");c.init(Cipher.DECRYPT_MODE,key(),GCMParameterSpec(128,bytes.copyOfRange(0,12)))
  return c.doFinal(bytes.copyOfRange(12,bytes.size)).toString(Charsets.UTF_8)
 }
 fun write(name:String,value:String){
  val c=Cipher.getInstance("AES/GCM/NoPadding");c.init(Cipher.ENCRYPT_MODE,key())
  val bytes=c.iv+c.doFinal(value.toByteArray(Charsets.UTF_8));val f=file(name);val stream=f.startWrite()
  try{stream.write(bytes);f.finishWrite(stream)}catch(e:Exception){f.failWrite(stream);throw e}
  check(read(name)==value)
 }
}
