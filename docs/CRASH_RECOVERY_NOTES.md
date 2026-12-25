# Crash Recovery & Durability Test Notes

Test projects:
- `tests/PicoDB.CrashRecovery/` (xUnit 2.9.3, net10.0, `TreatWarningsAsErrors=true`)
- `tests/PicoDB.CrashRecovery.Child/` (child console process spawned by tests for `SIGKILL` and multi-process `SharedEngine` tests; binaries are copied to the test output directory)

Run:
```bash
dotnet test tests/PicoDB.CrashRecovery/PicoDB.CrashRecovery.csproj -c Release
```

Verified stable on macOS (Darwin arm64, .NET SDK 10.0.404): **22 passed / 0 failed** in Release after the R3 fixes (16 before).

## Test coverage (22 cases)

1. **WAL durability & reopen** (`WalDurabilityTests.cs`)
   - `CommittedAndRolledBackTransactions_SurviveNormalCloseAndReopen_ExactCountAndContent`: 6 committed batches, rolled-back inserts/updates/deletes, duplicate-key abort inside an explicit transaction, subsequent committed updates/inserts; verified field-by-field across two reopens.
   - `LogFile_ExistsDuringActiveTransaction_AndCheckpointPersistsWalIntoDataFile`: `<name>-log.db` exists during active transactions, becomes non-empty after commit, `db.Checkpoint()` copies pages to the data file and truncates the log to 0 bytes.
   - `Checkpoint_PersistsCommittedWalPages_AndDeletesEmptyLogOnClose`: empty log file is deleted on clean close; data remains intact.

2. **`kill -9` crash recovery without graceful dispose** (`ProcessCrashTests.cs` + `CrashRecovery.Child`)
   - `Kill9_WithActiveUncommittedTransaction_RecoversCommittedDataAndDropsUncommittedData`: child commits 400 docs (~1.5 KB payload each) in 25-doc batches plus committed baseline updates on docs 1..10, opens an uncommitted transaction (150 new inserts + tainting updates to docs 1..10), signals READY, and is killed with `/bin/kill -9`. Parent reopens `PicoDatabase` and asserts all 400 committed docs, exact committed baseline updates, zero uncommitted docs/taints, then runs new rollback/commit transactions and `Checkpoint()`, and reopens again.
   - `Kill9_AfterManyCommittedTransactions_RestoresAllCommittedAcrossWalAndDataFile`: 2000 committed docs + 500 uncommitted docs, SIGKILL, exact recovery of all 2000 committed documents with byte-identical payloads.

3. **Disk write failure, transaction atomicity, corruption & rebuild** (`FailureAndRebuildTests.cs`)
   - `EngineBeginTransAndRollback_AreAtomicUnderMixedOperations`: `db.Engine.BeginTrans`/`Commit`/`Rollback` mixed insert/update/delete/audit across 20 rounds verified against an exact model in-session and after reopen.
   - `ConcurrentMixedTransactions_WithRollbacks_CommitAtomically`: 4 threads doing auto-transaction upserts on a shared collection plus explicit commit/rollback on per-worker collections; verified exact counts after reopen.
   - `SimulatedDiskWriteFailure_DuringCommit_PreservesPreviouslyCommittedData`: `EngineSettings.DataStream`/`LogStream` with a fault-injecting `Stream` wrapper throwing `IOException` during the second transaction's WAL write (works in Release where `#if DEBUG` hooks are compiled out). Reopen from WAL confirms only the first committed transaction survives.
   - `AutoRebuild_RecoversAllCommittedData_WhenInvalidDatafileStateFlagIsSet`: sets header byte `191` (`HeaderPage.P_INVALID_DATAFILE_STATE`) to `1` on a copied DB and opens with `AutoRebuild = true`. All 500 records and indexes recover; DB stays writable.
   - `TornTrailingWalTail_IsCroppedOnRecovery_WhileConfirmedTransactionsSurvive`: appends 3000 torn bytes to an un-checkpointed WAL; `FileStreamFactory.GetLength()` crops the partial trailing page and all 80 committed docs survive.
   - `ExplicitRebuild_PreservesRemainingData_AndCreatesBackup_AndEngineStaysUsable`: 1000 docs with 500 committed deletions -> `Rebuild()` preserves the 500 live docs, creates a `-backup` file, and keeps the same engine instance usable for further transactions.

