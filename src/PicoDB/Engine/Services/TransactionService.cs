using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using static PicoDB.Constants;

namespace PicoDB.Engine
{
    /// <summary>
    /// Represent a single transaction service. Need a new instance for each transaction.
    /// You must run each transaction in a different thread - no 2 transaction in same thread (locks as per-thread)
    /// </summary>
    internal class TransactionService : IDisposable
    {
        // instances from Engine
        private readonly HeaderPage _header;
        private readonly LockService _locker;
        private readonly DiskService _disk;
        private readonly DiskReader _reader;
        private readonly WalIndexService _walIndex;
        private readonly TransactionMonitor _monitor;

        // transaction controls
        private readonly Dictionary<string, Snapshot> _snapshots = new Dictionary<string, Snapshot>(StringComparer.OrdinalIgnoreCase);
        private readonly TransactionPages _transPages = new TransactionPages();

        // transaction info
        private readonly int _threadID = Environment.CurrentManagedThreadId;
        private readonly uint _transactionID;
        private readonly DateTime _startTime;
        private LockMode _mode = LockMode.Read;
        private TransactionState _state = TransactionState.Active;

        // expose (as read only)
        public int ThreadID => _threadID;
        public uint TransactionID => _transactionID;
        public TransactionState State => _state;
        public LockMode Mode => _mode;
        public TransactionPages Pages => _transPages;
        public DateTime StartTime => _startTime;
        public IEnumerable<Snapshot> Snapshots => _snapshots.Values;
        public bool QueryOnly { get; }

        // get/set
        public int MaxTransactionSize { get; set; }

        /// <summary>
        /// Get/Set how many open cursor this transaction are running
        /// </summary>
        public List<CursorInfo> OpenCursors { get; } = new List<CursorInfo>();

        /// <summary>
        /// Get/Set if this transaction was opened by BeginTrans() method (not by AutoTransaction/Cursor)
        /// </summary>
        public bool ExplicitTransaction { get; set; } = false;

        public TransactionService(HeaderPage header, LockService locker, DiskService disk, WalIndexService walIndex, int maxTransactionSize, TransactionMonitor monitor, bool queryOnly)
        {
            // retain instances
            _header = header;
            _locker = locker;
            _disk = disk;
            _walIndex = walIndex;
            _monitor = monitor;

            this.QueryOnly = queryOnly;
            this.MaxTransactionSize = maxTransactionSize;

            // create new transactionID
            _transactionID = walIndex.NextTransactionID();
            _startTime = DateTime.UtcNow;
            _reader = _disk.GetReader();
        }

        /// <summary>
        /// Finalizer: Will be called once a thread is closed. The TransactionMonitor._slot releases the used TransactionService.
        /// </summary>
        ~TransactionService()
        {
            Dispose(false);
        }

        /// <summary>
        /// Create (or get from transaction-cache) snapshot and return
        /// </summary>
        public Snapshot CreateSnapshot(LockMode mode, string collection, bool addIfNotExists)
        {
            ENSURE(_state == TransactionState.Active, "transaction must be active to create new snapshot");

            Snapshot create() => new Snapshot(mode, collection, _header, _transactionID, _transPages, _locker, _walIndex, _reader, _disk, addIfNotExists);

            if (_snapshots.TryGetValue(collection, out var snapshot))
            {
                // if current snapshot are ReadOnly but request is about Write mode, dispose read and re-create new in WriteMode
                // or if a previous snapshot was opened with addIfNotExists=false
                if ((mode == LockMode.Write && snapshot.Mode == LockMode.Read) || (addIfNotExists && snapshot.CollectionPage == null))
                {
                    // dispose current read-only snapshot
                    snapshot.Dispose();

                    // must remove before try add again - create() method can throw lock exception
                    _snapshots.Remove(collection);

                    // create new snapshot with write mode
                    _snapshots[collection] = snapshot = create();
                }
            }
            else
            {
                // if not exits, let's create here
                _snapshots[collection] = snapshot = create();
            }

            // update transaction mode to write in first write snaphost request
            if (mode == LockMode.Write) _mode = LockMode.Write;

            return snapshot;
        }

        /// <summary>
        /// If current transaction contains too much pages, now is safe to remove clean pages from memory and flush to wal disk dirty pages
        /// </summary>
        public void Safepoint()
        {
            if (_state != TransactionState.Active) throw new PicoException(0, "This transaction are invalid state");

            if (_monitor.CheckSafepoint(this))
            {
                LOG($"safepoint flushing transaction pages: {_transPages.TransactionSize}", "TRANSACTION");

                // if any snapshot are writable, persist pages
                if (_mode == LockMode.Write)
                {
                    this.PersistDirtyPages(false);
                }

                // clear local pages in all snapshots (read/write snapshosts)
                foreach (var snapshot in _snapshots.Values)
                {
                    snapshot.Clear();
                }

                // there is no local pages in cache and all dirty pages are in log file
                _transPages.TransactionSize = 0;
            }
        }

