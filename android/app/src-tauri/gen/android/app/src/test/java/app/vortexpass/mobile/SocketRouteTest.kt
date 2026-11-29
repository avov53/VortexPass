package app.vortexpass.mobile
import org.junit.Assert.*
import org.junit.Test
class SocketRouteTest {
 @Test fun bindPrecedesFinalProtection(){val calls=mutableListOf<String>();SocketRoute.prepare({calls.add("bind")},{calls.add("protect");true});assertEquals(listOf("bind","protect"),calls)}
 @Test fun failedProtectionBlocksConnect(){var failed=false;try{SocketRoute.prepare({},{false})}catch(e:IllegalStateException){failed=true};assertTrue(failed)}
 @Test fun bindFailureDoesNotPretendReady(){var protected=false;try{SocketRoute.prepare({error("bind")},{protected=true;true})}catch(e:IllegalStateException){};assertFalse(protected)}
}
