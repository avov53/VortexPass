package app.vortexpass.mobile
/** Binding may alter Android/vendor socket marks. Protection must be the final preparation step. */
object SocketRoute {
 fun prepare(bind:()->Unit,protect:()->Boolean){bind();check(protect()){ "Android не подтвердил защиту внешнего сокета от VPN" }}
}