        /// <summary>
        /// Persist all dirty in-memory pages (in all snapshots) and clear local pages list (even clean pages)
        /// </summary>
        private int PersistDirtyPages(bool commit)
        {
            var dirty = 0;

            // inner method to get all dirty pages
            IEnumerable<PageBuffer> source()
            {
                // get all dirty pages from all write snapshots
                // can include (or not) collection pages
                // update DirtyPagesLog inside transPage for all dirty pages was write on disk
                var pages = _snapshots.Values
                    .Where(x => x.Mode == LockMode.Write)
                    .SelectMany(x => x.GetWritablePages(true, commit));

                // mark last dirty page as confirmed only if there is no header change in commit
                var markLastAsConfirmed = commit && _transPages.HeaderChanged == false;

                // neet use "IsLast" method to get when loop are last item
                foreach (var page in pages.IsLast())
                {
                    // update page transactionID
                    page.Item.TransactionID = _transactionID;

                    // if last page, mask as confirm (only if a real commit and no header changes)
                    if (page.IsLast)
                    {
                        page.Item.IsConfirmed = markLastAsConfirmed;
                    }

                    // if current page is last deleted page, point this page to last free
                    if (_transPages.LastDeletedPageID == page.Item.PageID && commit)
                    {
                        ENSURE(_transPages.HeaderChanged, "must header be in lock");
                        ENSURE(page.Item.PageType == PageType.Empty, "must be marked as deleted page");

                        // join existing free list pages into new list of deleted pages
                        page.Item.NextPageID = _header.FreeEmptyPageList;

                        // and now, set header free list page to this new list
                        _header.FreeEmptyPageList = _transPages.FirstDeletedPageID;
                    }

                    var buffer = page.Item.UpdateBuffer();

                    // buffer position will be set at end of file (it´s always log file)
                    yield return buffer;

                    dirty++;

                    _transPages.DirtyPages[page.Item.PageID] = new PagePosition(page.Item.PageID, buffer.Position);
                }

                // in commit with header page change, last page will be header
                if (commit && _transPages.HeaderChanged)
                {
                    // update this confirm page with current transactionID
                    _header.TransactionID = _transactionID;

                    // this header page will be marked as confirmed page in log file
                    _header.IsConfirmed = true;

                    // invoke all header callbacks (new/drop collections)
                    _transPages.OnCommit(_header);

                    // clone header page
                    var buffer = _header.UpdateBuffer();
                    var clone = _disk.NewPage();

                    // mem copy from current header to new header clone
                    Buffer.BlockCopy(buffer.Array, buffer.Offset, clone.Array, clone.Offset, clone.Count);

                    // persist header in log file
                    yield return clone;
                }
            };

            // write all dirty pages, in sequence on log-file and store references into log pages on transPages
            // (works only for Write snapshots)
            var count = _disk.WriteLogDisk(source());

            // now, discard all clean pages (because those pages are writable and must be readable)
            // from write snapshots
            _disk.DiscardCleanPages(_snapshots.Values
                    .Where(x => x.Mode == LockMode.Write)
                    .SelectMany(x => x.GetWritablePages(false, commit))
                    .Select(x => x.Buffer));

            return count;
        }

        /// <summary>
        /// Write pages into disk and confirm transaction in wal-index. Returns true if any dirty page was updated
        /// After commit, all snapshot are closed
        /// </summary>
        public void Commit()
        {
            ENSURE(_state == TransactionState.Active, "transaction must be active to commit (current state: {0})", _state);

            LOG($"commit transaction ({_transPages.TransactionSize} pages)", "TRANSACTION");

            if (_mode == LockMode.Write || _transPages.HeaderChanged)
            {
                lock (_header)
                {
                    // R3-R2: a failure in the middle of the WAL write (IOException, ...) must not leave the
                    // transaction "Active" with pages already published to the readable cache - that is the
                    // state the old code handed to Dispose()/the finalizer. Keep a header save point so the
                    // in-memory header can be restored and roll back in a controlled way (see RollbackFailedCommit).
                    var headerSavepoint = _transPages.HeaderChanged ? _header.Savepoint() : null;

                    try
                    {
                        // persist all dirty page as commit mode (mark last page as IsConfirm)
                        var count = this.PersistDirtyPages(true);

                        // update wal-index (if any page was added into log disk)
                        if (count > 0)
                        {
                            _walIndex.ConfirmTransaction(_transactionID, _transPages.DirtyPages.Values);
                        }
                    }
                    catch (Exception ex)
                    {
                        this.RollbackFailedCommit(headerSavepoint, ex);

                        throw;
                    }
                }
            }

            // dispose all snapshots
            foreach (var snapshot in _snapshots.Values)
            {
                snapshot.Dispose();
            }

            _state = TransactionState.Committed;
        }

