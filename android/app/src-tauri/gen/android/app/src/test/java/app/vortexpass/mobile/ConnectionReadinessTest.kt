package app.vortexpass.mobile
import org.junit.Test
import org.junit.Assert.*
class ConnectionReadinessTest{
 @Test fun internalHttpsIsNotAnAndroidVpnProof(){assertFalse(ConnectionReadiness.confirmed(true,true,true,false,false))}
 @Test fun oldAttemptAndOneWayTrafficNeverConfirm(){assertFalse(ConnectionReadiness.confirmed(true,true,false,true,true));assertFalse(ConnectionReadiness.confirmed(true,true,true,true,false))}
 @Test fun requiresCurrentBidirectionalAndroidProbe(){assertTrue(ConnectionReadiness.confirmed(true,true,true,true,true));assertFalse(ConnectionReadiness.confirmed(true,false,true,true,true))}
}
