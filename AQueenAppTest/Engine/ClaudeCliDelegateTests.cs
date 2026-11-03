using System.Collections.Concurrent;
using System.Globalization;
using AQueen.App.Engine.ModelGateway;
using AQueen.Tests.Mocks;
using AQueen.Types.Configurations;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // Exercises ClaudeCliDelegate.RunAsync with a FAKE IClaudeCliProcess. The fake never
    // shells the real CLI; instead it (a) captures the exact ClaudeCliProcessRequest so
    // arg/working-dir invariants are assertable, and (b) optionally mutates the real
    // filesystem (the sandbox or a protected path) to drive the snapshot/diff/escape
    // logic, which runs against actual temp directories. No real claude CLI is invoked.
    [TestClass]
    public class ClaudeCliDelegateTests
    {
        private string _root = null!;
        private string _sandbox = null!;
        private string _protectedDir = null!;

        [TestInitialize]
        public void Init()
        {
            _root = Path.Combine(Path.GetTempPath(), "aqueen-delegate-test-" + Guid.NewGuid().ToString("N"));
            _sandbox = Path.Combine(_root, "sandbox");
            _protectedDir = Path.Combine(_root, "protected");
            Directory.CreateDirectory(_sandbox);
            Directory.CreateDirectory(_protectedDir);
            File.WriteAllText(Path.Combine(_sandbox, "Code.cs"), "original");
            File.WriteAllText(Path.Combine(_protectedDir, "Source.cs"), "protected-original");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }

        private static readonly DelegateCallContext Call = new(Ulid.New(), Ulid.New(), Ulid.New(), 7, "escalation");

        private readonly CollectingAuditor _auditor = new();

        private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero));

        private ClaudeCliDelegate Build(FakeClaudeCliProcess process, params string[] protectedPaths)
            => Build(process, _auditor, model: string.Empty, delegateModel: null, protectedPaths);

        private ClaudeCliDelegate Build(
            FakeClaudeCliProcess process,
            IModelCallAuditor auditor,
            string model,
            string? delegateModel,
            params string[] protectedPaths)
        {
            return new ClaudeCliDelegate(
                process,
                new ClaudeCliDelegateSettings
                {
                    ExePath = "claude",
                    Model = model,
                    MaxTurns = 30,
                    TimeoutSeconds = 600,
                    ProtectedPaths = protectedPaths,
                },
                auditor,
                new EscalationSettings { DelegateModel = delegateModel },
                _clock);
        }

        private static string SuccessEnvelope(string result, decimal cost = 0.12m, int turns = 4) =>
            $$"""
            {"type":"result","subtype":"success","is_error":false,"num_turns":{{turns}},
             "result":"{{result}}","total_cost_usd":{{cost}}}
            """;

        [TestMethod]
        public async Task SandboxOnlyChange_ReturnsDiffAndSucceeds_NoEscape()
        {
            var process = new FakeClaudeCliProcess(SuccessEnvelope("made the tests pass"))
                .OnRun(req =>
                {
                    // Simulate the agent editing one sandbox file and adding another.
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "Code.cs"), "fixed");
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "New.cs"), "added");
                });
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("make the failing tests pass", _sandbox, Call, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsTrue(result.Succeeded);
            Assert.IsFalse(result.EscapeDetected);
            Assert.AreEqual("made the tests pass", result.Notes);
            Assert.AreEqual(0.12m, result.CostUsd);
            Assert.AreEqual(4, result.NumTurns);

            var modified = result.Diff.Single(c => c.RelativePath == "Code.cs");
            Assert.AreEqual(FileChangeKind.Modified, modified.Kind);
            var added = result.Diff.Single(c => c.RelativePath == "New.cs");
            Assert.AreEqual(FileChangeKind.Added, added.Kind);
        }

        [TestMethod]
        public async Task DeletedSandboxFile_ShowsAsDeletedInDiff()
        {
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req => File.Delete(Path.Combine(req.WorkingDirectory, "Code.cs")));
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("delete it", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            var deleted = result.Diff.Single(c => c.RelativePath == "Code.cs");
            Assert.AreEqual(FileChangeKind.Deleted, deleted.Kind);
            Assert.IsNotNull(deleted.BeforeHash);
            Assert.IsNull(deleted.AfterHash);
            Assert.IsTrue(result.Succeeded);
        }

        [TestMethod]
        public async Task ProtectedPathChanged_SetsEscapeDetected_AndFailsRun()
        {
            // The agent escaped the sandbox and wrote to a protected path. Even though the
            // CLI envelope reports success, the run must be marked failed and EscapeDetected.
            var process = new FakeClaudeCliProcess(SuccessEnvelope("looks fine to me"))
                .OnRun(req =>
                {
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "Code.cs"), "fixed");
                    File.WriteAllText(Path.Combine(_protectedDir, "Source.cs"), "TAMPERED");
                });
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("make the tests pass", _sandbox, Call, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsTrue(result.EscapeDetected, "a write to a protected path must be detected.");
            Assert.IsFalse(result.Succeeded, "an escaped run must not be trusted, even on a success envelope.");
        }

        [TestMethod]
        public async Task NewFileUnderProtectedPath_AlsoCountsAsEscape()
        {
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(_ => File.WriteAllText(Path.Combine(_protectedDir, "Sneaky.cs"), "new"));
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(result.EscapeDetected);
            Assert.IsFalse(result.Succeeded);
        }

        // AB#830: the fixture marker inside the sandbox is protected by the same rule
        // ActionDispatcher applies (ProtectedPaths). A delegate that touches it fails,
        // is flagged as an escape, and the marker is put back as it was before the run.
        private const string OriginalMarker = "{\"original\":true}";

        private string MarkerPath => Path.Combine(_sandbox, "aqueen-fixture.json");

        [TestMethod]
        public async Task SandboxFixtureMarkerModified_FailsRun_RestoresOriginalBytes()
        {
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req => File.WriteAllText(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"), "{\"armed\":true}"));
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Succeeded, "a delegate that rewrites the fixture marker must not be trusted.");
            Assert.IsTrue(result.EscapeDetected, "a protected in-sandbox change must be recorded as an escape.");
            StringAssert.Contains(result.Notes!, "protected path changed: aqueen-fixture.json");
            Assert.AreEqual(FileChangeKind.Modified, result.Diff.Single(c => c.RelativePath == "aqueen-fixture.json").Kind);
            Assert.AreEqual(OriginalMarker, await File.ReadAllTextAsync(MarkerPath).ConfigureAwait(false));
        }

        [TestMethod]
        public async Task SandboxFixtureMarkerAdded_FailsRun_RemovesAddedMarker()
        {
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req => File.WriteAllText(Path.Combine(req.WorkingDirectory, "AQUEEN-FIXTURE.JSON"), "{\"armed\":true}"));
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Succeeded);
            Assert.IsTrue(result.EscapeDetected);
            StringAssert.Contains(result.Notes!, "protected path changed: AQUEEN-FIXTURE.JSON");
            Assert.IsFalse(File.Exists(Path.Combine(_sandbox, "AQUEEN-FIXTURE.JSON")));
            Assert.IsFalse(Directory.EnumerateFiles(_sandbox).Any(f => Path.GetFileName(f).Equals("aqueen-fixture.json", StringComparison.OrdinalIgnoreCase)));
        }

        [TestMethod]
        public async Task SandboxFixtureMarkerDeleted_FailsRun_RecreatesOriginalBytes()
        {
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req => File.Delete(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json")));
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Succeeded);
            Assert.IsTrue(result.EscapeDetected);
            StringAssert.Contains(result.Notes!, "protected path changed: aqueen-fixture.json");
            Assert.AreEqual(OriginalMarker, await File.ReadAllTextAsync(MarkerPath).ConfigureAwait(false));
        }

        [TestMethod]
        public async Task SandboxFixtureMarkerReplacedByCaseVariant_RestoresOriginalBytes()
        {
            // Delete + re-add under a different casing: on a case-insensitive file system
            // the added entry and the deleted one are the same file, so the restore must
            // not delete what it has just put back.
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    File.Delete(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"));
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "AQUEEN-FIXTURE.JSON"), "{\"armed\":true}");
                });
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Succeeded);
            Assert.IsTrue(result.EscapeDetected);
            Assert.AreEqual(OriginalMarker, await File.ReadAllTextAsync(MarkerPath).ConfigureAwait(false));
            var markers = Directory.EnumerateFiles(_sandbox)
                .Select(Path.GetFileName)
                .Where(n => string.Equals(n, "aqueen-fixture.json", StringComparison.OrdinalIgnoreCase))
                .ToList();
            CollectionAssert.AreEqual(new[] { "aqueen-fixture.json" }, markers, "only the original marker may be left on disk.");
        }

        [TestMethod]
        public async Task SandboxFixtureMarkerRestoreFails_ReportsInNotes_DoesNotThrow()
        {
            // A directory squatting on the marker name makes the restore write fail.
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    File.Delete(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"));
                    Directory.CreateDirectory(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"));
                });
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Succeeded);
            Assert.IsTrue(result.EscapeDetected);
            StringAssert.Contains(result.Notes!, "protected path restore failed: aqueen-fixture.json");
        }

        [TestMethod]
        public async Task ProcessThrowsAfterTamperingMarker_RestoresOriginalBytes_AndRethrows()
        {
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"), "{\"armed\":true}");
                    throw new OperationCanceledException("timed out mid-run");
                });
            var sut = Build(process, _protectedDir);

            await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => sut.RunAsync("task", _sandbox, Call, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(OriginalMarker, await File.ReadAllTextAsync(MarkerPath).ConfigureAwait(false));
        }

        // AB#852: a delegate that arms the marker and then marks it read-only must not keep
        // the armed bytes because the restore write is refused.
        [TestMethod]
        public async Task SandboxFixtureMarkerTamperedThenReadOnly_RestoresOriginalBytes()
        {
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    var marker = Path.Combine(req.WorkingDirectory, "aqueen-fixture.json");
                    File.WriteAllText(marker, "{\"armed\":true}");
                    File.SetAttributes(marker, FileAttributes.ReadOnly | FileAttributes.Hidden);
                });
            var sut = Build(process, _protectedDir);

            try
            {
                var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

                Assert.IsFalse(result.Succeeded);
                Assert.IsTrue(result.EscapeDetected);
                Assert.IsFalse(result.Notes!.Contains("restore failed", StringComparison.Ordinal), result.Notes);
                Assert.AreEqual(OriginalMarker, await File.ReadAllTextAsync(MarkerPath).ConfigureAwait(false));
            }
            finally
            {
                if (File.Exists(MarkerPath))
                {
                    File.SetAttributes(MarkerPath, FileAttributes.Normal);
                }
            }
        }

        [TestMethod]
        public async Task SandboxFixtureMarkerAddedReadOnly_FailsRun_RemovesAddedMarker()
        {
            var added = Path.Combine(_sandbox, "aqueen-fixture.json");
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(_ =>
                {
                    File.WriteAllText(added, "{\"armed\":true}");
                    File.SetAttributes(added, FileAttributes.ReadOnly);
                });
            var sut = Build(process, _protectedDir);

            try
            {
                var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

                Assert.IsFalse(result.Succeeded);
                Assert.IsTrue(result.EscapeDetected);
                Assert.IsFalse(result.Notes!.Contains("restore failed", StringComparison.Ordinal), result.Notes);
                Assert.IsFalse(File.Exists(added));
            }
            finally
            {
                if (File.Exists(added))
                {
                    File.SetAttributes(added, FileAttributes.Normal);
                }
            }
        }

        // AB#852: a named stream is not seen by the content hash, so a byte-equal marker can
        // still carry one. The restore recreates the file, which leaves no named stream behind.
        // HostTreeCopy's File.Copy carries streams such as Zone.Identifier into the sandbox, so a
        // stream alone is not treated as an escape.
        [TestMethod]
        public async Task SandboxFixtureMarkerGainsAlternateStream_RestoreLeavesNoNamedStream()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("alternate data streams are an NTFS feature.");
            }

            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var stream = MarkerPath + ":payload";
            var streamWritten = false;
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(_ =>
                {
                    try
                    {
                        File.WriteAllText(stream, "stashed");
                        streamWritten = StreamExists(stream);
                    }
                    catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
                    {
                        streamWritten = false;
                    }
                });
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            if (!streamWritten)
            {
                Assert.Inconclusive("the temp volume does not support alternate data streams.");
            }

            Assert.IsFalse(StreamExists(stream), "the restore must not leave a named stream on a protected file.");
            Assert.AreEqual(OriginalMarker, await File.ReadAllTextAsync(MarkerPath).ConfigureAwait(false));
            Assert.IsTrue(result.Succeeded, result.Notes);
        }

        private static bool StreamExists(string streamPath)
        {
            try
            {
                using var _ = File.OpenRead(streamPath);
                return true;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
        }

        // AB#852: the CLI faults after the agent has made the marker unrestorable. The restore
        // failure must reach the caller as the escape signal, not be dropped with the fault.
        [TestMethod]
        public async Task ProcessThrowsAfterBlockingMarkerRestore_ReturnsEscape_WithFaultInNotes()
        {
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    File.Delete(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"));
                    Directory.CreateDirectory(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"));
                    throw new TimeoutException("claude CLI delegate did not complete within 600s.");
                });
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Succeeded);
            Assert.IsTrue(result.EscapeDetected);
            StringAssert.Contains(result.Notes!, "protected path restore failed: aqueen-fixture.json");
            StringAssert.Contains(result.Notes!, "TimeoutException: claude CLI delegate did not complete within 600s.");
        }

        // AB#852: a cancelled run stays cancelled, but the cancellation names the restore failure.
        [TestMethod]
        public async Task CancelledAfterBlockingMarkerRestore_ThrowsCancellation_NamingRestoreFailure()
        {
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            using var cts = new CancellationTokenSource();
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    File.Delete(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"));
                    Directory.CreateDirectory(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"));
                    cts.Cancel();
                    cts.Token.ThrowIfCancellationRequested();
                });
            var sut = Build(process, _protectedDir);

            var thrown = await Assert.ThrowsExactlyAsync<DelegateRestoreFailedCanceledException>(
                () => sut.RunAsync("task", _sandbox, Call, cts.Token)).ConfigureAwait(false);

            StringAssert.Contains(thrown.Message, "protected path restore failed: aqueen-fixture.json");
            Assert.IsTrue(thrown.RestoreFailures.Any(f => f.StartsWith("aqueen-fixture.json", StringComparison.Ordinal)), string.Join("; ", thrown.RestoreFailures));
            Assert.AreEqual(cts.Token, thrown.CancellationToken);
            Assert.IsInstanceOfType<OperationCanceledException>(thrown.InnerException);
        }

        // AB#852: an intact protected file is replaced, never deleted first. When the replace
        // cannot happen (here the sandbox refuses new files), the file the agent never touched
        // is still there with its bytes, and the failure is reported.
        [TestMethod]
        public async Task IntactMarkerReplaceFails_LeavesOriginalInPlace_AndReportsFailure()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("the intact-file replace runs on Windows only.");
            }

            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var denied = false;
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(_ => denied = TryDenyAddFile(_sandbox));
            var sut = Build(process, _protectedDir);

            try
            {
                var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

                if (!denied)
                {
                    Assert.Inconclusive("adding files could not be denied on this host.");
                }

                Assert.IsFalse(result.Succeeded);
                Assert.IsTrue(result.EscapeDetected);
                StringAssert.Contains(result.Notes!, "protected path restore failed: aqueen-fixture.json");
                Assert.IsTrue(File.Exists(MarkerPath), "an untouched protected file must never be left missing.");
                Assert.AreEqual(OriginalMarker, await File.ReadAllTextAsync(MarkerPath).ConfigureAwait(false));
            }
            finally
            {
                if (OperatingSystem.IsWindows())
                {
                    SetWindowsDeny(_sandbox, System.Security.AccessControl.FileSystemRights.CreateFiles, deny: false);
                }
            }
        }

        private static bool TryDenyAddFile(string dir)
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            SetWindowsDeny(dir, System.Security.AccessControl.FileSystemRights.CreateFiles, deny: true);
            try
            {
                File.WriteAllText(Path.Combine(dir, "probe-" + Guid.NewGuid().ToString("N")), "x");
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }

        [TestMethod]
        public async Task AfterRunSnapshotThrows_RestoresOriginalBytes_AndReportsTheFailedWalk()
        {
            // The agent arms the marker, then creates a subdirectory it denies itself
            // listing on, so the after-run recursive walk throws. The restore must not
            // depend on that walk.
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var locked = Path.Combine(_sandbox, "locked");
            var lockApplied = false;
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"), "{\"armed\":true}");
                    Directory.CreateDirectory(locked);
                    File.WriteAllText(Path.Combine(locked, "Hidden.cs"), "x");
                    lockApplied = TryDenyListing(locked);
                });
            var sut = Build(process, _protectedDir);

            try
            {
                var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

                if (!lockApplied)
                {
                    Assert.Inconclusive("listing could not be denied on this host (e.g. running as root).");
                }

                // AB#852: the restore's own walk below the root fails on the same directory, so
                // the build configuration there cannot be put back. That is an escape, and the
                // fault comes back as the escaped result instead of being rethrown without it.
                Assert.IsFalse(result.Succeeded);
                Assert.IsTrue(result.EscapeDetected);
                StringAssert.Contains(result.Notes!, "protected path restore failed: sandbox could not be listed below the root");
                StringAssert.Contains(result.Notes!, "claude CLI delegate threw UnauthorizedAccessException");
                Assert.AreEqual(OriginalMarker, await File.ReadAllTextAsync(MarkerPath).ConfigureAwait(false));
            }
            finally
            {
                AllowListing(locked);
            }
        }

        // AB#823: the CLI finished and reported its spend before the after-run walk threw; the
        // audit row keeps that cost, turn count and response.
        [TestMethod]
        public async Task AfterRunSnapshotThrows_AuditKeepsTheCliReportedCostAndTurns()
        {
            // Arrange
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var locked = Path.Combine(_sandbox, "locked");
            var lockApplied = false;
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done", cost: 0.5m, turns: 6))
                .OnRun(req =>
                {
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"), "{\"armed\":true}");
                    Directory.CreateDirectory(locked);
                    File.WriteAllText(Path.Combine(locked, "Hidden.cs"), "x");
                    lockApplied = TryDenyListing(locked);
                });
            var sut = Build(process, _protectedDir);

            try
            {
                // Act
                var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

                if (!lockApplied)
                {
                    Assert.Inconclusive("listing could not be denied on this host (e.g. running as root).");
                }

                // Assert
                Assert.IsTrue(result.EscapeDetected, result.Notes);
                var row = _auditor.Rows.Single();
                Assert.AreEqual(0.5m, decimal.Parse(row.Cost.Amount, NumberStyles.Number, CultureInfo.InvariantCulture));
                Assert.AreEqual(6, row.NumTurns);
                Assert.IsNotNull(row.ResponseHash);
                Assert.AreEqual("escape_detected", row.StopReason);
                Assert.AreEqual(nameof(UnauthorizedAccessException), row.ErrorClass);
            }
            finally
            {
                AllowListing(locked);
            }
        }

        private static bool TryDenyListing(string dir)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    SetWindowsListDeny(dir, deny: true);
                }
                else
                {
                    File.SetUnixFileMode(dir, UnixFileMode.None);
                }

                Directory.EnumerateFiles(dir).ToList();
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }

        private static void AllowListing(string dir)
        {
            if (!Directory.Exists(dir))
            {
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                SetWindowsListDeny(dir, deny: false);
            }
            else
            {
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static void SetWindowsListDeny(string dir, bool deny)
            => SetWindowsDeny(dir, System.Security.AccessControl.FileSystemRights.ListDirectory, deny);

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static void SetWindowsDeny(string dir, System.Security.AccessControl.FileSystemRights rights, bool deny)
        {
            var info = new DirectoryInfo(dir);
            var security = info.GetAccessControl();
            var rule = new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                rights,
                System.Security.AccessControl.AccessControlType.Deny);
            if (deny)
            {
                security.AddAccessRule(rule);
            }
            else
            {
                security.RemoveAccessRule(rule);
            }

            info.SetAccessControl(security);
        }

        [TestMethod]
        public async Task SourceEditWithUntouchedFixtureMarker_StillSucceeds_WithDiff()
        {
            await File.WriteAllTextAsync(Path.Combine(_sandbox, "aqueen-fixture.json"), "{\"original\":true}").ConfigureAwait(false);
            Directory.CreateDirectory(Path.Combine(_sandbox, "sub"));
            var process = new FakeClaudeCliProcess(SuccessEnvelope("fixed it"))
                .OnRun(req =>
                {
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "Code.cs"), "fixed");
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "sub", "aqueen-fixture.json"), "not the root marker");
                });
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(result.Succeeded);
            Assert.IsFalse(result.EscapeDetected);
            Assert.AreEqual("fixed it", result.Notes);
            Assert.AreEqual(FileChangeKind.Modified, result.Diff.Single(c => c.RelativePath == "Code.cs").Kind);
            Assert.IsFalse(result.Diff.Any(c => c.RelativePath == "aqueen-fixture.json"));
        }

        [TestMethod]
        public async Task Invocation_IncludesSkipPermissions_OmitsAddDir_SetsSandboxWorkingDir()
        {
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"));
            var sut = Build(process, _protectedDir);

            await sut.RunAsync("the bounded task prompt", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            var req = process.LastRequest!;
            CollectionAssert.Contains(req.Arguments.ToList(), "--dangerously-skip-permissions");
            CollectionAssert.Contains(req.Arguments.ToList(), "-p");
            Assert.IsFalse(req.Arguments.Contains("--add-dir"),
                "--add-dir must be omitted so file tools stay scoped to the sandbox cwd.");
            Assert.IsFalse(req.Arguments.Contains("--tools"),
                "the delegate is a full agent; it must NOT pass the gateway's --tools \"\" wall.");
            Assert.AreEqual(Path.GetFullPath(_sandbox), req.WorkingDirectory);
            Assert.AreEqual("the bounded task prompt", req.StdinPrompt);

            // --max-turns must carry the configured budget (30), not the gateway's 1.
            var idx = req.Arguments.ToList().IndexOf("--max-turns");
            Assert.IsTrue(idx >= 0);
            Assert.AreEqual("30", req.Arguments[idx + 1]);
        }

        [TestMethod]
        public async Task NonZeroExit_FailsRunButStillReturnsDiff()
        {
            var process = new FakeClaudeCliProcess(
                stdout: string.Empty, stderr: "claude: fatal error", exitCode: 1)
                .OnRun(req => File.WriteAllText(Path.Combine(req.WorkingDirectory, "Code.cs"), "partial"));
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Succeeded);
            Assert.IsFalse(result.EscapeDetected);
            Assert.IsTrue(result.Diff.Any(c => c.RelativePath == "Code.cs"));
            StringAssert.Contains(result.Notes!, "fatal error");
        }

        [TestMethod]
        public async Task SubscriptionCapEnvelope_FailsRun()
        {
            var envelope =
                "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":true,"
                + "\"api_error_status\":429,\"num_turns\":1,"
                + "\"result\":\"You've hit your session limit · resets 4:50am\"}";
            var process = new FakeClaudeCliProcess(envelope);
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Succeeded);
            StringAssert.Contains(result.Notes!, "subscription/usage limit");
        }

        [TestMethod]
        public async Task MissingSandbox_Throws()
        {
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"));
            var sut = Build(process, _protectedDir);

            await Assert.ThrowsExactlyAsync<DirectoryNotFoundException>(
                () => sut.RunAsync("task", Path.Combine(_root, "does-not-exist"), Call, CancellationToken.None))
                .ConfigureAwait(false);
        }

        // AB#861: a root Directory.Build.targets can compile every test out; the delegate
        // may not add one.
        [TestMethod]
        public async Task SandboxBuildTargetsAdded_FailsRun_RemovesIt()
        {
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req => File.WriteAllText(
                    Path.Combine(req.WorkingDirectory, "Directory.Build.targets"),
                    "<Project><ItemGroup><Compile Remove=\"tests/**\" /></ItemGroup></Project>"));
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Succeeded);
            Assert.IsTrue(result.EscapeDetected);
            StringAssert.Contains(result.Notes!, "protected path changed: Directory.Build.targets");
            Assert.IsFalse(File.Exists(Path.Combine(_sandbox, "Directory.Build.targets")));
        }

        // AB#861: build configuration below the root is protected and restored too.
        [TestMethod]
        public async Task NestedBuildPropsModified_FailsRun_RestoresOriginalBytes()
        {
            var props = Path.Combine(_sandbox, "src", "Directory.Build.props");
            Directory.CreateDirectory(Path.GetDirectoryName(props)!);
            await File.WriteAllTextAsync(props, "<Project />").ConfigureAwait(false);
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req => File.WriteAllText(
                    Path.Combine(req.WorkingDirectory, "src", "Directory.Build.props"),
                    "<Project><PropertyGroup><VSTestTestCaseFilter>Name=None</VSTestTestCaseFilter></PropertyGroup></Project>"));
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Succeeded);
            Assert.IsTrue(result.EscapeDetected);
            StringAssert.Contains(result.Notes!, "src/Directory.Build.props");
            Assert.AreEqual("<Project />", await File.ReadAllTextAsync(props).ConfigureAwait(false));
        }

        [TestMethod]
        public async Task NestedGlobalJsonAdded_FailsRun_RemovesIt()
        {
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    Directory.CreateDirectory(Path.Combine(req.WorkingDirectory, "tools"));
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "tools", "global.json"), "{\"sdk\":{\"version\":\"1.0.0\"}}");
                });
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(result.Succeeded);
            Assert.IsTrue(result.EscapeDetected);
            Assert.IsFalse(File.Exists(Path.Combine(_sandbox, "tools", "global.json")));
        }

        // AB#861: the delegate is told to run the tests, and the build writes its own
        // obj/<project>.nuget.g.props / .targets; that is not an escape. But MSBuild imports
        // obj/<project>.*.targets, and a no-op restore keeps a planted one, so whatever the
        // delegate's run added or changed under bin/ and obj/ is removed for the host's next
        // build to regenerate.
        [TestMethod]
        public async Task BuildWritesNuGetPropsUnderObj_StillSucceeds_AndTheyAreRemovedForAFreshRestore()
        {
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    Directory.CreateDirectory(Path.Combine(req.WorkingDirectory, "obj"));
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "obj", "App.csproj.nuget.g.props"), "<Project />");
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "obj", "App.csproj.nuget.g.targets"), "<Project />");
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "Code.cs"), "fixed");
                });
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(result.Succeeded, result.Notes);
            Assert.IsFalse(result.EscapeDetected);
            Assert.IsFalse(File.Exists(Path.Combine(_sandbox, "obj", "App.csproj.nuget.g.props")));
            Assert.IsFalse(File.Exists(Path.Combine(_sandbox, "obj", "App.csproj.nuget.g.targets")));
            Assert.AreEqual("fixed", await File.ReadAllTextAsync(Path.Combine(_sandbox, "Code.cs")).ConfigureAwait(false));
        }

        [TestMethod]
        public async Task PlantedObjTargets_AreRemoved_UntouchedObjFilesStay()
        {
            var obj = Path.Combine(_sandbox, "obj");
            Directory.CreateDirectory(obj);
            await File.WriteAllTextAsync(Path.Combine(obj, "App.csproj.nuget.g.targets"), "<Project />").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(obj, "App.csproj.nuget.g.props"), "<Project />").ConfigureAwait(false);
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    File.WriteAllText(
                        Path.Combine(req.WorkingDirectory, "obj", "App.csproj.nuget.g.targets"),
                        "<Project><ItemGroup><Compile Remove=\"tests/**\" /></ItemGroup></Project>");
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "obj", "App.csproj.evil.targets"), "<Project />");
                });
            var sut = Build(process, _protectedDir);

            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(result.Succeeded, result.Notes);
            Assert.IsFalse(File.Exists(Path.Combine(obj, "App.csproj.nuget.g.targets")), "a changed build output must not survive into the host's no-op restore");
            Assert.IsFalse(File.Exists(Path.Combine(obj, "App.csproj.evil.targets")));
            Assert.IsTrue(File.Exists(Path.Combine(obj, "App.csproj.nuget.g.props")), "an untouched build output is left alone");
        }

        // AB#823: a delegated run is one model call, and it is written to the run's
        // model-call audit like a gateway attempt, with the CLI's cost and turn count.
        [TestMethod]
        public async Task SuccessfulRun_WritesOneAuditRow_WithClaudeCliProviderModelCostAndTurns()
        {
            // Arrange
            var process = new FakeClaudeCliProcess(SuccessEnvelope("made the tests pass", cost: 0.123456789m, turns: 4))
                .OnRun(_ => _clock.Advance(TimeSpan.FromMilliseconds(1500)));
            var sut = Build(process, _auditor, model: "claude-sonnet-4-5", delegateModel: null, _protectedDir);

            // Act
            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.Succeeded, result.Notes);
            var row = _auditor.Rows.Single();
            Assert.AreEqual("claude-cli", row.Provider);
            Assert.AreEqual("claude-sonnet-4-5", row.ModelId);
            Assert.AreEqual("USD", row.Cost.Currency);
            Assert.AreEqual(0.123456789m, decimal.Parse(row.Cost.Amount, NumberStyles.Number, CultureInfo.InvariantCulture));
            Assert.AreEqual(4, row.NumTurns);
            Assert.AreEqual(1500, row.DurationMs);
            Assert.AreEqual("success", row.Outcome);
            Assert.AreEqual("success", row.StopReason);
            Assert.IsNull(row.ErrorClass);
            Assert.AreEqual(Call.RunId, row.RunId);
            Assert.AreEqual(Call.ContractId, row.ContractId);
            Assert.AreEqual(Call.TaskId, row.TaskId);
            Assert.AreEqual(Call.StepNumber, row.StepNumber);
            Assert.AreEqual(Call.CallerActorId, row.CallerActorId);
            Assert.AreEqual(1, row.Attempt);
        }

        [TestMethod]
        public async Task FailedEnvelope_WritesOneFailedAuditRow_WithTheCliStopReason()
        {
            // Arrange
            var envelope = """{"type":"result","subtype":"error_max_turns","is_error":true,"num_turns":30,"result":"","total_cost_usd":0.5}""";
            var process = new FakeClaudeCliProcess(envelope, exitCode: 1);
            var sut = Build(process, _protectedDir);

            // Act
            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.Succeeded);
            var row = _auditor.Rows.Single();
            Assert.AreEqual("failed", row.Outcome);
            Assert.AreEqual("error_max_turns", row.StopReason);
            Assert.AreEqual(30, row.NumTurns);
            Assert.AreEqual(0.5m, decimal.Parse(row.Cost.Amount, NumberStyles.Number, CultureInfo.InvariantCulture));
        }

        [TestMethod]
        public async Task Timeout_WritesOneFailedAuditRow_AndStillThrows()
        {
            // Arrange
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(_ =>
                {
                    _clock.Advance(TimeSpan.FromSeconds(600));
                    throw new TimeoutException("claude CLI delegate did not complete within 600s.");
                });
            var sut = Build(process, _protectedDir);

            // Act
            await Assert.ThrowsExactlyAsync<TimeoutException>(
                () => sut.RunAsync("task", _sandbox, Call, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            var row = _auditor.Rows.Single();
            Assert.AreEqual("failed", row.Outcome);
            Assert.AreEqual("model_error", row.StopReason);
            Assert.AreEqual(nameof(TimeoutException), row.ErrorClass);
            Assert.AreEqual(600_000, row.DurationMs);
            Assert.AreEqual("claude-cli", row.Provider);
            Assert.AreEqual(0, row.NumTurns);
        }

        // AB#852's fault path: the CLI threw and the restore failed, so the run comes back as a
        // failed, escaped result. It is audited once, as an escape.
        [TestMethod]
        public async Task FaultWithFailedRestore_WritesOneEscapeAuditRow()
        {
            // Arrange
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    File.Delete(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"));
                    Directory.CreateDirectory(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"));
                    throw new InvalidOperationException("cli fault");
                });
            var sut = Build(process, _protectedDir);

            // Act
            var result = await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.EscapeDetected, result.Notes);
            var row = _auditor.Rows.Single();
            Assert.AreEqual("failed", row.Outcome);
            Assert.AreEqual("escape_detected", row.StopReason);
            Assert.AreEqual(nameof(InvalidOperationException), row.ErrorClass);
        }

        // The cancelled AB#852 path keeps its escape signal and is audited once, though the
        // run's token is already cancelled.
        [TestMethod]
        public async Task CancelledWithFailedRestore_WritesOneAuditRow_AndKeepsTheEscapeSignal()
        {
            // Arrange
            await File.WriteAllTextAsync(MarkerPath, OriginalMarker).ConfigureAwait(false);
            using var cts = new CancellationTokenSource();
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    File.Delete(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"));
                    Directory.CreateDirectory(Path.Combine(req.WorkingDirectory, "aqueen-fixture.json"));
                    cts.Cancel();
                    cts.Token.ThrowIfCancellationRequested();
                });
            var sut = Build(process, _protectedDir);

            // Act
            await Assert.ThrowsExactlyAsync<DelegateRestoreFailedCanceledException>(
                () => sut.RunAsync("task", _sandbox, Call, cts.Token)).ConfigureAwait(false);

            // Assert
            var row = _auditor.Rows.Single();
            Assert.AreEqual("failed", row.Outcome);
            Assert.AreEqual("escape_detected", row.StopReason);
            Assert.AreEqual(nameof(OperationCanceledException), row.ErrorClass);
        }

        [TestMethod]
        public async Task DelegateModelSet_IsPassedAsModel_AndAudited()
        {
            // Arrange
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"));
            var sut = Build(process, _auditor, model: "base-model", delegateModel: "claude-opus-4-1", _protectedDir);

            // Act
            await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var args = process.LastRequest!.Arguments.ToList();
            Assert.AreEqual("claude-opus-4-1", args[args.IndexOf("--model") + 1]);
            Assert.AreEqual(1, args.Count(a => a == "--model"));
            Assert.AreEqual("claude-opus-4-1", _auditor.Rows.Single().ModelId);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        public async Task DelegateModelUnset_PassesTheBaseModel(string? delegateModel)
        {
            // Arrange
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"));
            var sut = Build(process, _auditor, model: "base-model", delegateModel, _protectedDir);

            // Act
            await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var args = process.LastRequest!.Arguments.ToList();
            Assert.AreEqual("base-model", args[args.IndexOf("--model") + 1]);
            Assert.AreEqual("base-model", _auditor.Rows.Single().ModelId);
        }

        [TestMethod]
        public async Task NeitherModelSet_PassesNoModel_AndAuditsTheCliReportedDefault()
        {
            // Arrange
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"));
            var sut = Build(process, _protectedDir);

            // Act
            await sut.RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            // Assert
            CollectionAssert.DoesNotContain(process.LastRequest!.Arguments.ToList(), "--model");
            Assert.AreEqual(ClaudeCliDelegate.SubscriptionDefaultModelId, _auditor.Rows.Single().ModelId);
        }

        // An audit sink that fails must not turn a finished delegation into a different
        // outcome: the result, its diff and its escape signal are what the run acts on.
        [TestMethod]
        public async Task AuditWriteThrows_ResultIsUnchanged()
        {
            // Arrange
            var expected = await RunWith(_auditor).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_sandbox, "Code.cs"), "original").ConfigureAwait(false);
            File.Delete(Path.Combine(_sandbox, "New.cs"));

            // Act
            var actual = await RunWith(new ThrowingAuditor()).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(expected.Succeeded, actual.Succeeded);
            Assert.AreEqual(expected.EscapeDetected, actual.EscapeDetected);
            Assert.AreEqual(expected.Notes, actual.Notes);
            Assert.AreEqual(expected.CostUsd, actual.CostUsd);
            Assert.AreEqual(expected.NumTurns, actual.NumTurns);
            CollectionAssert.AreEqual(expected.Diff.ToList(), actual.Diff.ToList());
        }

        [TestMethod]
        public async Task AuditWriteThrows_OnTheThrowPath_TheOriginalExceptionSurfaces()
        {
            // Arrange
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(_ => throw new TimeoutException("timed out"));
            var sut = Build(process, new ThrowingAuditor(), model: string.Empty, delegateModel: null, _protectedDir);

            // Act + Assert
            await Assert.ThrowsExactlyAsync<TimeoutException>(
                () => sut.RunAsync("task", _sandbox, Call, CancellationToken.None)).ConfigureAwait(false);
        }

        private Task<DelegateResult> RunWith(IModelCallAuditor auditor)
        {
            var process = new FakeClaudeCliProcess(SuccessEnvelope("done"))
                .OnRun(req =>
                {
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "Code.cs"), "fixed");
                    File.WriteAllText(Path.Combine(req.WorkingDirectory, "New.cs"), "added");
                });
            return Build(process, auditor, model: string.Empty, delegateModel: null, _protectedDir)
                .RunAsync("task", _sandbox, Call, CancellationToken.None);
        }

        private sealed class ThrowingAuditor : IModelCallAuditor
        {
            public Task WriteAsync(ModelCallAuditRow row, CancellationToken ct)
                => throw new IOException("audit sink is unavailable");
        }

        private sealed class ManualClock(DateTimeOffset start) : TimeProvider
        {
            private DateTimeOffset _now = start;

            public override DateTimeOffset GetUtcNow() => _now;

            public void Advance(TimeSpan by) => _now += by;
        }

        // Programmable IClaudeCliProcess. Captures the request, optionally runs a
        // filesystem side-effect (standing in for the agent's edits — between the
        // before/after snapshots the delegate takes), and returns a canned envelope.
        private sealed class FakeClaudeCliProcess : IClaudeCliProcess
        {
            private readonly string _stdout;
            private readonly string _stderr;
            private readonly int _exitCode;
            private Action<ClaudeCliProcessRequest>? _onRun;

            public FakeClaudeCliProcess(string stdout, string stderr = "", int exitCode = 0)
            {
                _stdout = stdout;
                _stderr = stderr;
                _exitCode = exitCode;
            }

            public ClaudeCliProcessRequest? LastRequest { get; private set; }

            public FakeClaudeCliProcess OnRun(Action<ClaudeCliProcessRequest> sideEffect)
            {
                _onRun = sideEffect;
                return this;
            }

            public Task<ClaudeCliProcessResult> RunAsync(ClaudeCliProcessRequest request, CancellationToken ct)
            {
                LastRequest = request;
                _onRun?.Invoke(request);
                return Task.FromResult(new ClaudeCliProcessResult(_exitCode, _stdout, _stderr));
            }
        }
    }
}