        /// <summary>
        /// R3-R2: controlled rollback of a transaction whose Commit() failed half-way (e.g. IOException while the
        /// WAL was being written). Never throws - it runs while the original failure is unwinding.
        /// Steps: restore the header save point, drop every page the transaction still holds, dispose the
        /// snapshots and mark the transaction Aborted so no later Commit()/Rollback() can resume it.
        /// Pages that were written to the WAL before the failure had not been confirmed in the WAL index, so
        /// readers cannot see them; they are ignored on reopen (RestoreIndex only confirms transactions with a
        /// confirmed page) and dropped at the next checkpoint. The transaction thus leaves no half-committed state.
        /// </summary>
        private void RollbackFailedCommit(PageBuffer headerSavepoint, Exception cause)
        {
            LOG(cause.Message, "TRANSACTION");

            if (headerSavepoint != null)
            {
                try
                {
                    // must revert all header content if any error occurs during commit
                    _header.Restore(headerSavepoint);
                }
                catch (Exception ex)
                {
                    LOG(ex.Message, "TRANSACTION");
                }
            }

            foreach (var snapshot in _snapshots.Values)
            {
                try
                {
                    ReleaseSnapshotBuffers(snapshot, ex => LOG(ex.Message, "TRANSACTION"));
                    snapshot.Dispose();
                }
                catch (Exception ex)
                {
                    LOG(ex.Message, "TRANSACTION");
                }
            }

            _snapshots.Clear();

            _state = TransactionState.Aborted;
        }

        /// <summary>
        /// R3-R2: give back every page buffer a write snapshot still holds, in a state-tolerant way.
        /// Normally a local page is writable (ShareCounter == BUFFER_WRITABLE) and is discarded. A page that
        /// DiskService.WriteLogDisk already published to the readable cache is no longer writable:
        ///   * ShareCounter 1  = the write failed before page.Release() inside WriteLogDisk -> release it;
        ///   * ShareCounter 0  = the write succeeded and already released -> nothing to do.
        /// Calling DiscardPage() on such a page would throw "discarded page must be writable", which is exactly
        /// the exception that used to escape from the finalizer thread.
        /// </summary>
        private void ReleaseSnapshotBuffers(Snapshot snapshot, Action<Exception> onError)
        {
            if (snapshot.Mode != LockMode.Write) return;

            foreach (var page in snapshot.GetWritablePages(true, true).ToList())
            {
                try { ReleasePublishedAware(page.Buffer); }
                catch (Exception ex) { onError(ex); }
            }

            foreach (var page in snapshot.GetWritablePages(false, true).ToList())
            {
                try
                {
                    if (page.Buffer.ShareCounter == BUFFER_WRITABLE)
                    {
                        _disk.DiscardCleanPages(new[] { page.Buffer });
                    }
                    else if (page.Buffer.ShareCounter > 0)
                    {
                        page.Buffer.Release();
                    }
                }
                catch (Exception ex) { onError(ex); }
            }
        }

        private void ReleasePublishedAware(PageBuffer page)
        {
            if (page.ShareCounter == BUFFER_WRITABLE)
            {
                _disk.DiscardDirtyPages(new[] { page });
            }
            else if (page.ShareCounter > 0)
            {
                page.Release();
            }
            // ShareCounter == 0: already unreferenced in the readable cache - nothing to release.
        }

        /// <summary>
        /// Rollback transaction operation - ignore all modified pages and return new pages into disk
        /// After rollback, all snapshot are closed
        /// </summary>
        public void Rollback()
        {
            ENSURE(_state == TransactionState.Active, "transaction must be active to rollback (current state: {0})", _state);

            LOG($"rollback transaction ({_transPages.TransactionSize} pages with {_transPages.NewPages.Count} returns)", "TRANSACTION");

            // if transaction contains new pages, must return to database in another transaction
            if (_transPages.NewPages.Count > 0)
            {
                this.ReturnNewPages();
            }

            // dispose all snapshots
            foreach (var snapshot in _snapshots.Values)
            {
                // but first, if writable, discard changes
                if (snapshot.Mode == LockMode.Write)
                {
                    // discard all dirty pages
                    _disk.DiscardDirtyPages(snapshot.GetWritablePages(true, true).Select(x => x.Buffer));

                    // discard all clean pages
                    _disk.DiscardCleanPages(snapshot.GetWritablePages(false, true).Select(x => x.Buffer));
                }

                // now, release pages
                snapshot.Dispose();
            }

            _state = TransactionState.Aborted;
        }

