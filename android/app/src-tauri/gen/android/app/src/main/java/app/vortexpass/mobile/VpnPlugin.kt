package app.vortexpass.mobile
import android.app.Activity
import android.content.Intent
import android.content.ClipData
import android.content.ClipboardManager
import android.net.VpnService
import androidx.activity.result.ActivityResult
import app.tauri.annotation.*
import app.tauri.plugin.*
@InvokeArg class VpnPayload { var id:String="";var networkHint:String="";var networkName:String="";var retryRegistration:Boolean=false;var force:Boolean=false }
@InvokeArg class VpnArgs { var payload:VpnPayload?=null; var action:String="status"; var apps:Array<String> = emptyArray(); var accepted:Boolean=false; var protocol:String="wireguard" }
@TauriPlugin class VpnPlugin(private val activity:Activity):Plugin(activity){
 @Command fun execute(invoke:Invoke){
  AppLog.init(activity);Migration015.run(activity)
  val args=invoke.parseArgs(VpnArgs::class.java)
  when(args.action){
   "network_hint"->invoke.resolve(JSObject().put("status",NetworkStore(activity).hint(PhysicalNetwork.choose(activity.getSystemService(android.net.ConnectivityManager::class.java)))))
   "networks"->invoke.resolve(JSObject().put("status",NetworkStore(activity).list().toString()))
   "network_delete"->{NetworkStore(activity).clear(args.payload?.id?:"");invoke.resolve(JSObject().put("status","Запись удалена"))}
   "apps"->{
    val array=org.json.JSONArray()
    activity.packageManager.getInstalledApplications(0).filter{it.packageName!=activity.packageName}.sortedBy{activity.packageManager.getApplicationLabel(it).toString().lowercase()}.forEach{array.put(org.json.JSONObject().put("id",it.packageName).put("name",activity.packageManager.getApplicationLabel(it).toString()).put("system",(it.flags and android.content.pm.ApplicationInfo.FLAG_SYSTEM)!=0))}
    invoke.resolve(JSObject().put("status",array.toString()))
   }
   "transport_stats"->invoke.resolve(JSObject().put("status",Native.statistics()))
   "running"->invoke.resolve(JSObject().put("status",VortexVpnService.running.toString()))
   "logs"->invoke.resolve(JSObject().put("status",AppLog.export()))
   "copy_logs"->{val report=AppLog.export();activity.runOnUiThread{try{val clipboard=activity.getSystemService(ClipboardManager::class.java);clipboard.setPrimaryClip(ClipData.newPlainText("VortexPass diagnostics",report));check(clipboard.primaryClip?.getItemAt(0)?.text?.toString()==report){"Android не подтвердил запись в буфер обмена"};invoke.resolve(JSObject().put("status","Журнал скопирован"))}catch(e:Exception){invoke.reject("Не удалось скопировать журнал: "+LogSanitizer.clean(e.message?:e.javaClass.simpleName))}}}
   "share_logs"->{activity.startActivity(Intent.createChooser(Intent(Intent.ACTION_SEND).setType("text/plain").putExtra(Intent.EXTRA_SUBJECT,"VortexPass Android diagnostics").putExtra(Intent.EXTRA_TEXT,AppLog.export()),"Отправить журнал"));invoke.resolve(JSObject().put("status","Открыта отправка журнала"))}
   "clear_logs"->{AppLog.clear();invoke.resolve(JSObject().put("status","Журнал очищен"))}
   "status"->{val n=Native.status();val m=if(n.startsWith("Ошибка"))n else if(VortexVpnService.confirmed)VortexVpnService.message else if(VortexVpnService.message.startsWith("Ошибка"))VortexVpnService.message else if(VortexVpnService.running && n!="Не подключён")n else VortexVpnService.message;invoke.resolve(JSObject().put("status",m))}
   "disconnect"->{activity.startService(Intent(activity,VortexVpnService::class.java).setAction("stop"));invoke.resolve(JSObject().put("status","Отключаем"))}
   "connect"->{
    if(args.protocol !in setOf("wireguard","masque")){invoke.reject("Неизвестный протокол");return}
    if(VortexVpnService.running && (!VortexVpnService.routeReady || args.protocol!=VortexVpnService.activeProtocol || args.apps.toSet()!=VortexVpnService.activeApps)){invoke.reject("Сначала отключите VPN, затем повторите подключение с нужным списком приложений");return}
    if(!args.accepted||args.apps.any{it==activity.packageName}){invoke.reject("Примите условия Cloudflare");return}
    try{args.apps.forEach{activity.packageManager.getPackageInfo(it,0)}}catch(e:Exception){AppLog.record("Выбранное приложение не установлено");invoke.reject("Приложение из списка исключений больше не установлено");return}
    val request=VpnService.prepare(activity)
    if(request!=null)startActivityForResult(invoke,request,"vpnResult")else launch(invoke,args)
   }
   else->invoke.reject("Неизвестная команда")
  }
 }
 @ActivityCallback private fun vpnResult(invoke:Invoke,result:ActivityResult){if(result.resultCode==Activity.RESULT_OK)launch(invoke,invoke.parseArgs(VpnArgs::class.java))else{AppLog.record("Пользователь отклонил системное разрешение VPN");invoke.reject("Разрешение VPN отклонено")}}
 private fun launch(invoke:Invoke,args:VpnArgs){activity.startForegroundService(Intent(activity,VortexVpnService::class.java).putExtra("apps",args.apps).putExtra("accepted",args.accepted).putExtra("protocol",args.protocol).putExtra("networkName",args.payload?.networkName?:"").putExtra("networkHint",args.payload?.networkHint?:"").putExtra("retryRegistration",args.payload?.retryRegistration?:false).putExtra("force",args.payload?.force?:false));invoke.resolve(JSObject().put("status","Подготовка WARP"))}
}








