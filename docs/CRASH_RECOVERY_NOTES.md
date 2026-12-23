# Crash Recovery & Durability Test Notes

Test projects:
- `tests/LiteDB.AOT.CrashRecovery/` (xUnit 2.9.3, net10.0, `TreatWarningsAsErrors=true`)
- `tests/LiteDB.AOT.CrashRecovery.Child/` (child console process spawned by tests for `SIGKILL` and multi-process `SharedEngine` tests; binaries are copied to the test output directory)

Run:
```bash
dotnet test tests/LiteDB.AOT.CrashRecovery/LiteDB.AOT.CrashRecovery.csproj -c Release
```

Verified stable on macOS (Darwin arm64, .NET SDK 10.0.404): **16 passed / 0 failed** across repeated Release runs (~6.5s per run).

## Test coverage (16 cases)

1. **WAL durability & reopen** (`WalDurabilityTests.cs`)
   - `CommittedAndRolledBackTransactions_SurviveNormalCloseAndReopen_ExactCountAndContent`: 6 committed batches, rolled-back inserts/updates/deletes, duplicate-key abort inside an explicit transaction, subsequent committed updates/inserts; verified field-by-field across two reopens.
   - `LogFile_ExistsDuringActiveTransaction_AndCheckpointPersistsWalIntoDataFile`: `<name>-log.db` exists during active transactions, becomes non-empty after commit, `db.Checkpoint()` copies pages to the data file and truncates the log to 0 bytes.
   - `Checkpoint_PersistsCommittedWalPages_AndDeletesEmptyLogOnClose`: empty log file is deleted on clean close; data remains intact.

2. **`kill -9` crash recovery without graceful dispose** (`ProcessCrashTests.cs` + `CrashRecovery.Child`)
   - `Kill9_WithActiveUncommittedTransaction_RecoversCommittedDataAndDropsUncommittedData`: child commits 400 docs (~1.5 KB payload each) in 25-doc batches plus committed baseline updates on docs 1..10, opens an uncommitted transaction (150 new inserts + tainting updates to docs 1..10), signals READY, and is killed with `/bin/kill -9`. Parent reopens `NanoDatabase` and asserts all 400 committed docs, exact committed baseline updates, zero uncommitted docs/taints, then runs new rollback/commit transactions and `Checkpoint()`, and reopens again.
   - `Kill9_AfterManyCommittedTransactions_RestoresAllCommittedAcrossWalAndDataFile`: 2000 committed docs + 500 uncommitted docs, SIGKILL, exact recovery of all 2000 committed documents with byte-identical payloads.

3. **Disk write failure, transaction atomicity, corruption & rebuild** (`FailureAndRebuildTests.cs`)
   - `EngineBeginTransAndRollback_AreAtomicUnderMixedOperations`: `db.Engine.BeginTrans`/`Commit`/`Rollback` mixed insert/update/delete/audit across 20 rounds verified against an exact model in-session and after reopen.
   - `ConcurrentMixedTransactions_WithRollbacks_CommitAtomically`: 4 threads doing auto-transaction upserts on a shared collection plus explicit commit/rollback on per-worker collections; verified exact counts after reopen.
   - `SimulatedDiskWriteFailure_DuringCommit_PreservesPreviouslyCommittedData`: `EngineSettings.DataStream`/`LogStream` with a fault-injecting `Stream` wrapper throwing `IOException` during the second transaction's WAL write (works in Release where `#if DEBUG` hooks are compiled out). Reopen from WAL confirms only the first committed transaction survives.
   - `AutoRebuild_RecoversAllCommittedData_WhenInvalidDatafileStateFlagIsSet`: sets header byte `191` (`HeaderPage.P_INVALID_DATAFILE_STATE`) to `1` on a copied DB and opens with `AutoRebuild = true`. All 500 records and indexes recover; DB stays writable.
   - `TornTrailingWalTail_IsCroppedOnRecovery_WhileConfirmedTransactionsSurvive`: appends 3000 torn bytes to an un-checkpointed WAL; `FileStreamFactory.GetLength()` crops the partial trailing page and all 80 committed docs survive.
   - `ExplicitRebuild_PreservesRemainingData_AndCreatesBackup_AndEngineStaysUsable`: 1000 docs with 500 committed deletions -> `Rebuild()` preserves the 500 live docs, creates a `-backup` file, and keeps the same engine instance usable for further transactions.

4. **Concurrency & multi-process** (`ConcurrencyTests.cs`, `ProcessCrashTests.cs`)
   - `SingleWriter_MultipleReaders_ConcurrentOnSameInstance_NoCorruptionOrLostWrites` (`readerCount: 4` and `8`): 1 writer commits 2000 documents in batches of 20 while 4/8 reader threads concurrently issue `FindById`, `Count`, and indexed/range queries; every read is checked for consistency and no lost writes after reopen. (`NanoBsonCollection.Count()` is also called under concurrency and passes after the `BsonFunctionTable` fix.)
   - `SharedEngine_MultiProcessConcurrentInserts_ProduceNoLostWritesOrCorruption`: **3 separate child processes** using `new SharedEngine(new EngineSettings { Filename = ... })` concurrently insert 150 documents each on macOS (named mutex `Global\<sha1>.Mutex` works on Darwin). All 451 rows (including seed) are present with exact values, zero lost writes or corruption.

