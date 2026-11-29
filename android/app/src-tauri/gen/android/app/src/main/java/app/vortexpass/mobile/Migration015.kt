package app.vortexpass.mobile
import android.content.Context
import java.io.File
object Migration015{
 @Synchronized fun run(context:Context){val p=context.getSharedPreferences("migrations",Context.MODE_PRIVATE);if(p.getBoolean("without-qwen-015",false))return;var done=true;for(name in listOf("qwen3-0.6b-q8.gguf","qwen3-download.part")){val f=File(context.noBackupFilesDir,name);if(f.exists()&&!f.delete())done=false};context.getSharedPreferences("advisor",Context.MODE_PRIVATE).edit().clear().apply();if(done)p.edit().putBoolean("without-qwen-015",true).apply()}
}
