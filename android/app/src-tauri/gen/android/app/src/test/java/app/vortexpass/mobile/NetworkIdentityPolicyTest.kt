package app.vortexpass.mobile
import org.junit.Test
import org.junit.Assert.*
class NetworkIdentityPolicyTest{
 @Test fun differentWifiNeverShareLocalGatewayKey(){val a=NetworkIdentityPolicy.key("salt","wifi","home",1,"");val b=NetworkIdentityPolicy.key("salt","wifi","office",1,"");assertNotEquals(a.value,b.value);assertTrue(a.persistent)}
 @Test fun missingIdentityNeverPretendsPersistent(){val a=NetworkIdentityPolicy.key("salt","wifi",null,1,"");val b=NetworkIdentityPolicy.key("salt","wifi",null,2,"");assertFalse(a.persistent);assertNotEquals(a.value,b.value)}
 @Test fun userAliasIsStableAcrossSessions(){val a=NetworkIdentityPolicy.key("salt","wifi",null,1,"Home");val b=NetworkIdentityPolicy.key("salt","wifi",null,99,"Home");assertTrue(a.persistent);assertEquals(a.value,b.value)}
 @Test fun installationSaltAndPrivacy(){val a=NetworkIdentityPolicy.key("one","wifi","secret-ssid",1,"");val b=NetworkIdentityPolicy.key("two","wifi","secret-ssid",1,"");assertNotEquals(a.value,b.value);assertEquals(64,a.value.length);assertFalse(a.value.contains("secret"))}
}