5. **Generated `[Entity]` POCO converter** (`EntityTransactionTests.cs`)
   - `GeneratedEntityConverter_InsertUpdateUpsertDeleteMany_WithCommitAndRollback`: `[Entity]`/`[Id]`/`[Ignore]`/`[Index]` POCO with decimal, enum, `List<string>`, nested object, `DateTime`; Insert/Update/Upsert/DeleteMany inside committed and rolled-back transactions verified in-session and after reopen.
   - `InsertBulk_WithFailureInsideBatch_RollsBackPartialBatchAndKeepsExistingRows`: `InsertBulk` batches inside an outer transaction roll back completely on a duplicate-key failure mid-batch.

## Known upstream LiteDB v5.0.21 behaviors (verified identical against NuGet `LiteDB 5.0.21`)

These were reproduced side-by-side in `/tmp` scratch harnesses against both NuGet `LiteDB 5.0.21` (`global::LiteDB.LiteDatabase`) and `LiteDB.AOT` with identical outcomes, so they are **upstream LiteDB v5 semantics/limitations, not fork regressions**:

1. **Per-thread explicit transactions**: `BeginTrans()` binds the transaction to the current managed thread (`TransactionMonitor._slot` ThreadLocal, `src/LiteDB.AOT/Engine/Services/TransactionMonitor.cs:47-105`). A `Rollback()` from another thread or a `BeginTrans()` on a thread-pool continuation that differs from the original thread will not commit/roll back the original transaction. All multi-operation explicit transaction tests therefore run synchronous operations on a single thread.
2. **Exception inside an explicit transaction rolls back the whole transaction**: in `AutoTransaction` (`src/LiteDB.AOT/Engine/Engine/Transaction.cs:84-97`), any exception thrown by `Insert`/`Update`/`Upsert`/`Delete` (e.g. duplicate `_id`) rolls back the active transaction and releases it **even if `BeginTrans()` opened it explicitly** (`ExplicitTransaction` flag is not checked). Consequently a subsequent `db.Rollback()` returns `false`. Verified identical in upstream 5.0.21 (`Rollback returned False`).
3. **Concurrent explicit commit/rollback on the same collection does not guarantee exact committed-row accounting**: 4 threads performing `BeginTrans` -> `Upsert` -> alternating `Commit`/`Rollback` on the same collection produced **264** rows instead of **268** (`4 × 67`), identically in upstream NuGet LiteDB 5.0.21 and in `LiteDB.AOT`. LiteDB's transaction model targets serialized write transactions per collection; concurrent threads sharing a collection should use auto-transactions or separate explicit-transaction collections. The test suite documents this and tests concurrent commit/rollback on per-thread collections + auto-transactions on a shared collection.
4. **WAL pages are persisted at Commit or Safepoint, not per insert**: during an uncommitted transaction that stays below `MaxTransactionSize`, dirty pages live in memory; the `-log` file exists on disk but stays empty until commit (or rollback's free-page `ReturnNewPages`). On `Commit()`, dirty pages are written to the WAL and the final page (header when collection/header changes, otherwise last dirty page) is marked `IsConfirmed = true` (`TransactionService.cs:165-220`).

## Fork bug found and fixed during testing

- **`BsonFunctionTable` unsynchronized lazy initialization race** (fork-specific, NOT in upstream reflection-based LiteDB):
  - Location: `src/LiteDB.AOT/Document/Expression/Ast/BsonFunctionTable.cs:11-24`.
  - Symptom: concurrent first-use of BSON expression methods (e.g. `NanoBsonCollection.Count()` which compiles `COUNT(*)`) threw `LiteException: Method 'COUNT' does not exist or contains invalid parameters` intermittently from multiple threads.
  - Cause: `EnsureInitialized()` set `_initialized = true` before running `InitializeMethods()` without any lock/memory barrier, so concurrent threads raced past the check and read a partially populated static `Dictionary<string, MethodDescriptor>` (plus unsynchronized concurrent writes to the same `Dictionary`).
  - Resolution: fixed by lead in `src/LiteDB.AOT` using static-constructor initialization with CLR memory barriers. Both `NanoBsonCollection.Count` and `NanoCollection<T>.Count` are exercised concurrently in this suite after the fix.

---

## v0.1.1 追加：Facade 回归测试补强

审阅发现的 5 个 Facade 缺陷（详见 docs/REVIEW-2026-12-24.md）已修复并新增 `tests/LiteDB.AOT.Tests/FacadeRegressionTests.cs`（7 个用例，覆盖 FileStorage 删除后同 ID 重传、decimal/double/DateTime/Guid/ObjectId 谓词、NanoFind Count/Any 分页、NanoQuery.And/Or 参数隔离、DeleteMany(null)）。CrashRecovery 套件不受影响，仍 16/16 通过。
