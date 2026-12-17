using System.Text;
using Grpc.Core;
using TGame;
using TGame.Server.Engine;
using TGame.Transport;

internal static class RouterRecoveryChecks
{
    private const string Address = "http://127.0.0.1:12345";
    private static readonly PeerIdentity Host = new(new ServerProcess(ProcessType.BaseSvr, 1), 11);
    private static readonly PeerIdentity Other = new(new ServerProcess(ProcessType.SceneSvr, 1), 12);

    internal static async Task RunAsync(TestServices services, CancellationToken stop)
    {
        var directory = Directory.CreateTempSubdirectory("tgame-router-");
        try
        {
            var options = new RouterOptions
            {
                DataDirectory = directory.FullName,
                SnapshotInterval = 2,
                HistoryCapacity = 2,
                BatchSize = 2,
                RetryMilliseconds = 1,
                RecoveryJitterMilliseconds = 0
            };
            CheckPublication();
            await CheckChangeTypesAsync(services.Log, stop);
            CheckSnapshotValidation();
            var storage = options with { DataDirectory = Path.Combine(directory.FullName, "storage") };
            await CheckStorageAsync(services.Log, storage, stop);

            var checkpoint = options with { DataDirectory = Path.Combine(directory.FullName, "checkpoint") };
            await CheckBackgroundCheckpointAsync(services.Log, checkpoint, stop);
            await CheckStorageAlarmsAsync(services.Log, options, stop);
            await CheckAdmissionAsync(services.Log, options with { MaxConcurrentRequests = 2 }, stop);
            await CheckHostAsync(services, options, stop);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        Console.WriteLine("PASS Router publication, snapshot, journal, retries, delta and owner-only rebuild.");
    }

    private static void CheckPublication()
    {
        var router = RouterOptions.Instance;
        foreach (long position in new[] { 0L, 42L, long.MaxValue })
        {
            var data = ZooKeeperProxy.EncodePublication(router, Address, position);
            var peer = ZooKeeperProxy.DecodePublication(router, data, 9);
            Check(peer == new DiscoveredProcess(router, Address, 9, position), "Router publication changed.");
        }

        var host = ZooKeeperProxy.EncodePublication(Host.Process, Address, 0);
        Check(Encoding.UTF8.GetString(host) == Address, "Non-Router publication changed.");
        foreach (var bad in new[] { Address, Address + "\n-1", Address + "\n12\n34", Address + "\nbad" })
        {
            Expect<InvalidDataException>(() => ZooKeeperProxy.DecodePublication(router, Encoding.UTF8.GetBytes(bad), 9));
        }
    }

    private static Dictionary<ServerProcess, DiscoveredProcess> Snapshot() => new()
    {
        [Host.Process] = new(Host.Process, Address, Host.ZkNodeCreationId),
        [Other.Process] = new(Other.Process, Address, Other.ZkNodeCreationId)
    };

    private static async Task CheckStorageAsync(GameLog log, RouterOptions options, CancellationToken stop)
    {
        var peers = Snapshot();
        var a = new ReqRegisterRouterEntity { EntityId = "101", RegistrationId = "301" };
        var b = new ReqRegisterRouterEntity { EntityId = "102", RegistrationId = "302" };
        var remove = new ReqCancelRegisterRouterEntity { EntityId = a.EntityId, RegistrationId = a.RegistrationId };
        RouterEntityRegistry Open() => new(() => peers, log, options);
        using (var registry = Open())
        {
            Check(registry.Restore() == 0, "A fresh Router needs a zero recovery point.");
            using var duplicate = Open();
            Expect<IOException>(() => duplicate.Restore());
            var firstReply = await registry.RegisterEntityAsync(Host, a, stop);
            Check(firstReply.OperationId == 1, "Register did not commit.");
            var retryReply = await registry.RegisterEntityAsync(Host, a, stop);
            Check(retryReply.OperationId == 1, "Retry appended another registration.");
            var foreignCancellation = await registry.CancelEntityRegistrationAsync(Other, remove, stop);
            Check(foreignCancellation.OperationId == 1, "A foreign withdrawal committed.");
            var secondReply = await registry.RegisterEntityAsync(Other, b, stop);
            Check(secondReply.OperationId == 2, "Snapshot boundary changed.");
            var conflict = new ReqBatchChangeRouterEntities
            {
                Changes =
                {
                    new RouterEntityChange { EntityId = "103", RegistrationId = "303" },
                    new RouterEntityChange { EntityId = b.EntityId, RegistrationId = "304" }
                }
            };
            var error = await ExpectRpcFailureAsync(() => registry.ApplyRegistrationBatchAsync(Host, conflict, stop));
            Check(error.StatusCode == StatusCode.AlreadyExists, "Wrong status for a conflicting registration.");
            var rejected = await registry.FindEntityRegistrationAsync("103", stop);
            Check(rejected is null, "A rejected batch committed a prefix.");
            var cancelReply = await registry.CancelEntityRegistrationAsync(Host, remove, stop);
            Check(cancelReply.OperationId == 3, "Withdrawal did not commit.");
        }

        var path = Directory.GetFiles(options.DataDirectory, "*.wal").Single();
        var intact = File.ReadAllBytes(path);

        // 旧版把同样的日志帧直接追加到快照后。升级时不能漏掉最后的撤销。
        var legacy = Directory.CreateDirectory(Path.Combine(options.DataDirectory, "legacy"));
        var legacyFile = Path.Combine(legacy.FullName, "ownership.bin");
        File.Copy(Path.Combine(options.DataDirectory, "ownership.bin"), legacyFile);
        using (var append = new FileStream(legacyFile, FileMode.Append))
        {
            append.Write(intact);
        }

        using (var upgraded = new RouterEntityRegistry(() => peers, log, options with { DataDirectory = legacy.FullName }))
        {
            Check(upgraded.Restore() == 3, "Recovery skipped the legacy file's log tail.");
            var cancelled = await upgraded.FindEntityRegistrationAsync(a.EntityId, stop);
            Check(cancelled is null, "Recovery missed the legacy cancellation.");
        }

        var damaged = (byte[])intact.Clone();
        damaged[^1] ^= 1;
        File.WriteAllBytes(path, damaged);
        using (var corrupt = Open())
        {
            Expect<InvalidDataException>(() => corrupt.Restore());
        }

        // 剪掉最后一帧的部分校验值，只能恢复到快照。再次追加必须覆盖残帧。
        File.WriteAllBytes(path, intact[..^3]);
        using (var registry = Open())
        {
            Check(registry.Restore() == 2, "Torn WAL suffix advanced the recovery point.");
            var restored = await registry.FindEntityRegistrationAsync(a.EntityId, stop);
            Check(restored?.Peer == Host, "Lost snapshot entry.");
            await registry.CancelEntityRegistrationAsync(Host, remove, stop);
        }

        using (var registry = Open())
        {
            Check(registry.Restore() == 3, "Did not recover the continuous log prefix.");
            var cancelled = await registry.FindEntityRegistrationAsync(a.EntityId, stop);
            Check(cancelled is null, "Withdrawn owner returned.");
            var unrelated = await registry.FindEntityRegistrationAsync(b.EntityId, stop);
            Check(unrelated?.Peer == Other, "Unrelated owner lost.");
            peers[Other.Process] = peers[Other.Process] with { ZkNodeCreationId = 99 };
            var expired = await registry.FindEntityRegistrationAsync(b.EntityId, stop);
            Check(expired is null, "Old process lifetime was accepted.");
        }

        using (var registry = Open())
        {
            Check(registry.Restore() == 4, "Host expiry was not durable.");
            var expired = await registry.FindEntityRegistrationAsync(b.EntityId, stop);
            Check(expired is null, "Expired owner survived restart.");
        }

        using (var journal = new RouterJournal(options.DataDirectory))
        {
            var last = journal.RestoreInto(new RouterOwnershipTable());
            journal.AppendAndFlush(new RouterJournalEntry
            {
                OperationId = last + 2,
                Process = Host.Name,
                ZkNodeCreationId = Host.ZkNodeCreationId,
                Batch = new ReqBatchChangeRouterEntities { ClearHostRegistrations = true }
            });
        }

        using (var gap = Open())
        {
            Expect<InvalidDataException>(() => gap.Restore());
        }
    }

    private static async Task CheckChangeTypesAsync(GameLog log, CancellationToken stop)
    {
        // 旧版日志中实体 1 的登记号为 2，字段 3 省略表示登记，值 1 表示撤销。
        var registration = RouterEntityChange.Parser.ParseFrom(Convert.FromHexString("0A0131120132"));
        var cancellation = RouterEntityChange.Parser.ParseFrom(Convert.FromHexString("0A01311201321801"));
        Check(registration.ChangeType == RouterEntityChangeType.Register, "Legacy registration changed meaning.");
        Check(cancellation.ChangeType == RouterEntityChangeType.CancelRegister, "Legacy cancellation changed meaning.");

        using var registry = new RouterEntityRegistry(Snapshot, log);
        var invalid = new RouterEntityChange
        {
            EntityId = "3",
            RegistrationId = "4",
            ChangeType = (RouterEntityChangeType)99
        };
        var batch = new ReqBatchChangeRouterEntities { Changes = { registration, invalid } };
        var error = await ExpectRpcFailureAsync(() => registry.ApplyRegistrationBatchAsync(Host, batch, stop));
        Check(error.StatusCode == StatusCode.InvalidArgument, "Unknown change type accepted.");
        var rejected = await registry.FindEntityRegistrationAsync(registration.EntityId, stop);
        Check(rejected is null, "Invalid batch partially applied.");
    }

    private static void CheckSnapshotValidation()
    {
        var table = new RouterOwnershipTable();
        var registration = new RouterEntityChange
        {
            EntityId = "101",
            RegistrationId = "201",
            ChangeType = RouterEntityChangeType.Register
        };
        var batch = new ReqBatchChangeRouterEntities { Changes = { registration } };
        table.ReplayEntry(Host, batch, isSnapshotEntry: true);
        Expect<InvalidDataException>(() => table.ReplayEntry(Other, batch, isSnapshotEntry: true));

        var cancellation = registration.Clone();
        cancellation.ChangeType = RouterEntityChangeType.CancelRegister;
        var cancelBatch = new ReqBatchChangeRouterEntities { Changes = { cancellation } };
        Expect<InvalidDataException>(() => table.ReplayEntry(Host, cancelBatch, isSnapshotEntry: true));

        var clearHost = new ReqBatchChangeRouterEntities { ClearHostRegistrations = true };
        Expect<InvalidDataException>(() => table.ReplayEntry(Host, clearHost, isSnapshotEntry: true));
        Check(table.Find(registration.EntityId)?.Peer == Host, "Invalid snapshot modified a previous entry.");
    }

    private static async Task CheckBackgroundCheckpointAsync(GameLog log, RouterOptions options, CancellationToken stop)
    {
        var a = new ReqRegisterRouterEntity { EntityId = "101", RegistrationId = "301" };
        var b = new ReqRegisterRouterEntity { EntityId = "102", RegistrationId = "302" };
        var takeover = new ReqRegisterRouterEntity { EntityId = a.EntityId, RegistrationId = "303" };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = Path.Combine(options.DataDirectory, "before");
        var snapshot = Path.Combine(options.DataDirectory, "ownership.bin");
        using var release = new ManualResetEventSlim();
        var peers = Snapshot();
        using (var registry = new RouterEntityRegistry(() => peers, log, options))
        {
            registry.Restore();
            await registry.RegisterEntityAsync(Other, a, stop);
            // 第二次提交拿到的进程快照中 Other 已失效。只有后台遍历副本才会检查这个旧宿主。
            var comparer = new PauseLookup(Other.Process, () =>
            {
                entered.TrySetResult();
                release.Wait(stop);
            });
            peers = new Dictionary<ServerProcess, DiscoveredProcess>(comparer) { [Host.Process] = peers[Host.Process] };
            await registry.RegisterEntityAsync(Host, b, stop);
            var checkpoint = registry.SnapshotTask;
            try
            {
                await entered.Task.WaitAsync(stop);
                peers = Snapshot();
                peers.Remove(Other.Process);
                var live = await registry.FindEntityRegistrationAsync(b.EntityId, stop);
                Check(live?.Peer == Host, "Checkpoint blocked lookup.");
                var takeoverReply = await registry.RegisterEntityAsync(Host, takeover, stop);
                Check(takeoverReply.OperationId == 3, "Checkpoint blocked takeover.");
                var remove = new ReqCancelRegisterRouterEntity { EntityId = b.EntityId, RegistrationId = b.RegistrationId };
                var cancellationReply = await registry.CancelEntityRegistrationAsync(Host, remove, stop);
                Check(cancellationReply.OperationId == 4, "Checkpoint blocked withdrawal.");
                Check(registry.SnapshotTask == checkpoint && !checkpoint.IsCompleted, "Overlapping checkpoint jobs.");

                // 模拟替换前崩溃，保存旧快照、封存段和仍在追加的日志段。
                Directory.CreateDirectory(before);
                File.Copy(snapshot, Path.Combine(before, "ownership.bin"));
                foreach (var path in Directory.GetFiles(options.DataDirectory, "*.wal"))
                {
                    using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var output = File.Create(Path.Combine(before, Path.GetFileName(path)));
                    source.CopyTo(output);
                }
            }
            finally
            {
                release.Set();
            }

            await checkpoint.WaitAsync(stop);
            var current = await registry.FindEntityRegistrationAsync(a.EntityId, stop);
            Check(current?.RegistrationId == takeover.RegistrationId,
                "Cleaning up the old owner erased the new registration.");
        }

        Check(Directory.GetFiles(options.DataDirectory, "*.wal").Length == 1, "Merged segment was not removed.");
        await CheckRecoveredAsync(options.DataDirectory);
        await CheckRecoveredAsync(before);

        // 已封存段的末尾不允许截断，否则无法证明后续提交的连续性。
        var sealedLog = Path.Combine(before, "ownership.0.wal");
        using (var torn = File.OpenWrite(sealedLog))
        {
            torn.SetLength(torn.Length - 1);
        }

        using (var broken = new RouterEntityRegistry(() => peers, log, options with { DataDirectory = before }))
        {
            Expect<InvalidDataException>(() => broken.Restore());
        }

        // 模拟快照已替换、旧段未删除。再次启动不能重放已覆盖的操作。
        File.Copy(snapshot, Path.Combine(before, "ownership.bin"), overwrite: true);
        await CheckRecoveredAsync(before);

        async Task CheckRecoveredAsync(string directory)
        {
            using var registry = new RouterEntityRegistry(() => peers, log, options with { DataDirectory = directory });
            Check(registry.Restore() == 4, "Checkpoint lost commits from the active segment.");
            var recovered = await registry.FindEntityRegistrationAsync(a.EntityId, stop);
            Check(recovered?.RegistrationId == takeover.RegistrationId,
                "Lost takeover after recovery.");
            var cancelled = await registry.FindEntityRegistrationAsync(b.EntityId, stop);
            Check(cancelled is null, "Recovery missed a withdrawal.");
        }
    }

    private static async Task CheckStorageAlarmsAsync(GameLog log, RouterOptions options, CancellationToken stop)
    {
        var originalError = Console.Error;
        using var alarms = new StringWriter();
        Console.SetError(alarms);
        try
        {
            var snapshotOptions = options with
            {
                DataDirectory = Path.Combine(options.DataDirectory, "failed-snapshot"),
                SnapshotInterval = 1
            };
            await CheckFailedSnapshotAsync(log, snapshotOptions, stop);
            Check(alarms.ToString().Contains(ServerLogEvents.RouterSnapshotFailed), "Missing Router snapshot alarm.");

            // Windows 的文件区间锁能让真实的 WAL 写入失败。其他平台的建议锁不能阻止写入。
            if (OperatingSystem.IsWindows())
            {
                var walOptions = options with { DataDirectory = Path.Combine(options.DataDirectory, "failed-wal") };
                await CheckFailedWalWriteAsync(log, walOptions, stop);
                Check(alarms.ToString().Contains(ServerLogEvents.RouterWalWriteFailed), "Missing Router WAL alarm.");
            }
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    private static async Task CheckFailedSnapshotAsync(GameLog log, RouterOptions options, CancellationToken stop)
    {
        var first = new ReqRegisterRouterEntity { EntityId = "101", RegistrationId = "201" };
        var second = new ReqRegisterRouterEntity { EntityId = "102", RegistrationId = "202" };
        var third = new ReqRegisterRouterEntity { EntityId = "103", RegistrationId = "203" };
        using (var registry = new RouterEntityRegistry(Snapshot, log, options))
        {
            registry.Restore();
            // 用同名目录阻止创建新段，已刷盘的操作仍然需要成功回执。
            var blockedSegment = Directory.CreateDirectory(Path.Combine(options.DataDirectory, "ownership.1.wal"));
            var firstReply = await registry.RegisterEntityAsync(Host, first, stop);
            Check(firstReply.OperationId == 1, "Rotation lost a durable commit.");
            blockedSegment.Delete();

            var blockedSnapshot = Directory.CreateDirectory(Path.Combine(options.DataDirectory, "ownership.bin.tmp"));
            var secondReply = await registry.RegisterEntityAsync(Host, second, stop);
            Check(secondReply.OperationId == 2, "Rotation closed the old log.");
            await registry.SnapshotTask.WaitAsync(stop);
            blockedSnapshot.Delete();
            var previous = await registry.FindEntityRegistrationAsync(first.EntityId, stop);
            Check(previous?.Peer == Host, "Snapshot failure disabled reads.");
            var thirdReply = await registry.RegisterEntityAsync(Host, third, stop);
            Check(thirdReply.OperationId == 3, "Snapshot failure disabled writes.");
            await registry.SnapshotTask.WaitAsync(stop);
        }

        using var restarted = new RouterEntityRegistry(Snapshot, log, options);
        Check(restarted.Restore() == 3, "Failed checkpoint lost durable registrations.");
        var recovered = await restarted.FindEntityRegistrationAsync(second.EntityId, stop);
        Check(recovered?.Peer == Host, "Registration missing after retry.");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task CheckFailedWalWriteAsync(GameLog log, RouterOptions options, CancellationToken stop)
    {
        var first = new ReqRegisterRouterEntity { EntityId = "101", RegistrationId = "201" };
        var second = new ReqRegisterRouterEntity { EntityId = "102", RegistrationId = "202" };
        using (var registry = new RouterEntityRegistry(Snapshot, log, options))
        {
            registry.Restore();
            await registry.RegisterEntityAsync(Host, first, stop);
            var path = Path.Combine(options.DataDirectory, "ownership.0.wal");
            using (var blocker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                blocker.Lock(blocker.Length, 1);
                var error = await ExpectRpcFailureAsync(() => registry.RegisterEntityAsync(Host, second, stop));
                Check(error.StatusCode == StatusCode.Unavailable, "WAL failure must allow host retries.");
                var previous = await registry.FindEntityRegistrationAsync(first.EntityId, stop);
                Check(previous?.Peer == Host, "WAL failure disabled reads.");
                var unconfirmed = await registry.FindEntityRegistrationAsync(second.EntityId, stop);
                Check(unconfirmed is null, "Failed write became visible.");
            }

            var retryReply = await registry.RegisterEntityAsync(Host, second, stop);
            Check(retryReply.OperationId == 2, "WAL retry did not resume in sequence.");
        }

        using var restarted = new RouterEntityRegistry(Snapshot, log, options);
        Check(restarted.Restore() == 2, "WAL retry left a gap or a duplicate.");
        var recovered = await restarted.FindEntityRegistrationAsync(second.EntityId, stop);
        Check(recovered?.Peer == Host, "WAL retry was not durable.");
    }

    private sealed class PauseLookup(ServerProcess target, Action pause) : IEqualityComparer<ServerProcess>
    {
        public bool Equals(ServerProcess? first, ServerProcess? second) => first == second;

        public int GetHashCode(ServerProcess process)
        {
            if (process == target)
            {
                pause();
            }

            return process.GetHashCode();
        }
    }

    private static async Task CheckAdmissionAsync(GameLog log, RouterOptions options, CancellationToken stop)
    {
        var entered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var registry = new RouterEntityRegistry(() =>
        {
            entered.TrySetResult(Thread.CurrentThread);
            release.Wait(stop);
            return Snapshot();
        }, log, options);
        var methods = new PeerRpcMethods();
        registry.Bind(methods);
        var registration = new ReqRegisterRouterEntity { EntityId = "111", RegistrationId = "222" };
        var request = RpcFrames.Request(registration, "1");
        var caller = Thread.CurrentThread;
        var first = methods.DispatchAsync(Host, request.Request, stop);
        var queued = new ReqRegisterRouterEntity { EntityId = "333", RegistrationId = "444" };
        try
        {
            var writer = await entered.Task.WaitAsync(stop);
            Check(writer != caller && !writer.IsThreadPoolThread, "Registration ran on the caller or thread pool.");
            Check(!first.IsCompleted, "The RPC replied before the writer finished.");

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var waiting = registry.RegisterEntityAsync(Host, queued, cancel.Token);
            var rejected = await methods.DispatchAsync(Other, request.Request, stop);
            Check(rejected.Error?.StatusCode == (int)StatusCode.ResourceExhausted, "Router admission was not bounded.");
            cancel.Cancel();
            await ExpectCancellationAsync(waiting);
        }
        finally
        {
            release.Set();
        }

        var reply = await first;
        PeerLink.ReadReply<RspRouterEntityRegistration>(reply);
        var cancelled = await registry.FindEntityRegistrationAsync(queued.EntityId, stop);
        Check(cancelled is null, "A cancelled queued request was applied.");
    }

    private static async Task CheckHostAsync(TestServices services, RouterOptions options, CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var peers = Snapshot();
        var configuration = TestNodes.LoadConfiguration();
        var node = services.CreateNode(Host.Process, configuration);
        using var ids = new IdGenerator(Host.Process);
        await using var logic = new LogicThread(configuration);
        logic.Start();
        var entities = new EntityManager(logic, ids, node, options);
        var worker = logic.InvokeAsync(() => entities.MaintainRouterRegistrationsAsync(lifetime.Token));
        var registry = new RouterEntityRegistry(() => peers, services.Log, options);
        var methods = new PeerRpcMethods();
        var stream = new FrameStream();
        var link = Task.CompletedTask;
        var incarnation = 0L;
        var root = options.DataDirectory;
        try
        {
            var recovered = registry.RestoreAndBind(methods);
            Connect(++incarnation, recovered);
            var a = await CreateOneAsync();
            var otherRegistration = new ReqRegisterRouterEntity { EntityId = "101", RegistrationId = "201" };
            await registry.RegisterEntityAsync(Other, otherRegistration, stop);
            await registry.SnapshotTask.WaitAsync(stop);
            var backup = File.ReadAllBytes(Path.Combine(root, "ownership.bin"));

            await DisconnectAsync();
            Connect(incarnation, recovered);
            // 同一代的恢复点仍为 0，下一批只能有新创建，不能重放 a。
            var b = await CreateOneAsync();
            await DisconnectAsync();

            var destroy = logic.InvokeAsync(() => entities.DestroyAsync(a, stop));
            await logic.InvokeAsync(() =>
            {
                Check(entities.Find(a.Id) is null && !destroy.IsCompleted, "Offline withdrawal was lost or still visible.");
                return Task.CompletedTask;
            });

            Restart();
            var sent = await DispatchAsync(dropReply: true);
            var cancellation = sent.Changes.Single();
            Check(cancellation.ChangeType == RouterEntityChangeType.CancelRegister && cancellation.EntityId == a.Id,
                "A covered host must only send its pending withdrawal.");
            await DisconnectAsync();
            Restart();
            var retry = await DispatchAsync();
            Check(sent.Equals(retry), "The unconfirmed withdrawal changed across restarts.");
            await destroy.WaitAsync(stop);

            // 恢复到操作 2，宿主只重发第 3、4 次变更，另一个进程夹在中间的操作不形成缺口。
            await DisconnectAsync();
            Restart(backup);
            var delta = await DispatchAsync();
            Check(!delta.ClearHostRegistrations, "An incremental recovery cleared the host.");
            Check(delta.Changes.Count == 2, "Incorrect recovery delta size.");
            Check(delta.Changes[0].EntityId == b.Id, "Missing registration in recovery delta.");
            Check(delta.Changes[1].Equals(cancellation), "Missing cancellation in recovery delta.");
            var removed = await registry.FindEntityRegistrationAsync(a.Id, stop);
            Check(removed is null, "An offline destroy was reversed.");

            var c = await CreateOneAsync();
            var d = await CreateOneAsync();
            var e = await CreateOneAsync();
            await DisconnectAsync();
            Restart(backup);
            var clearHost = await DispatchAsync();
            Check(clearHost.ClearHostRegistrations, "Insufficient history did not rebuild the affected host.");
            var unrelated = await registry.FindEntityRegistrationAsync("101", stop);
            Check(unrelated?.Peer == Other, "Rebuild erased a different host.");
            for (int i = 0; i < 2; i++)
            {
                var batch = await DispatchAsync();
                Check(batch.Changes.Count == options.BatchSize, "Rebuild exceeded the configured batch size.");
            }

            foreach (var entity in new[] { b, c, d, e })
            {
                var restored = await registry.FindEntityRegistrationAsync(entity.Id, stop);
                Check(restored?.Peer == Host, "A live entity was not recovered.");
            }

            // 先等本宿主消费完最后一批回执，再让其他宿主推进全局操作号。
            await CreateOneAsync();
            var nextRegistration = new ReqRegisterRouterEntity { EntityId = "102", RegistrationId = "202" };
            await registry.RegisterEntityAsync(Other, nextRegistration, stop);
            await DisconnectAsync();
            Restart();
            // 恢复点更大也覆盖本宿主。以下一次正常注册作为屏障，不依赖 sleep 判定静默。
            var removable = await CreateOneAsync();
            await DisconnectAsync();

            using var offline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var cancelled = logic.InvokeAsync(() => entities.DestroyAsync(removable, offline.Token));
            var unsent = logic.InvokeAsync(() => entities.CreateAsync(id => new Probe(id), offline.Token));
            await logic.InvokeAsync(() => Task.CompletedTask);
            offline.Cancel();
            await ExpectCancellationAsync(cancelled);
            await ExpectCancellationAsync(unsent);
            Restart();
            var withdrawalBatch = await DispatchAsync();
            var withdrawal = withdrawalBatch.Changes.Single();
            Check(withdrawal.ChangeType == RouterEntityChangeType.CancelRegister && withdrawal.EntityId == removable.Id,
                "Cancelled wait dropped a destroy.");

            // 注册已落盘但回包未到。取消后只补同一生命周期的撤销，不能重新创建。
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var registration = logic.InvokeAsync(() => entities.CreateAsync(id => new Probe(id), cancel.Token));
            var registrationBatch = await DispatchAsync(dropReply: true);
            var attempted = registrationBatch.Changes.Single();
            cancel.Cancel();
            await ExpectCancellationAsync(registration);
            await DisconnectAsync();
            Restart();
            var compensation = await DispatchAsync();
            var undo = compensation.Changes.Single();
            Check(undo.ChangeType == RouterEntityChangeType.CancelRegister &&
                undo.EntityId == attempted.EntityId &&
                undo.RegistrationId == attempted.RegistrationId,
                "Uncertain registration was not compensated.");
            var compensated = await registry.FindEntityRegistrationAsync(undo.EntityId, stop);
            Check(compensated is null, "Cancelled creation retained an owner.");
        }
        finally
        {
            lifetime.Cancel();
            await DisconnectAsync();
            registry.Dispose();
            try
            {
                await worker;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }

        void Connect(long creation, long operation)
        {
            stream = new FrameStream();
            stream.Input.Writer.TryWrite(TestNodes.Hello(RouterOptions.Instance));
            link = node.RunLinkAsync(RouterOptions.Instance, ids.GenId(), stream, stream, stop,
                zkNodeCreationId: creation, recoveredOperationId: operation);
        }

        async Task DisconnectAsync()
        {
            stream.Input.Writer.TryComplete();
            await link.WaitAsync(stop);
        }

        void Restart(byte[]? previous = null)
        {
            registry.Dispose();
            if (previous is not null)
            {
                var directory = Directory.CreateDirectory(Path.Combine(root, $"rollback-{incarnation}"));
                options = options with { DataDirectory = directory.FullName };
                File.WriteAllBytes(Path.Combine(options.DataDirectory, "ownership.bin"), previous);
            }

            registry = new RouterEntityRegistry(() => peers, services.Log, options);
            methods = new PeerRpcMethods();
            var position = registry.RestoreAndBind(methods);
            Connect(++incarnation, position);
        }

        async Task<Probe> CreateOneAsync()
        {
            var creation = logic.InvokeAsync(() => entities.CreateAsync(id => new Probe(id), stop));
            var batch = await DispatchAsync();
            var entity = await creation.WaitAsync(stop);
            var registration = batch.Changes.Single();
            Check(registration.ChangeType == RouterEntityChangeType.Register && registration.EntityId == entity.Id,
                "Unexpected replay on a covered link.");
            Check(IdText.IsValid(registration.RegistrationId) && registration.RegistrationId != entity.Id,
                "The host did not generate a separate registration ID.");
            return entity;
        }

        async Task<ReqBatchChangeRouterEntities> DispatchAsync(bool dropReply = false)
        {
            var frame = await stream.Output.Reader.ReadAsync(stop);
            var request = frame.Request;
            var batch = request.Payload.Unpack<ReqBatchChangeRouterEntities>();
            var reply = await methods.DispatchAsync(Host, request, stop);
            PeerLink.ReadReply<RspRouterEntityRegistration>(reply);
            if (!dropReply)
            {
                stream.Input.Writer.TryWrite(new Frame { Reply = reply });
            }

            return batch;
        }
    }

    private static async Task<RpcException> ExpectRpcFailureAsync(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (RpcException error)
        {
            return error;
        }

        throw new Exception("Expected a failed Router RPC.");
    }

    private static async Task ExpectCancellationAsync(Task work)
    {
        try
        {
            await work;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        throw new Exception("Cancellation was ignored.");
    }

    private static T Expect<T>(Action operation) where T : Exception
    {
        try
        {
            operation();
        }
        catch (T error)
        {
            return error;
        }

        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool success, string detail)
    {
        if (!success)
        {
            throw new Exception(detail);
        }
    }

    private sealed class Probe(string id) : EntityBase(id);
}
