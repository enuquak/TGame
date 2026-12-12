using TGame.Server.Engine;

const int TestTimeoutSeconds = 5;
const int ExternalTimeoutSeconds = 60;

try
{
    if (args is ["--friends"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await FriendChecks.RunAsync(timeout.Token);
        Console.WriteLine("PASS concurrent friend requests, role authorization, terminal replay and relationship recreation.");
        return 0;
    }

    if (args is ["--gate-client-host"])
    {
        await BrowserHost.RunAsync(null, 10, checkClient: true);
        Console.WriteLine("PASS Gate internal HTTP/2 LinkService and isolated HTTP/1 browser assets and WebSockets.");
        return 0;
    }

    if (args is ["--client-host", var localMongo])
    {
        await using var local = new TestServices();
        await ActivityMongoChecks.RunAsync(local, localMongo, CancellationToken.None, isolatedCheck: port =>
            LocalGateDatabase.UseAsync(port, CancellationToken.None, (config, _) =>
                BrowserHost.RunAsync(null, Timeout.Infinite, database: config)));
        return 0;
    }

    if (args is ["--client-host"])
    {
        await BrowserHost.RunAsync(null, Timeout.Infinite);
        return 0;
    }

    if (args is ["--browser-host", var webRoot, var duration] && int.TryParse(duration, out var seconds))
    {
        await BrowserHost.RunAsync(webRoot, seconds);
        return 0;
    }

    if (args is ["--scene-probe", var count, var samples] &&
        int.TryParse(count, out int players) && players > 0 &&
        int.TryParse(samples, out int rounds) && rounds > 0)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(ExternalTimeoutSeconds));
        await using var probe = new TestServices();
        await probe.Ids.InitializeAsync(timeout.Token);
        await DistributedGateChecks.RunAsync(probe, timeout.Token,
            scenario: address => SceneProbe.RunAsync(address, players, rounds, timeout.Token));
        return 0;
    }

    if (args is ["--gate-websockets"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds * 2));
        await GateWebSocketChecks.RunAsync(timeout.Token);
        Console.WriteLine("PASS Gate WebSocket handoff, admission retry, scoped tickets, movement and cleanup.");
        return 0;
    }

    if (args is ["--yaml-configuration"])
    {
        YamlConfigurationChecks.Run();
        SettingsChecks.Run();
        return 0;
    }

    if (args is ["--server-clock-zk", ..])
    {
        if (args.Length != 2 || !ushort.TryParse(args[1], out var clockPort) || clockPort == 0)
        {
            throw new ArgumentException("Usage: --server-clock-zk <port>");
        }

        await ServerClockZkChecks.RunAsync(clockPort);
        return 0;
    }

    if (args is ["--ioc"])
    {
        await IocChecks.RunAsync();
        return 0;
    }

    if (args is ["--server-timers"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await ServerClockChecks.RunAsync(timeout.Token);
        Console.WriteLine("PASS server deadlines, forward jumps, periodic coalescing, cancellation and monotonic time.");
        return 0;
    }

    if (args is ["--logic-thread"])
    {
        await LogicThreadChecks.RunAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
        return 0;
    }

    if (args is ["--logic-async"])
    {
        await LogicAsyncChecks.RunAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
        return 0;
    }

    if (args is ["--entity-manager"])
    {
        await EntityManagerChecks.RunAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
        return 0;
    }

    if (args is ["--logging"])
    {
        LogLevelChecks.Run();
        return 0;
    }

    if (args is ["--guilds", var mongoPort] && ushort.TryParse(mongoPort, out var port) && port > 0)
    {
        await GuildChecks.RunAsync(port);
        return 0;
    }

    if (args is ["--chat-mongo", var chatPort] && ushort.TryParse(chatPort, out var localPort) && localPort > 0)
    {
        await ChatChecks.RunAsync(localPort);
        return 0;
    }

    await using var services = new TestServices();

    if (args is ["--guild-hall", var guildMongo])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await ActivityMongoChecks.RunAsync(services, guildMongo, timeout.Token, isolatedCheck: GuildChecks.RunAsync);
        return 0;
    }

    if (args is ["--harvest-fair-mail", var fairMongo])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(ExternalTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await ActivityMongoChecks.RunAsync(services, fairMongo, timeout.Token, fairOnly: true);
        Console.WriteLine("PASS offline harvest fair close, durable system mail and restart");
        return 0;
    }

    if (args is ["--activity-mongo", var mongod])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await services.Ids.InitializeAsync(timeout.Token);
        await ActivityMongoChecks.RunAsync(services, mongod, timeout.Token);
        Console.WriteLine("PASS isolated Mongo harvest ledger, stable rank pages and frozen period.");
        return 0;
    }

    if (args is ["--activity-server-time", ..])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (args is [_, "--reward-worker", var activityConfig])
        {
            await ActivityMongoChecks.RunRewardWorkerAsync(activityConfig, services.Log, timeout.Token);
            return 0;
        }

        if (args.Length != 3 ||
            !Path.IsPathFullyQualified(args[1]) ||
            !ushort.TryParse(args[2], out var zkPort) ||
            zkPort == 0)
        {
            throw new ArgumentException("Usage: --activity-server-time <absolute mongod path> <local ZooKeeper port>");
        }

        await services.Ids.InitializeAsync(timeout.Token);
        await ActivityMongoChecks.RunAsync(services, args[1], timeout.Token, zkPort);
        Console.WriteLine("PASS GM time jumps, fenced harvest commits, frozen ranks and offline reward mail on startup and live cutoff.");
        return 0;
    }

    if (args is ["--deep-fishing"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await services.Ids.InitializeAsync(timeout.Token);
        await DeepFishingChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS --deep-fishing");
        return 0;
    }

    if (args is ["--fishing"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await services.Ids.InitializeAsync(timeout.Token);
        await FishingChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS river-bend fishing over Gate WebSockets, authoritative bite window, durable reel replay and hosted stock.");
        return 0;
    }

    if (args is ["--world-handoff" or "--world-coordinator" or "--world-worker-restart"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await services.Ids.InitializeAsync(timeout.Token);
        await WorldHandoffChecks.RunAsync(services, timeout.Token,
            coordinator: args[0] == "--world-coordinator", restart: args[0] == "--world-worker-restart");
        return 0;
    }
    if (args is ["--dock-walk"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await DockWalkChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS --dock-walk");
        return 0;
    }
    if (args is ["--world-partitions"])
    {
        await WorldPartitionChecks.RunAsync(services);
        return 0;
    }

    if (args is ["--private-challenges"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await PrivateChallengeChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS private admission, snapshot retention, expiry and empty scene cleanup.");
        return 0;
    }

    if (args is ["--story-progress"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await StoryChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS story cursor archive, replay and skip.");
        return 0;
    }

    if (args is ["--dungeon-waves"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await EncounterChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS authored encounter waves, registration barrier, death replay and instance snapshots.");
        return 0;
    }

    if (args is ["--heavy-strike"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await HeavyStrikeChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS challenge heavy strike");
        return 0;
    }

    if (args is ["--world-resource-qa", var publishedPath])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await WorldResourceChecks.RunAsync(services, publishedPath, timeout.Token);
        Console.WriteLine("PASS published placements, scene isolation and authoritative refill.");
        return 0;
    }

    if (args is ["--monster-decision" or "--monster-path" or "--attack-target" or "--attack-damage" or "--monster-death"])
    {
        await MonsterChecks.RunAsync(services, args[0]).WaitAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
        Console.WriteLine($"PASS {args[0]}");
        return 0;
    }

    if (args is ["--dock-board"] or ["--dock-board", _])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds * 2));
        await services.Ids.InitializeAsync(timeout.Token);
        if (args.Length == 1)
        {
            await DockBoardChecks.RunAsync(services, timeout.Token);
            await WorldHandoffChecks.RunAsync(services, timeout.Token, coordinator: true, restart: false, dockBoard: true);
        }
        else if (ushort.TryParse(args[1], out var dockPort) && dockPort > 0)
        {
            await DockBoardChecks.ZooKeeperAsync(services, dockPort, timeout.Token);
        }
        else
        {
            throw new ArgumentException("Usage: --dock-board [ZooKeeper port]");
        }
        Console.WriteLine("PASS --dock-board");
        return 0;
    }

    if (args is ["--homestead", var farmMongo])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await ActivityMongoChecks.RunAsync(services, farmMongo, timeout.Token,
            isolatedCheck: port => HomesteadChecks.RunMongoAsync(port, timeout.Token));
        Console.WriteLine("PASS --homestead MongoDB");
        return 0;
    }

    if (args is ["--homestead"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await HomesteadChecks.RunAsync(timeout.Token);
        Console.WriteLine("PASS --homestead");
        return 0;
    }

    if (args is ["--client-town", var townMongo])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        await ActivityMongoChecks.RunAsync(services, townMongo, timeout.Token,
            isolatedCheck: port => ChatChecks.RunAsync(port, ClientSessionChecks.TownAsync));
        Console.WriteLine("PASS --client-town");
        return 0;
    }

    if (args is ["--client-community", var mongoPath])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await ActivityMongoChecks.RunAsync(services, mongoPath, timeout.Token,
            isolatedCheck: port => ChatChecks.RunAsync(port, ClientSessionChecks.CommunityAsync));
        Console.WriteLine("PASS --client-community");
        return 0;
    }

    if (args is ["--client-session"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds * 2));
        await services.Ids.InitializeAsync(timeout.Token);
        await ClientSessionChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS --client-session");
        return 0;
    }

    if (args is ["--farm-yard"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds * 2));
        await services.Ids.InitializeAsync(timeout.Token);
        await YardChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS --farm-yard");
        return 0;
    }

    if (args is ["--mine-depths"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await MineDepthChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS --mine-depths");
        return 0;
    }

    if (args is ["--mine-forge"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await FarmChecks.ForgeAsync(services, timeout.Token);
        Console.WriteLine("PASS --mine-forge");
        return 0;
    }

    if (args is ["--sprinkler"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await FarmChecks.ForgeAsync(services, timeout.Token, sprinkler: true);
        Console.WriteLine("PASS --sprinkler");
        return 0;
    }

    if (args is ["--farm-weather"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await FarmChecks.WeatherAsync(services, timeout.Token);
        Console.WriteLine("PASS --farm-weather");
        return 0;
    }

    if (args is ["--farm-growing" or "--farm-shipping" or "--farm-jar" or "--chicken-coop" or "--cooking-meal" or "--village-orders" or "--guide-gifts" or "--harvest-fair" or "--yard-visits"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await FarmChecks.RunAsync(services, args[0], timeout.Token);
        Console.WriteLine($"PASS {args[0]}");
        return 0;
    }

    if (args is ["--bridge-chapter"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await BridgeChapterChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS bridge chapter, atomic hand-in, legacy progress and replay.");
        return 0;
    }

    if (args is ["--quests"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await QuestChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS player quest triggers.");
        return 0;
    }

    if (args is ["--market"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await MarketChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS market escrow, race, cancellation and recovery.");
        return 0;
    }

    if (args is ["--inventory"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await InventoryChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS player inventory.");
        return 0;
    }

    if (args is ["--gate-distributed"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await services.Ids.InitializeAsync(timeout.Token);
        await DistributedGateChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS distributed Gate registration, exclusive control, scene move, resume, transition and release.");
        return 0;
    }

    if (args is ["--character-registration"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await services.Ids.InitializeAsync(timeout.Token);
        await CharacterRegistrationChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS character reservation, archive recovery and account ownership.");
        return 0;
    }

    if (args is ["--account-lifecycle"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await AccountLifecycleChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS account logic-thread handlers, close/drain and in-flight session expiry.");
        return 0;
    }

    if (args is ["--account-storage-startup"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await AccountStorageStartupChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS deferred DBMgr account storage, initialization retry and disposal.");
        return 0;
    }

    if (args is ["--account-registration"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await services.Ids.InitializeAsync(timeout.Token);
        await AccountRegistrationChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS account registration, replay and authentication.");
        return 0;
    }

    if (args is ["--aoi-range" or "--aoi-edges" or "--aoi-transfer" or "--aoi-subscribe" or "--scene-move"])
    {
        await SceneViewChecks.RunAsync(services, args[0]).WaitAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
        Console.WriteLine($"PASS {args[0]}");
        return 0;
    }

    if (args is ["--scene-roundtrip"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await SceneRoundtripChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS Gate/Base/Router/Scene round trip, isolated players, historical receipts and stale positions.");
        return 0;
    }

    if (args is ["--scene-transition"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await SceneTransitionChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS visit versions, stale positions, competing transitions and idempotent replay.");
        return 0;
    }

    if (args is ["--player-soul"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync(timeout.Token);
        await PlayerIdentityChecks.RunAsync(services, timeout.Token);
        await AssignedEntityChecks.RunAsync(services, timeout.Token);
        await PlayerPairChecks.RunAsync(services, timeout.Token);
        await PlayerEntryChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS player identity, Soul binding, first entry into the main world and retry.");
        return 0;
    }

    if (args is ["--scene-instances"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await SceneInstanceChecks.RunAsync(services, timeout.Token);
        await SceneSinglePointChecks.RunAsync(services, timeout.Token);
        SceneConfigurationChecks.Run();
        await ConfiguredSceneChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS scene instances, routed entries, configured hosts and publication lifecycle.");
        return 0;
    }

    if (args is ["--base-entity-flow"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await BaseEntityIntegrationChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS Base entity creation, routed calls, archive writes, restore and final destruction.");
        return 0;
    }

    if (args is ["--final-save"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await FinalSaveChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS frozen final saves, acknowledgement loss and destruction retry.");
        return 0;
    }

    if (args is ["--archive-load"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await ArchiveLoadChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS persistent identity, restore and all-router activation.");
        return 0;
    }

    if (args is ["--periodic-save"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await PeriodicSaveChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS scheduled saves, batch and concurrency limits, and retry.");
        return 0;
    }

    if (args is ["--entity-save"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await EntitySaveChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS entity SaveAsync ordering, acknowledgement and retry identity.");
        return 0;
    }

    if (args is ["--mongo-delta"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await MongoDeltaChecks.RunAsync(timeout.Token);
        Console.WriteLine("PASS Mongo conditional deltas, durable receipts and unknown-result replay.");
        return 0;
    }

    if (args is ["--mongo-archive"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await MongoArchiveChecks.RunAsync(timeout.Token);
        Console.WriteLine("PASS Mongo archive commands, full records and failure results.");
        return 0;
    }

    if (args is ["--archive-queue"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await ArchiveQueueChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS fixed DBMgr placement, bounded ordering and direct archive RPC.");
        return 0;
    }

    if (args is ["--property-delta"])
    {
        await PropertyDeltaChecks.RunAsync().WaitAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
        Console.WriteLine("PASS persistent field deltas, removals and versioned confirmation.");
        return 0;
    }

    if (args is ["--property-snapshot"])
    {
        await PropertySnapshotChecks.RunAsync().WaitAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
        Console.WriteLine("PASS independent filtered property snapshots and transactional restore.");
        return 0;
    }

    if (args is ["--property-map"])
    {
        await PropertyMapChecks.RunAsync().WaitAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
        Console.WriteLine("PASS tracked maps, typed values and field presence.");
        return 0;
    }

    if (args is ["--property-list"])
    {
        await PropertyListChecks.RunAsync().WaitAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
        Console.WriteLine("PASS tracked lists, element changes and detachment.");
        return 0;
    }

    if (args is ["--property-nested"])
    {
        await NestedPropertyChecks.RunAsync().WaitAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
        Console.WriteLine("PASS nested property binding, detachment and field paths.");
        return 0;
    }

    if (args is ["--property-scalars"])
    {
        await ScalarPropertyChecks.RunAsync().WaitAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
        Console.WriteLine("PASS generated scalar accessors, defaults, clearing and logic-thread ownership.");
        return 0;
    }

    if (args is ["--property-schema"])
    {
        PropertySchemaChecks.Run();
        Console.WriteLine("PASS property option presence and path-specific inheritance.");
        return 0;
    }

    if (args is ["--process-broadcast"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await ProcessBroadcastChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS process type broadcast and one-way delivery.");
        return 0;
    }

    if (args is ["--process-singlepoint"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await ProcessSinglePointChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS process single point publication and shutdown.");
        return 0;
    }

    if (args is ["--entity-destruction"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await EntityDestructionChecks.RunAsync(services, timeout.Token);
        await WithdrawalChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS entity destruction, handler drain and router withdrawal.");
        return 0;
    }

    if (args is ["--entity-routing"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await EntityRoutingChecks.RunAsync(services, timeout.Token);
        return 0;
    }

    if (args is ["--entity-dispatch"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await EntityDispatchChecks.RunAsync(services, timeout.Token);
        return 0;
    }

    if (args is ["--entity-registration"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await services.Ids.InitializeAsync();
        await EntityRegistrationChecks.RunAsync(services, timeout.Token);
        await RouterMembershipChecks.RunAsync(services, timeout.Token);
        Console.WriteLine("PASS entity activation, membership changes and registration rollback.");
        return 0;
    }

    if (args is ["--router-ownership"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TestTimeoutSeconds));
        await RouterOwnershipChecks.RunAsync(timeout.Token);
        await OwnershipTransportChecks.RunAsync(services, timeout.Token);
        return 0;
    }

    if (args is ["--configuration"])
    {
        ServerConfigurationChecks.Run(services);
        return 0;
    }

    if (args is ["--profile-storage", var profileIdConfig])
    {
        using var profileDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(ExternalTimeoutSeconds));
        await ProfileStorageChecks.RunAsync(profileIdConfig, services.Log, profileDeadline.Token);
        return 0;
    }

    if (args is ["--mongo-storage"])
    {
        await MongoStorageChecks.RunAsync();
        return 0;
    }

    if (args is ["--id-zookeeper", var idConfig])
    {
        await services.Ids.InitializeAsync();
        await IdGeneratorChecks.RunZooKeeperAsync(idConfig, services);
        return 0;
    }

    if (args is ["--registry"])
    {
        await ZooKeeperProxyChecks.RunAsync(services.Log);
        return 0;
    }

    if (args is ["--zookeeper-session"])
    {
        await ZooKeeperProxyChecks.CheckSessionAsync(services.Log);
        await IdGeneratorLifecycleChecks.RunAsync();
        return 0;
    }

    if (args is not [] and not ["--engine"] and not ["--node"] and
        not ["--connection-readiness"] and not ["--dynamic-topology"] and
        not ["--discovery-links"] and not ["--startup-publication"] and not ["--rpc"])
    {
        Console.Error.WriteLine("Unknown test mode.");
        return 1;
    }

    // 内存检查共用一个进程内生成器，不向真实服务器组发布 ID。
    await services.Ids.InitializeAsync();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(
        args is ["--startup-publication"] ? ExternalTimeoutSeconds : TestTimeoutSeconds));
    var stop = deadline.Token;

    if (args is ["--connection-readiness"])
    {
        await new StartupReadinessChecks(services).RunAsync(stop);
        return 0;
    }

    if (args is ["--node"])
    {
        await new NodeCommunicationChecks(services).RunAsync(stop);
        return 0;
    }

    if (args is ["--rpc"])
    {
        new RpcChecks(services).CheckTransportBoundary();
        await new RpcChecks(services).RunAsync(stop);
        return 0;
    }

    if (args is ["--startup-publication"])
    {
        await new StartupPublicationChecks(services).RunAsync(stop);
        return 0;
    }

    if (args is ["--discovery-links"])
    {
        await new DiscoveryLinkChecks(services).RunAsync(stop);
        return 0;
    }

    if (args is ["--dynamic-topology"])
    {
        await new DynamicTopologyChecks(services).RunAsync(stop);
        return 0;
    }

    ServerConfigurationChecks.Run(services);
    SettingsChecks.Run();
    GroupChecks.Run();
    await LogicThreadChecks.RunAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
    await LogicAsyncChecks.RunAsync(TimeSpan.FromSeconds(TestTimeoutSeconds));
    await IdGeneratorLifecycleChecks.RunAsync();
    await IdGeneratorChecks.RunAsync();
    new RpcChecks(services).CheckTransportBoundary();
    await new RpcChecks(services).RunAsync(stop);
    await new StartupReadinessChecks(services).RunAsync(stop);
    await new NodeCommunicationChecks(services).RunAsync(stop);
    Console.WriteLine("PASS engine process readiness, handshake and direct peer RPC.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}
