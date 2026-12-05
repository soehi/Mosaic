package app.mosaic.tasks

import androidx.room.Room
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import app.mosaic.tasks.core.data.TaskRepository
import app.mosaic.tasks.core.data.TaskSortOrder
import app.mosaic.tasks.core.data.db.MosaicDatabase
import app.mosaic.tasks.core.data.db.TaskEntity
import app.mosaic.tasks.core.model.TaskScope
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Test
import org.junit.runner.RunWith

/**
 * 任务列表排序（ANDROID-TASK-SORT）验收：
 * - 默认按更新时间；三个分区（未完成/已完成/已归档）都采用选定排序；
 * - 标题排序用 String.compareTo(ignoreCase = true)，同标题按更新时间降序、再按 key 升序；
 * - 搜索保留当前排序；中英文混排按字典序；
 * - 排序只改投影顺序，不改变任务内容集合；
 * - 选择跨数据库重开（等价进程重启）持久化。
 */
@RunWith(AndroidJUnit4::class)
class TaskSortInstrumentedTest {

    private fun task(
        key: String,
        title: String,
        updatedAt: String,
        completed: Boolean = false,
        completedAt: String? = null,
        archivedAt: String? = null,
        notes: String = "",
    ): TaskEntity = TaskEntity(
        key = key,
        title = title,
        notes = notes,
        isCompleted = completed,
        archivedAtUtc = archivedAt,
        restoredAtUtc = null,
        completedAtUtc = completedAt,
        createdAtUtc = "2026-01-01T00:00:00Z",
        updatedAtUtc = updatedAt,
        revision = 1,
        serverRevision = 0,
        attachmentCount = 0,
        payloadJson = "{}",
        deleted = false,
        lastSyncedAtEpochMs = 0,
    )

    private fun openInMemory(): Pair<MosaicDatabase, TaskRepository> {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val db = Room.inMemoryDatabaseBuilder(context, MosaicDatabase::class.java)
            .allowMainThreadQueries()
            .build()
        return db to TaskRepository(db)
    }

    /** 覆盖三个分区、含中英文混排与同标题的样本。 */
    private suspend fun seed(db: MosaicDatabase) {
        db.taskDao().upsertAll(
            listOf(
                // 未完成：标题与更新时间排序结果不同。
                task("k1", "Charlie", "2026-02-01T00:00:00Z"),
                task("k2", "alpha", "2026-03-01T00:00:00Z"),
                task("k3", "Bravo", "2026-01-01T00:00:00Z"),
                task("k4", "alpha", "2026-04-01T00:00:00Z"),
                task("k5", "中文B", "2026-05-01T00:00:00Z"),
                task("k6", "中文A", "2026-02-15T00:00:00Z"),
                // 已完成：标题序 [c1,c3,c2]，更新时间序 [c3,c2,c1]。
                task("c1", "alpha", "2026-01-10T00:00:00Z", completed = true, completedAt = "2026-01-10T00:00:00Z"),
                task("c2", "zulu", "2026-02-10T00:00:00Z", completed = true, completedAt = "2026-02-10T00:00:00Z"),
                task("c3", "mike", "2026-03-10T00:00:00Z", completed = true, completedAt = "2026-03-10T00:00:00Z"),
                // 已归档：标题序 [a1,a2,a3]，更新时间序 [a3,a2,a1]。
                task("a1", "delta", "2026-01-05T00:00:00Z", archivedAt = "2026-01-06T00:00:00Z"),
                task("a2", "echo", "2026-02-05T00:00:00Z", archivedAt = "2026-02-06T00:00:00Z"),
                task("a3", "gamma", "2026-03-05T00:00:00Z", archivedAt = "2026-03-06T00:00:00Z"),
            ),
        )
    }

    private suspend fun keys(
        repository: TaskRepository,
        scope: TaskScope,
        order: TaskSortOrder,
        query: String = "",
    ): List<String> = repository.observeTasks(scope, query, order).first().map { it.key }

