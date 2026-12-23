using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB.AOT;
using LiteDB.AOT.Engine;
using Xunit;

namespace LiteDB.AOT.CrashRecovery
{
    public class ProcessCrashTests
    {
        private const string ChildDllName = "LiteDB.AOT.CrashRecovery.Child.dll";

        private static string ResolveDotnet()
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathEnv.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                var candidate = Path.Combine(dir, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
                if (File.Exists(candidate)) return candidate;
            }
            return "dotnet";
        }

        private static Process StartChild(params string[] args)
        {
            string childDll = Path.Combine(AppContext.BaseDirectory, ChildDllName);
            Assert.True(File.Exists(childDll), $"Child binary not found at {childDll}");

            var psi = new ProcessStartInfo
            {
                FileName = ResolveDotnet(),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            psi.Environment["DOTNET_NOLOGO"] = "1";
            psi.ArgumentList.Add(childDll);
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.Start();
            // Start draining stdout/stderr asynchronously to avoid pipe buffer deadlocks
            _ = process.StandardOutput.ReadToEndAsync();
            return process;
        }

        private static async Task<string> ReadStdErrAndExitAsync(Process process, int timeoutMs)
        {
            string stderr = await process.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(process);
                throw new Xunit.Sdk.XunitException("Child process timed out. stderr: " + stderr);
            }
            return stderr;
        }