4. **Concurrency & multi-process** (`ConcurrencyTests.cs`, `ProcessCrashTests.cs`)
   - `SingleWriter_MultipleReaders_ConcurrentOnSameInstance_NoCorruptionOrLostWrites` (`readerCount: 4` and `8`): 1 writer commits 2000 documents in batches of 20 while 4/8 reader threads concurrently issue `FindById`, `Count`, and indexed/range queries; every read is checked for consistency and no lost writes after reopen. (`PicoBsonCollection.Count()` is also called under concurrency and passes after the `BsonFunctionTable` fix.)
   - `SharedEngine_MultiProcessConcurrentInserts_ProduceNoLostWritesOrCorruption`: **3 separate child processes** using `new SharedEngine(new EngineSettings { Filename = ... })` concurrently insert 150 documents each on macOS (named mutex `Global\<sha1>.Mutex` works on Darwin). All 451 rows (including seed) are present with exact values, zero lost writes or corruption.

5. **Generated `[Entity]` POCO converter** (`EntityTransactionTests.cs`)
   - `GeneratedEntityConverter_InsertUpdateUpsertDeleteMany_WithCommitAndRollback`: `[Entity]`/`[Id]`/`[Ignore]`/`[Index]` POCO with decimal, enum, `List<string>`, nested object, `DateTime`; Insert/Update/Upsert/DeleteMany inside committed and rolled-back transactions verified in-session and after reopen.
   - `InsertBulk_WithFailureInsideBatch_RollsBackPartialBatchAndKeepsExistingRows`: `InsertBulk` batches inside an outer transaction roll back completely on a duplicate-key failure mid-batch.

## Known upstream LiteDB v5.0.21 behaviors (verified identical against NuGet `LiteDB 5.0.21`)

These were reproduced side-by-side in `/tmp` scratch harnesses against both NuGet `LiteDB 5.0.21` (`global::LiteDB.LiteDatabase`) and `PicoDB` with identical outcomes, so they are **upstream LiteDB v5 semantics/limitations, not fork regressions**:

1. **Per-thread explicit transactions**: `BeginTrans()` binds the transaction to the current managed thread (`TransactionMonitor._slot` ThreadLocal, `src/PicoDB/Engine/Services/TransactionMonitor.cs:47-105`). A `Rollback()` from another thread or a `BeginTrans()` on a thread-pool continuation that differs from the original thread will not commit/roll back the original transaction. All multi-operation explicit transaction tests therefore run synchronous operations on a single thread.
2. **Exception inside an explicit transaction rolls back the whole transaction**: in `AutoTransaction` (`src/PicoDB/Engine/Engine/Transaction.cs:84-97`), any exception thrown by `Insert`/`Update`/`Upsert`/`Delete` (e.g. duplicate `_id`) rolls back the active transaction and releases it **even if `BeginTrans()` opened it explicitly** (`ExplicitTransaction` flag is not checked). Consequently a subsequent `db.Rollback()` returns `false`. Verified identical in upstream 5.0.21 (`Rollback returned False`).
3. **Concurrent explicit commit/rollback on the same collection does not guarantee exact committed-row accounting**: 4 threads performing `BeginTrans` -> `Upsert` -> alternating `Commit`/`Rollback` on the same collection produced **264** rows instead of **268** (`4 × 67`), identically in upstream NuGet LiteDB 5.0.21 and in `PicoDB`. LiteDB's transaction model targets serialized write transactions per collection; concurrent threads sharing a collection should use auto-transactions or separate explicit-transaction collections. The test suite documents this and tests concurrent commit/rollback on per-thread collections + auto-transactions on a shared collection.
4. **WAL pages are persisted at Commit or Safepoint, not per insert**: during an uncommitted transaction that stays below `MaxTransactionSize`, dirty pages live in memory; the `-log` file exists on disk but stays empty until commit (or rollback's free-page `ReturnNewPages`). On `Commit()`, dirty pages are written to the WAL and the final page (header when collection/header changes, otherwise last dirty page) is marked `IsConfirmed = true` (`TransactionService.cs:165-220`).
5. **A Commit() that throws half-way leaves the engine in an unusable in-memory state (upstream latent bug, verified against NuGet LiteDB 5.0.21)**. Same scenario on both engines: 25 committed docs, then a transaction inserting docs 100..160 whose WAL write throws `IOException` (checked with `tests/PicoDB.Differential/FailedCommitDifferentialTests.cs`, which runs both engines side by side):
   - upstream: the failed transaction stays **`Active`** and the pages already written are published to the readable cache, so **later readers on the SAME OPEN connection see uncommitted data** (`Count()` went 25 → 86, `FindById(100)` returned a doc); a retried `Commit()` throws `LiteException: to enqueue page, page must be writable`; `Checkpoint()` throws `LockRecursionException`. Only the bytes on disk are consistent — a reopen yields the 25 committed docs.
   - PicoDB (v0.1.4, R3-R2) — the deliberate divergence: `TransactionService.Commit()` catches the failure and runs `RollbackFailedCommit()` (**restores the header savepoint → releases every page buffer the transactional snapshots still hold (state-tolerant: `ShareCounter == BUFFER_WRITABLE` → discard, `> 0` → `Release()`, `== 0` → nothing) → disposes the snapshots → `_state = Aborted`**) and rethrows. `PicoEngine.Commit()` then releases the monitor slot and calls `EngineState.Handle(ex)`: an `IOException` closes the engine (upstream policy), so the failed transaction is neither visible nor resumable and a reopen returns exactly the committed data; a non-IOException keeps the engine open, the uncommitted writes stay invisible, no page buffer leaks (`pagesInUse == 0` via `$database`), and the next transaction / `Checkpoint()` work normally.

## Fork bug found and fixed during testing

- **`BsonFunctionTable` unsynchronized lazy initialization race** (fork-specific, NOT in upstream reflection-based LiteDB):
  - Location: `src/PicoDB/Document/Expression/Ast/BsonFunctionTable.cs:11-24`.
  - Symptom: concurrent first-use of BSON expression methods (e.g. `PicoBsonCollection.Count()` which compiles `COUNT(*)`) threw `PicoException: Method 'COUNT' does not exist or contains invalid parameters` intermittently from multiple threads.
  - Cause: `EnsureInitialized()` set `_initialized = true` before running `InitializeMethods()` without any lock/memory barrier, so concurrent threads raced past the check and read a partially populated static `Dictionary<string, MethodDescriptor>` (plus unsynchronized concurrent writes to the same `Dictionary`).
  - Resolution: fixed by lead in `src/PicoDB` using static-constructor initialization with CLR memory barriers. Both `PicoBsonCollection.Count` and `PicoCollection<T>.Count` are exercised concurrently in this suite after the fix.

---

## v0.1.4 追加：Commit 失败路径与事务清理（R3-R2）

**故障语义（`TransactionService.cs`）**

| 阶段 | 处置 |
|---|---|
| `Commit()` → `PersistDirtyPages(true)` / `ConfirmTransaction` 抛异常 | `RollbackFailedCommit(headerSavepoint, ex)`：`_header.Restore(savepoint)`；逐快照归还页 buffer（脏页按 `ShareCounter` 分派：`-1`→`DiscardDirtyPages`、`>0`→`Release()`、`0`→忽略；干净页同理）；`snapshot.Dispose()`；`_state = Aborted`；随后**重抛**原异常。未确认的事务不会被 `WalIndexService` 收录，后续读者看不到任何未提交页；失败提交写进 WAL 但未确认的页在 reopen 时被 `RestoreIndex` 忽略，下次 checkpoint 丢弃 |
| `IOException` 从 `Commit()` 冒出（`PicoEngine.Commit()` 的 catch） | 释放 monitor 槽 → `EngineState.Handle(ex)` → 引擎 `Close(ex)`（上游既有策略），需要重开数据库；已提交数据完整 |
| 非 `IOException`（如封装 stream 抛 `InvalidOperationException`） | 引擎保持打开；未提交数据不可见（原子性断言）、`pagesInUse == 0`、下一事务与 `Checkpoint()` 正常 |
| 显式 `Dispose()` | 逐资源 best-effort（每快照 / 每 buffer 独立 `try/catch`，一个坏资源不会阻止其余资源释放），有错误时抛出 `AggregateException`（`TransactionMonitor.Dispose()` 也逐个事务 catch 后聚合抛出） |
| 终结器（`Dispose(false)`） | **只记日志、绝不抛**（GC 线程上抛异常会终止进程）；`_monitor.ReleaseTransaction(this)` 同样被保护 |

**本轮新增 / 加强的测试**

- `FailureAndRebuildTests.FailedCommit_RollsBack_LeavesUncommittedDataInvisible_And_ReleasesAllBuffers`：多页 + 改 header 的提交在第 3 个 WAL 页失败（非 IOException）→ 断言原子性（`Count()` 仍 40、100..160 查不到、新集合 `extra` 计数 0 且 `FindById` 为 null）、无泄漏（`$database.cache.pagesInUse == 0`、`writablePages == 0`）、引擎仍可用（新事务提交 + `Checkpoint()` + 重开读出 41 条且没有 100..160）。
- `FailureAndRebuildTests.FailedCommit_IOException_ClosesTheEngine_AndNoLeakIsLeftBehind`：IOException 路径 → 引擎关闭（`ObjectDisposedException`）、`Dispose()` 不抛、重开只有 25 条。
- `FailureAndRebuildTests.FailedCommit_ThenDisposeAndFinalize_DoesNotThrowOnCleanupPath`：保留（现在走的是已 `Aborted` 的事务，Dispose/终结器不再有可抛点）。
- `TransactionCleanupTests`（新文件，3 条）：显式 `Dispose()` 聚合上报（`ShareCounter` 被破坏的脏页 → `AggregateException`，二次 Dispose 幂等）；`Dispose(false)` 终结器路径不抛；坏快照只产生 1 个错误、其余快照仍被释放（per-resource best-effort）。
- `PicoDB.Differential/FailedCommitDifferentialTests.cs`（新文件，2 条）：同场景上游 vs PicoDB 差分，上游侧断言「未提交数据对后续读者可见」（锁定上游行为，若上游将来改变该测试会失败并提示更新本文档），PicoDB 侧断言相反行为。
- 既有的 `SimulatedDiskWriteFailure_DuringCommit_PreservesPreviouslyCommittedData`（IOException + 重开 25 条）继续通过。

**已知遗留（非本轮引入）**：失败提交里由该事务新分配的物理页（`_transPages.NewPages`）在 `RollbackFailedCommit` 之后到下次 checkpoint / 关闭期间仍被 `_header.LastPageID` 引用（header savepoint 只回到提交前的 `FreeEmptyPageList`/`LastPageID`）。尝试在失败路径调用 `ReturnNewPages()` 会把一页留在 readable 缓存使下一次 `Checkpoint()` 报 `must have no pages in use when call Clear() cache`，因此**没有**这么做；已确认对数据正确性、可见性、泄漏断言（`pagesInUse`、`writablePages`）无影响，后续可在 checkpoint 时统一回收。

## v0.1.1 追加：Facade 回归测试补强

审阅发现的 5 个 Facade 缺陷（详见 docs/REVIEW-2026-12-24.md）已修复并新增 `tests/PicoDB.Tests/FacadeRegressionTests.cs`（7 个用例，覆盖 FileStorage 删除后同 ID 重传、decimal/double/DateTime/Guid/ObjectId 谓词、PicoFind Count/Any 分页、PicoQuery.And/Or 参数隔离、DeleteMany(null)）。CrashRecovery 套件不受影响，仍 16/16 通过。