        /// <summary>
        /// Return added pages when occurs an rollback transaction (run this only in rollback). Create new transactionID and add into
        /// Log file all new pages as EmptyPage in a linked order - also, update SharedPage before store
        /// </summary>
        private void ReturnNewPages()
        {
            // create new transaction ID
            var transactionID = _walIndex.NextTransactionID();

            // now lock header to update LastTransactionID/FreePageList
            lock (_header)
            {
                // persist all empty pages into wal-file
                var pagePositions = new Dictionary<uint, PagePosition>();

                IEnumerable<PageBuffer> source()
                {
                    // create list of empty pages with forward link pointer
                    for (var i = 0; i < _transPages.NewPages.Count; i++)
                    {
                        var pageID = _transPages.NewPages[i];
                        var next = i < _transPages.NewPages.Count - 1 ? _transPages.NewPages[i + 1] : _header.FreeEmptyPageList;

                        var buffer = _disk.NewPage();

                        var page = new BasePage(buffer, pageID, PageType.Empty)
                        {
                            NextPageID = next,
                            TransactionID = transactionID
                        };

                        yield return page.UpdateBuffer();

                        // update wal
                        pagePositions[pageID] = new PagePosition(pageID, buffer.Position);
                    }

                    // update header page with my new transaction ID
                    _header.TransactionID = transactionID;
                    _header.FreeEmptyPageList = _transPages.NewPages[0];
                    _header.IsConfirmed = true;

                    // clone header buffer
                    var buf = _header.UpdateBuffer();
                    var clone = _disk.NewPage();

                    Buffer.BlockCopy(buf.Array, buf.Offset, clone.Array, clone.Offset, clone.Count);

                    yield return clone;
                };

                // create a header save point before any change
                var safepoint = _header.Savepoint();

                try
                {
                    // write all pages (including new header)
                    _disk.WriteLogDisk(source());
                }
                catch
                {
                    // must revert all header content if any error occurs during header change
                    _header.Restore(safepoint);
                    throw;
                }

                // now confirm this transaction to wal
                _walIndex.ConfirmTransaction(transactionID, pagePositions.Values);
            }
        }

        /// <summary>
        /// Public implementation of Dispose pattern.
        /// </summary>
        public void Dispose()
        {
            this.Dispose(true);
            GC.SuppressFinalize(this);
        }

        // Protected implementation of Dispose pattern.
        protected virtual void Dispose(bool dispose)
        {
            if (_state == TransactionState.Disposed)
            {
                return;
            }

            ENSURE(_state != TransactionState.Disposed, "transaction must be active before call Done");

            // R3-R2: cleanup of a dying transaction is per-resource best-effort. A transaction whose Commit()
            // failed half-way used to keep pages that were already handed to the readable cache by
            // DiskService.WriteLogDisk (ShareCounter is no longer BUFFER_WRITABLE) - DiscardPage() then threw
            // "discarded page must be writable" from the finalizer thread and aborted the process. Each snapshot
            // and each buffer is now handled in its own try/catch so one broken resource never stops the rest
            // from being released (no buffer leak on the way out).
            var errors = new List<Exception>();

            if (_state == TransactionState.Active && _snapshots.Count > 0)
            {
                foreach (var snapshot in _snapshots.Values)
                {
                    try
                    {
                        ReleaseSnapshotBuffers(snapshot, ex => errors.Add(ex));

                        snapshot.Dispose();
                    }
                    catch (Exception ex)
                    {
                        errors.Add(ex);
                    }
                }
            }

            try
            {
                _reader.Dispose();
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }

            _state = TransactionState.Disposed;

            if (!dispose)
            {
                // Finalizer path: a throw here would become an unhandled exception on the GC thread and abort
                // the process, so failures are only logged. Explicit Dispose() reports them instead.
                try
                {
                    // Remove transaction monitor's dictionary
                    _monitor.ReleaseTransaction(this);
                }
                catch (Exception ex)
                {
                    LOG(ex.Message, "TRANSACTION");
                }

                return;
            }

            if (errors.Count > 0)
            {
                foreach (var ex in errors) LOG(ex.Message, "TRANSACTION");

                throw new AggregateException("Transaction cleanup failed for " + errors.Count + " resource(s); the transaction is disposed and the engine state should be checked.", errors);
            }
        }
    }
}
