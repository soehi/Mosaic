package app.mosaic.tasks.core.data

import app.mosaic.tasks.core.wire.ReceiptItemDto
import org.junit.Assert.assertEquals
import org.junit.Test

class ConflictPlannerTest {
    @Test
    fun useServerAppliesServerVersion() {
        val current = ReceiptItemDto(kind = "task", key = "t1", serverRevision = 5)
        assertEquals(ConflictDecision.ApplyServer, ConflictPlanner.decide(true, current))
        assertEquals(ConflictDecision.ApplyServer, ConflictPlanner.decide(true, null))
    }

    @Test
    fun keepLocalRebasesOntoServerRevision() {
        val current = ReceiptItemDto(kind = "task", key = "t1", serverRevision = 12)
        val decision = ConflictPlanner.decide(false, current) as ConflictDecision.RebuildLocal
        assertEquals(12L, decision.baseServerRevision)
        assertEquals(false, decision.serverDeleted)
    }

    @Test
    fun keepLocalAfterServerDeleteRebuildsAsCreate() {
        val current = ReceiptItemDto(kind = "task", key = "t1", serverRevision = 7, deleted = true)
        val decision = ConflictPlanner.decide(false, current) as ConflictDecision.RebuildLocal
        assertEquals(7L, decision.baseServerRevision)
        assertEquals(true, decision.serverDeleted)
    }

    @Test
    fun missingCurrentFallsBackToZeroBaseline() {
        val decision = ConflictPlanner.decide(false, null) as ConflictDecision.RebuildLocal
        assertEquals(0L, decision.baseServerRevision)
    }
}
