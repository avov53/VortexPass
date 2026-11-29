package app.vortexpass.mobile
import org.junit.Assert.*
import org.junit.Test
class LogSanitizerTest {
 @Test fun credentialsAndSignedUrlsAreRemoved(){
  val input="Authorization: Bearer secretValue123"
  assertFalse(LogSanitizer.clean(input).contains("secretValue123"))
  assertFalse(LogSanitizer.clean("https://example.test/image?token=private123").contains("private123"))
  assertFalse(LogSanitizer.clean("private_key=secret123").contains("secret123"))
 }
 @Test fun opaqueKeyMaterialIsRemoved(){val key="A".repeat(43)+"=";assertFalse(LogSanitizer.clean("key $key").contains(key))}
 @Test fun endpointAndMeasurementRemainUseful(){val line="162.159.192.1:2408 · 77 ms · Timeout";assertEquals(line,LogSanitizer.clean(line))}
}
