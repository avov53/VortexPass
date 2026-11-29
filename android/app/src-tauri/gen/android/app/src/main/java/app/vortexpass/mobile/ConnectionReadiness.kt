package app.vortexpass.mobile
object ConnectionReadiness{
 fun confirmed(transport:Boolean,androidHttps:Boolean,sameAttempt:Boolean,tunOut:Boolean,tunIn:Boolean):Boolean=transport&&androidHttps&&sameAttempt&&tunOut&&tunIn
}
