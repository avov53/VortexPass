package app.vortexpass.mobile
import org.junit.Test
import org.junit.Assert.*
class StatsLinesTest {
 @Test fun longSnapshotKeepsEveryCounterWithoutTruncation(){val values=(1..40).associate{"counter_$it" to it as Any};val lines=StatsLines.format(values);assertTrue(lines.size>1);assertTrue(lines.all{it.length<=350});val all=lines.joinToString("; ");values.forEach{(k,v)->assertTrue(all.contains("$k=$v"))}}
 @Test fun noStringSecretsOrInvalidKeyNames(){assertEquals(listOf("ready=true; run=123"),StatsLines.format(mapOf("token" to "PRIVATE","ready" to true,"run" to 123,"bad key" to 4)))}
}