        private static void TryKillProcess(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
            }
            catch
            {
                // best effort cleanup
            }
        }

        private static void KillWithSigKill(Process process)
        {
            Assert.False(process.HasExited, "Child process exited before we could SIGKILL it");

            if (!OperatingSystem.IsWindows())
            {
                var psi = new ProcessStartInfo("/bin/kill", "-9 " + process.Id)
                {
                    UseShellExecute = false,
                    RedirectStandardError = true
                };
                using var killer = Process.Start(psi)!;
                killer.WaitForExit(5000);
                if (killer.ExitCode != 0)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            else
            {
                process.Kill(entireProcessTree: true);
            }

            Assert.True(process.WaitForExit(15000), "SIGKILLed child process did not exit within 15s");
        }

        private static string ExpectedPayload(int id, int payloadBytes)
        {
            if (payloadBytes <= 0) return string.Empty;
            var chars = new char[payloadBytes];
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = (char)('a' + ((id + i) % 26));
            }
            return new string(chars);
        }

        [Fact]
        public async Task Kill9_WithActiveUncommittedTransaction_RecoversCommittedDataAndDropsUncommittedData()
        {
            using var scope = new TestDatabaseScope("kill9-wal");
            string readyFile = scope.GetArtifactPath("ready.signal");
            const int committed = 400;
            const int uncommitted = 150;
            const int payloadBytes = 1500; // force many pages / multiple transactions & pages in WAL

            var child = StartChild("crash-wal", scope.DbPath, committed.ToString(), uncommitted.ToString(), payloadBytes.ToString(), readyFile);
            try
            {
                var waitReady = Task.Run(async () =>
                {
                    while (!File.Exists(readyFile))
                    {
                        if (child.HasExited)
                        {
                            throw new Xunit.Sdk.XunitException($"Child exited prematurely with code {child.ExitCode}");
                        }
                        await Task.Delay(20);
                    }
                });
                await Task.WhenAny(waitReady, Task.Delay(30000));
                Assert.True(File.Exists(readyFile), "Child did not write READY within 30s");

                // Confirm WAL exists and is non-empty while uncommitted transaction is active
                string logFile = Path.Combine(scope.DirectoryPath, "test-log.db");
                Assert.True(File.Exists(logFile), "WAL log file must exist while child has uncommitted transaction");
                Assert.True(new FileInfo(logFile).Length > 0);

                KillWithSigKill(child);
            }
            finally
            {
                TryKillProcess(child);
                child.Dispose();
            }

            // Reopen in parent process and verify WAL recovery from ungraceful crash
            using (var db = new NanoDatabase(scope.DbPath))
            {
                var col = db.GetCollection("events");
                var docs = TestDatabaseScope.ReadByIntId(db.Engine, "events");

                Assert.Equal(committed, docs.Count);
                for (int i = 1; i <= committed; i++)
                {
                    Assert.True(docs.ContainsKey(i), $"Committed doc {i} missing after SIGKILL recovery");
                    Assert.Equal("committed", docs[i]["group"].AsString);
                    Assert.Equal(ExpectedPayload(i, payloadBytes), docs[i]["payload"].AsString);
                    if (i <= 10)
                    {
                        // baselineUpdate was committed; tainted=true was uncommitted
                        Assert.True(docs[i].ContainsKey("baselineUpdate") && docs[i]["baselineUpdate"].AsBoolean,
                            $"Committed baseline update to doc {i} lost");
                        Assert.False(docs[i].ContainsKey("tainted"), $"Uncommitted update to doc {i} leaked after crash");
                    }
                }

                // Prove WAL is still fully usable for new transactions, rollbacks and checkpoint after crash recovery
                Assert.True(db.BeginTrans());
                for (int i = 1; i <= 30; i++)
                {
                    col.Insert(new BsonDocument { ["_id"] = 10000 + i, ["group"] = "post-crash-rolled" });
                }
                Assert.True(db.Rollback());

                Assert.True(db.BeginTrans());
                var newDocs = Enumerable.Range(1, 50)
                    .Select(i => new BsonDocument
                    {
                        ["_id"] = 50000 + i,
                        ["group"] = "post-crash-committed",
                        ["seq"] = i
                    })
                    .ToList();
                Assert.Equal(50, col.Insert(newDocs));
                Assert.True(db.Commit());
                Assert.Equal(committed + 50, (int)col.Count());

                db.Checkpoint();
                Assert.Equal(committed + 50, (int)col.Count());
            }

            // Reopen once more after post-crash writes + checkpoint
            using (var verify = new NanoDatabase(scope.DbPath))
            {
                Assert.Equal(committed + 50, (int)verify.GetCollection("events").Count());
                Assert.Equal(50, (int)verify.GetCollection("events")
                    .Count(NanoQuery.From("$.group = @0", new BsonDocument { ["0"] = "post-crash-committed" })));
            }
        }

        [Fact]
        public async Task Kill9_AfterManyCommittedTransactions_RestoresAllCommittedAcrossWalAndDataFile()
        {
            using var scope = new TestDatabaseScope("kill9-many-tx");
            string readyFile = scope.GetArtifactPath("ready-many.signal");
            const int committed = 2000;
            const int uncommitted = 500;
            const int payloadBytes = 800;

            var child = StartChild("crash-wal", scope.DbPath, committed.ToString(), uncommitted.ToString(), payloadBytes.ToString(), readyFile);
            try
            {
                var start = DateTime.UtcNow;
                while (!File.Exists(readyFile))
                {
                    if ((DateTime.UtcNow - start).TotalSeconds > 60)
                    {
                        throw new Xunit.Sdk.XunitException("Timed out waiting for READY in multi-tx crash test");
                    }
                    await Task.Delay(25);
                }

                KillWithSigKill(child);
            }
            finally
            {
                TryKillProcess(child);
                child.Dispose();
            }

            using var db = new NanoDatabase(scope.DbPath);
            var map = TestDatabaseScope.ReadByIntId(db.Engine, "events");
            Assert.Equal(committed, map.Count);
            for (int i = 1; i <= committed; i++)
            {
                Assert.True(map.ContainsKey(i), $"Missing committed id {i}");
                Assert.Equal("committed", map[i]["group"].AsString);
                Assert.Equal(ExpectedPayload(i, payloadBytes), map[i]["payload"].AsString);
            }
        }

        [Fact]
        public async Task SharedEngine_MultiProcessConcurrentInserts_ProduceNoLostWritesOrCorruption()
        {
            using var scope = new TestDatabaseScope("shared-mp");
            const int workerCount = 3;
            const int opsPerWorker = 150;
            string startSignal = scope.GetArtifactPath("start.signal");

            // Seed database file once so all workers open an existing datafile
            using (var seed = new NanoDatabase(scope.DbPath))
            {
                seed.GetCollection("shared").Insert(new BsonDocument { ["_id"] = -1, ["seed"] = true });
            }

            var children = new List<Process>();
            try
            {
                for (int w = 0; w < workerCount; w++)
                {
                    children.Add(StartChild("shared-worker", scope.DbPath, w.ToString(), opsPerWorker.ToString(), startSignal));
                }

                // Give children time to construct SharedEngine and reach the start-signal spin loop
                await Task.Delay(1500);
                File.WriteAllText(startSignal, "GO");

                foreach (var child in children)
                {
                    string stderr = await ReadStdErrAndExitAsync(child, 60000);
                    Assert.True(child.ExitCode == 0, $"Shared worker exited with {child.ExitCode}: {stderr}");
                }
            }
            finally
            {
                foreach (var child in children)
                {
                    TryKillProcess(child);
                    child.Dispose();
                }
            }

            using var verify = new NanoDatabase(scope.DbPath);
            var all = TestDatabaseScope.ReadAllDocuments(verify.Engine, "shared");
            Assert.Equal(workerCount * opsPerWorker + 1, all.Count);

            foreach (int w in Enumerable.Range(0, workerCount))
            {
                for (int i = 0; i < opsPerWorker; i++)
                {
                    int expectedId = w * 100000 + i;
                    var match = all.FirstOrDefault(d => d["_id"].AsInt32 == expectedId);
                    Assert.NotNull(match);
                    Assert.Equal(w, match["worker"].AsInt32);
                    Assert.Equal(i, match["seq"].AsInt32);
                    Assert.Equal((long)i * 7L + w, match["value"].AsInt64);
                }
            }
        }

    }
}