    @Test
    fun pendingScopeUsesUpdatedAndTitleOrders() = runBlocking {
        val (db, repository) = openInMemory()
        try {
            seed(db)

            // 按更新时间（默认）：updatedAtUtc 降序。
            assertEquals(
                listOf("k5", "k4", "k2", "k6", "k1", "k3"),
                keys(repository, TaskScope.PENDING, TaskSortOrder.UPDATED),
            )
            // 默认参数等价于 UPDATED。
            assertEquals(
                keys(repository, TaskScope.PENDING, TaskSortOrder.UPDATED),
                repository.observeTasks(TaskScope.PENDING, "").first().map { it.key },
            )
            // 按标题：ignoreCase 升序，同标题按更新时间降序（alpha: k4 新于 k2）。
            assertEquals(
                listOf("k4", "k2", "k3", "k1", "k6", "k5"),
                keys(repository, TaskScope.PENDING, TaskSortOrder.TITLE),
            )
        } finally {
            db.close()
        }
    }

    @Test
    fun completedAndArchivedScopesAlsoFollowSelectedOrder() = runBlocking {
        val (db, repository) = openInMemory()
        try {
            seed(db)

            assertEquals(
                listOf("c3", "c2", "c1"),
                keys(repository, TaskScope.COMPLETED, TaskSortOrder.UPDATED),
            )
            assertEquals(
                listOf("c1", "c3", "c2"),
                keys(repository, TaskScope.COMPLETED, TaskSortOrder.TITLE),
            )
            assertEquals(
                listOf("a3", "a2", "a1"),
                keys(repository, TaskScope.ARCHIVED, TaskSortOrder.UPDATED),
            )
            assertEquals(
                listOf("a1", "a2", "a3"),
                keys(repository, TaskScope.ARCHIVED, TaskSortOrder.TITLE),
            )
        } finally {
            db.close()
        }
    }

    @Test
    fun sortOrderDoesNotChangeTaskContentOnlyOrder() = runBlocking {
        val (db, repository) = openInMemory()
        try {
            seed(db)
            val updated = repository.observeTasks(TaskScope.PENDING, "", TaskSortOrder.UPDATED).first()
            val titled = repository.observeTasks(TaskScope.PENDING, "", TaskSortOrder.TITLE).first()
            // 仅顺序不同，内容集合（键、标题、备注）一致。
            assertEquals(updated.map { listOf(it.key, it.title, it.notes) }.toSet(),
                titled.map { listOf(it.key, it.title, it.notes) }.toSet())
        } finally {
            db.close()
        }
    }

    @Test
    fun searchPreservesCurrentOrder() = runBlocking {
        val (db, repository) = openInMemory()
        try {
            seed(db)
            // 搜索只命中两个同名 "alpha"，标题排序下按更新时间降序：k4 先于 k2。
            assertEquals(
                listOf("k4", "k2"),
                keys(repository, TaskScope.PENDING, TaskSortOrder.TITLE, query = "alpha"),
            )
            assertEquals(
                listOf("k4", "k2"),
                keys(repository, TaskScope.PENDING, TaskSortOrder.UPDATED, query = "alpha"),
            )
        } finally {
            db.close()
        }
    }

    @Test
    fun sameTitleSameUpdatedFallsBackToKeyAscending() = runBlocking {
        val (db, repository) = openInMemory()
        try {
            db.taskDao().upsertAll(
                listOf(
                    task("b", "Same", "2026-01-01T00:00:00Z"),
                    task("a", "Same", "2026-01-01T00:00:00Z"),
                    task("c", "Same", "2026-01-01T00:00:00Z"),
                ),
            )
            assertEquals(
                listOf("a", "b", "c"),
                keys(repository, TaskScope.PENDING, TaskSortOrder.TITLE),
            )
        } finally {
            db.close()
        }
    }

    @Test
    fun sortOrderPersistsAcrossDatabaseReopen() = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val name = "task-sort-pref-test.db"
        context.deleteDatabase(name)
        try {
            val first = Room.databaseBuilder(context, MosaicDatabase::class.java, name).build()
            val firstRepo = TaskRepository(first)
            // 首次：默认按更新时间。
            assertEquals(TaskSortOrder.UPDATED, firstRepo.loadSortOrder())
            firstRepo.saveSortOrder(TaskSortOrder.TITLE)
            first.close()

            // 重新打开（等价进程重启后从磁盘读取）。
            val second = Room.databaseBuilder(context, MosaicDatabase::class.java, name).build()
            val secondRepo = TaskRepository(second)
            assertEquals(TaskSortOrder.TITLE, secondRepo.loadSortOrder())
            assertFalse(secondRepo.loadSortOrder() == TaskSortOrder.UPDATED)
            second.close()
        } finally {
            context.deleteDatabase(name)
        }
    }
}
