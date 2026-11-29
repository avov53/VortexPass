package app.vortexpass.mobile
import org.junit.Test
import org.junit.Assert.*
import java.time.ZoneId
class LogTimeTest {
 @Test fun phoneTimezone(){assertEquals("2026-10-30 20:49:49.048 +03:00",LogTime.local("2026-10-30T17:49:49.048367Z",ZoneId.of("Europe/Moscow")))}
 @Test fun preservesLegacyInvalidTime(){assertEquals("unknown",LogTime.local("unknown"))}
 @Test fun changesDateAndHonorsZone(){assertEquals("2026-10-31 02:49:49.048 +09:00",LogTime.local("2026-10-30T17:49:49.048367Z",ZoneId.of("Asia/Tokyo")))}
}
