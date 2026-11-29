package app.vortexpass.mobile
import android.net.*
object PhysicalNetwork{
 fun choose(cm:ConnectivityManager):Network?=cm.allNetworks.filter{val c=cm.getNetworkCapabilities(it);c?.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)==true&&c.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)&&c.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)}.sortedBy{if(cm.getNetworkCapabilities(it)?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)==true)0 else 1}.firstOrNull()
}
