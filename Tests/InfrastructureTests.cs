using System.Security.Cryptography;
using System.Text;
using Whispernet.App.Messaging;
using Whispernet.Core;
using Whispernet.Daemon.Contracts;
using Whispernet.Daemon.Core;
using Whispernet.Transport.Iroh;

namespace Whispernet;

public static class InfrastructureTests
{
    public static async Task<int> RunAllAsync()
    {
        Console.WriteLine("============================================================");
        Console.WriteLine("  Whispernet — Suite de Tests Complète (Niveaux 1, 2 et 3)  ");
        Console.WriteLine("============================================================");

        // Niveau 1 : Tests déterministes Sans-I/O en mémoire
        RunTest("1.1 HyParView JOIN + FORWARD_JOIN + SHUFFLE + Invariant", TestHyParViewJoinAndShuffle);
        RunTest("1.2 Plumtree GOSSIP + PRUNE + Panne + IHAVE/GRAFT", TestPlumtreeBroadcastPruneAndCrashRecovery);
        RunTest("1.3 PeerCache Ordre LRU + Tolérance 5 échecs + Grace Fallback", TestPeerCacheOrderToleranceAndStaleFallback);
        RunTest("1.4 Anti-Îlots (PartitionHealTimer -> fusion de 2 îlots)", TestPartitionHealingAntiIslands);
        RunTest("1.5 Topologie adaptative avec hystérésis (>16 Plumtree, <12 Full Mesh)", TestAdaptiveTopologyHysteresis);
        RunTest("1.6 GroupGovernanceEngine (Manifest + LWW-CRDT + Moderation + Tombstone)", TestGroupGovernancePhase1);
        RunTest("1.7 Governance DAG Replay + Demotion Rollback + Log Compaction", TestGovernanceDagReplayAndCompaction);
        RunTest("1.8 PeerActivityTimetable (Weekday vs Weekend) + PRoPHET Top-3 Mutual Relays", TestPeerActivityTimetableAndProphetRelays);
        RunTest("1.9 TrustedPeerGraphEngine (Request/Accept/Reject/Remove + Mutual + Security)", TestTrustedPeerGraphEngineProtocol);
        RunTest("1.10 NotificationEvaluator (Head-Only vs Middle-of-History DAG & DM)", TestNotificationHeadVsMiddleHistory);
        RunTest("1.11 HashcashRateLimiter (Memory-Hard PoW + Exponential Difficulty + InvalidSig)", TestHashcashMemoryHardAndExponentialDifficulty);
        RunTest("1.12 CausalDagEngine (5000-Msg / 30-Day Sync Cap & Newest-First Batching)", TestBoundedDagResyncNewestFirst);

        // Niveau 2 : Intégration SQLite réelle et Comptes chiffrés (.App)
        await RunTestAsync("2.1 SqlitePeerCacheRepository (CRUD + Ordre + Purge)", TestSqlitePeerCacheRepositoryAsync);
        await RunTestAsync("2.2 AccountService + WhispernetPaths (ECDSA + PBKDF2 + AES-GCM)", TestAccountServiceAsync);
        await RunTestAsync("2.3 GroupGovernanceService + GroupMeshService (Phase 2)", TestGroupGovernancePhase2Async);
        await RunTestAsync("2.4 ECDH Pair Secret + Blind-Tag HMAC + UUID Deduplication", TestDirectMessageCryptoAndDedupAsync);
        await RunTestAsync("2.5 TrustedpeerService (Vault Persistence + TrustedPeer Link + DM Policy)", TestTrustedpeerServiceVaultAndPolicyAsync);
        await RunTestAsync("2.6 WhispernetClientFacade (Account, Links & Notifications)", TestFacadeAndLinksNotificationsAsync);
        await RunTestAsync("2.7 WhispernetClientFacade (Composer Block While Solving Hashcash)", TestFacadeComposerBlockWhileSolvingHashcashAsync);
        await RunTestAsync("2.8 TrustedpeerService (Retry Timer + Request/Response ACK + 7-Day TTL)", TestTrustedPeerRetryAckAndTtlAsync);
        await RunTestAsync("2.9 TrustedpeerService (Daily Salted Mutual TrustedPeer Sync & DM Relay Selection)", TestDailyMutualTrustedPeerSyncAndRelayAsync);
        await RunTestAsync("2.10 GroupMeshService & WhispernetClientFacade (HOT/COLD Saturation Control)", TestGroupHotColdSaturationControlAsync);
        await RunTestAsync("2.11 GroupMeshService (Group-Scoped Ban + Shared Connection Preservation + ComposerBlock)", TestGroupScopedBanAndComposerBlockAsync);
        await RunTestAsync("2.12 WhispernetClientFacade (Add/Remove Moderator + Moderator-First Sync Order)", TestModeratorFacadeAndSyncOrderAsync);
        await RunTestAsync("2.13 ConnectionBudgetConfig & HybernatingMode ActiveView Cap (2)", TestHybernatingModeActiveViewCapAsync);
        await RunTestAsync("2.14 WhispernetDaemonHost HybernatingMode SQLite Buffer & Outbound Rate Limit", TestDaemonHybernatingGroupRelayAndSqliteBufferAsync);
        await RunTestAsync("2.15 Daemon Group Peer Discovery & Referral (Option A Online-First)", TestDaemonGroupPeerReferralOptionAAsync);
        await RunTestAsync("2.16 Partitioned Group Digest Sync (Manifest / Moderators / Members)", TestPartitionedGroupDigestSyncAsync);

        // Niveau 3 : Réseau réel Iroh QUIC + Mainline DHT (par NodeId seul)
        await RunTestAsync("3.1 Iroh QUIC + Discovery All (GroupMeshService 1-to-1)", TestRealIrohMainlineDhtDirectMessagingAsync);
        await RunTestAsync("3.2 Iroh QUIC + Mainline DHT SEULE (sans mDNS ni n0_dns)", TestRealIrohMainlineDhtIsolatedAsync);
        await RunTestAsync("3.3 Invite Link (Mods-Only + Pre-Approval) + Live Iroh Join/Sync", TestLiveInvitationLinkAndPreApprovalAsync);
        await RunTestAsync("3.4 ChatDAG Batched Topological Slice Sync (Stream 0x02, 500/batch)", TestLiveDagTopologicalSliceSyncAsync);
        await RunTestAsync("3.5 1-on-1 Live QUIC ACK + Typing + PRoPHET Blind-Tagged Relay Fallback", TestLiveDirectMessagingAckAndDtnFallbackAsync);
        await RunTestAsync("3.6 WhispernetDaemonHost Unattended Blind DTN Relay & Watch-Tag Claim", TestDaemonUnattendedBlindRelayAsync);
        await RunTestAsync("3.7 Two WhispernetDaemonHost Instances Live TrustedPeer & Group Sync", TestTwoDaemonsTrustedPeerAndGroupSyncAsync);

        Console.WriteLine("\nTOUS LES TESTS ONT RÉUSSI AVEC SUCCÈS !");
        return 0;
    }

    private static void RunTest(string name, Action test)
    {
        Console.Write($"[TEST] {name} ... ");
        test();
        Console.WriteLine("OK");
    }

    private static async Task RunTestAsync(string name, Func<Task> test)
    {
        Console.Write($"[TEST] {name} ... ");
        await test();
        Console.WriteLine("OK");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Assertion échouée : {message}");
        }
    }

    // =========================================================================
    // Mini-Simulateur Sans-I/O en mémoire
    // =========================================================================
    private sealed class InMemoryCluster
    {
        public Dictionary<NodeId, NodeState> Nodes { get; } = new();
        public Dictionary<NodeId, List<(MsgId Id, byte[] Payload)>> Delivered { get; } = new();
        public HashSet<NodeId> DeadNodes { get; } = new();
        public List<(NodeId From, NodeId To, NetworkMessage Msg)> NetworkQueue { get; } = new();
        public Random Rng { get; } = new(42);

        public NodeState AddNode(string id, NodeRole role = NodeRole.Peer, HyParViewConfig? hpvConfig = null)
        {
            var nodeId = new NodeId(id);
            var state = new NodeState(nodeId, role, hpvConfig);
            Nodes[nodeId] = state;
            Delivered[nodeId] = new List<(MsgId, byte[])>();
            return state;
        }

        public void Dispatch(NodeId origin, IReadOnlyList<OutAction> actions)
        {
            foreach (OutAction action in actions)
            {
                switch (action)
                {
                    case OutAction.Send send:
                        if (!DeadNodes.Contains(send.Target) && !DeadNodes.Contains(origin))
                        {
                            NetworkQueue.Add((origin, send.Target, send.Message));
                        }
                        break;
                    case OutAction.DeliverToApp del:
                        Delivered[origin].Add((del.MessageId, del.Payload));
                        break;
                }
            }
        }

        public void PumpAllMessages(int maxSteps = 500)
        {
            int steps = 0;
            while (NetworkQueue.Count > 0 && steps++ < maxSteps)
            {
                var (from, to, msg) = NetworkQueue[0];
                NetworkQueue.RemoveAt(0);

                if (DeadNodes.Contains(from) || DeadNodes.Contains(to))
                {
                    continue;
                }

                if (Nodes.TryGetValue(to, out NodeState? targetState))
                {
                    var actions = NodeOrchestrator.OnReceiveMessage(targetState, from, msg, Rng);
                    Dispatch(to, actions);
                }
            }
        }

        public void TriggerTimerAll(TimerKind timer)
        {
            foreach (var (id, state) in Nodes)
            {
                if (!DeadNodes.Contains(id))
                {
                    Dispatch(id, NodeOrchestrator.OnTimerExpired(state, timer, Rng));
                }
            }
        }
    }

    // =========================================================================
    // NIVEAU 1 : Tests Sans-I/O
    // =========================================================================
    private static void TestHyParViewJoinAndShuffle()
    {
        var cluster = new InMemoryCluster();
        var cfg = new HyParViewConfig { MaxActiveViewSize = 3, MaxPassiveViewSize = 10, ActiveRandomWalkLength = 3 };

        var nodeA = cluster.AddNode("A", NodeRole.MeetingPoint, cfg);
        string[] others = ["B", "C", "D", "E", "F"];

        foreach (string name in others)
        {
            var n = cluster.AddNode(name, NodeRole.Peer, cfg);
            cluster.Dispatch(n.HyParView.SelfId, NodeOrchestrator.InitiateJoin(n, nodeA.HyParView.SelfId));
            cluster.PumpAllMessages();
        }

        cluster.TriggerTimerAll(new TimerKind.ShuffleTimer());
        cluster.PumpAllMessages();

        foreach (var (id, state) in cluster.Nodes)
        {
            Assert(state.HyParView.ActiveView.Count > 0, $"Le nœud {id} a une ActiveView vide.");
            Assert(state.CheckConsistencyInvariant(), $"Invariant HyParView/Plumtree violé sur {id}.");
        }
    }

    private static void TestPlumtreeBroadcastPruneAndCrashRecovery()
    {
        var cluster = new InMemoryCluster();
        var cfg = new HyParViewConfig { MaxActiveViewSize = 4, MaxPassiveViewSize = 10 };

        var a = cluster.AddNode("A", NodeRole.Peer, cfg);
        var b = cluster.AddNode("B", NodeRole.Peer, cfg);
        var c = cluster.AddNode("C", NodeRole.Peer, cfg);
        var d = cluster.AddNode("D", NodeRole.Peer, cfg);
        var e = cluster.AddNode("E", NodeRole.Peer, cfg);

        // Former un maillage dense initial (tous en Eager au départ)
        void Link(NodeState x, NodeState y)
        {
            x.HyParView.ActiveView.Add(y.HyParView.SelfId);
            y.HyParView.ActiveView.Add(x.HyParView.SelfId);
            PlumtreeEngine.OnNeighborUp(x.Plumtree, y.HyParView.SelfId);
            PlumtreeEngine.OnNeighborUp(y.Plumtree, x.HyParView.SelfId);
        }

        Link(a, b);
        Link(a, c);
        Link(b, c);
        Link(b, e);
        Link(c, d);
        Link(d, e);

        // 1. Diffusion M1 : tous reçoivent M1 exactement 1 fois, et PRUNE élague les doublons
        byte[] m1 = Encoding.UTF8.GetBytes("Message M1");
        cluster.Dispatch(a.HyParView.SelfId, NodeOrchestrator.BroadcastMessage(a, new MsgId("M1"), m1));
        cluster.PumpAllMessages();

        foreach (var (id, list) in cluster.Delivered)
        {
            if (id == a.HyParView.SelfId) continue;
            Assert(list.Count(x => x.Id == new MsgId("M1")) == 1, $"M1 non reçu exactement 1 fois sur {id}.");
        }

        bool anyLazyCreated = cluster.Nodes.Values.Any(n => n.Plumtree.LazyPeers.Count > 0);
        Assert(anyLazyCreated, "Aucun pair n'est passé en Lazy après réception de doublons (PRUNE).");

        // 2. Crash brutal de B -> notification OnConnectionLost sur ses voisins
        cluster.DeadNodes.Add(b.HyParView.SelfId);
        foreach (var (id, state) in cluster.Nodes)
        {
            if (id != b.HyParView.SelfId && state.HyParView.ActiveView.Contains(b.HyParView.SelfId))
            {
                cluster.Dispatch(id, NodeOrchestrator.OnConnectionLost(state, b.HyParView.SelfId, cluster.Rng));
            }
        }
        cluster.PumpAllMessages();

        // 3. Diffusion M2 + Flush LazyPushTimer + Timeout IHaveTimer -> réparation par GRAFT
        byte[] m2 = Encoding.UTF8.GetBytes("Message M2 après crash");
        cluster.Dispatch(a.HyParView.SelfId, NodeOrchestrator.BroadcastMessage(a, new MsgId("M2"), m2));
        cluster.PumpAllMessages();

        cluster.TriggerTimerAll(new TimerKind.LazyPushTimer());
        cluster.PumpAllMessages();

        cluster.TriggerTimerAll(new TimerKind.IHaveTimer(new MsgId("M2")));
        cluster.PumpAllMessages();

        foreach (var (id, list) in cluster.Delivered)
        {
            if (id == a.HyParView.SelfId || id == b.HyParView.SelfId) continue;
            Assert(list.Count(x => x.Id == new MsgId("M2")) == 1, $"M2 manquant après réparation Plumtree sur {id}.");
        }
    }

    private static void TestPeerCacheOrderToleranceAndStaleFallback()
    {
        var now = DateTimeOffset.UtcNow;
        var cfg = new HyParViewConfig
        {
            MaxActiveViewSize = 4,
            MaxPassiveViewSize = 10,
            MaxConsecutiveFailuresBeforeEviction = 5,
            PeerCacheMaxAge = TimeSpan.FromDays(7),
            AllowStaleFallbackWhenCacheEmpty = true
        };
        var state = new HyParViewState(new NodeId("SELF"), NodeRole.Peer, cfg);

        var entries = new[]
        {
            new CachedPeerEntry(new NodeId("OLD_PEER"), NodeRole.Peer, null, now.AddDays(-3), SuccessCount: 2, ConsecutiveFailures: 0),
            new CachedPeerEntry(new NodeId("RECENT_PEER"), NodeRole.Peer, null, now.AddMinutes(-5), SuccessCount: 10, ConsecutiveFailures: 0),
            new CachedPeerEntry(new NodeId("PROBATION_PEER"), NodeRole.Peer, null, now.AddMinutes(-2), SuccessCount: 4, ConsecutiveFailures: 2),
            new CachedPeerEntry(new NodeId("MEETING_PI"), NodeRole.MeetingPoint, null, now.AddDays(-20), SuccessCount: 50, ConsecutiveFailures: 0),
        };

        var sorted = PeerCacheEngine.SortByPriority(entries);
        Assert(sorted[0].NodeId == new NodeId("MEETING_PI"), "MeetingPoint doit être 1er.");
        Assert(sorted[1].NodeId == new NodeId("RECENT_PEER"), "Pair sain récent doit être 2e.");
        Assert(sorted[2].NodeId == new NodeId("OLD_PEER"), "Pair sain plus ancien doit être 3e.");
        Assert(sorted[3].NodeId == new NodeId("PROBATION_PEER"), "Pair en probation (échecs récents) doit être en dernier.");

        // Tolérance : 4 échecs gardent le pair, 5e échec l'évince (sauf MeetingPoint)
        var actions = new List<OutAction>();
        for (int i = 0; i < 4; i++)
        {
            PeerCacheEngine.RecordPeerFailure(state, new NodeId("FLAKY"), now.AddMinutes(i), actions);
            Assert(state.PeerCacheMetadata.ContainsKey(new NodeId("FLAKY")), $"FLAKY ne doit pas être évincé à l'échec {i + 1}.");
        }
        PeerCacheEngine.RecordPeerFailure(state, new NodeId("FLAKY"), now.AddMinutes(5), actions);
        Assert(!state.PeerCacheMetadata.ContainsKey(new NodeId("FLAKY")), "FLAKY doit être évincé au 5e échec consécutif.");

        // MeetingPoint immunisé même après 6 échecs
        state.KnownRoles[new NodeId("MEETING_PI")] = NodeRole.MeetingPoint;
        for (int i = 0; i < 6; i++)
        {
            PeerCacheEngine.RecordPeerFailure(state, new NodeId("MEETING_PI"), now.AddMinutes(i), actions);
        }
        Assert(state.PeerCacheMetadata.ContainsKey(new NodeId("MEETING_PI")), "MeetingPoint ne doit jamais être évincé.");

        // Historique 100 % périmé (> 7 jours) -> Grace Fallback
        var staleState = new HyParViewState(new NodeId("SELF2"), NodeRole.Peer, cfg);
        var staleOnly = new[]
        {
            new CachedPeerEntry(new NodeId("VETERAN"), NodeRole.Peer, null, now.AddDays(-20), SuccessCount: 15)
        };
        PeerCacheEngine.HydrateFromPeerCache(staleState, staleOnly, now);
        Assert(staleState.PassiveView.Contains(new NodeId("VETERAN")), "Grace Fallback doit conserver VETERAN pour 1 essai.");
        Assert(staleState.PeerCacheMetadata[new NodeId("VETERAN")].ConsecutiveFailures == 4, "Grace Fallback doit placer VETERAN à Max-1 échecs.");
    }

    private static void TestPartitionHealingAntiIslands()
    {
        var cluster = new InMemoryCluster();
        var cfg = new HyParViewConfig { MaxActiveViewSize = 3, MaxPassiveViewSize = 10 };

        // Îlot 1 : A, B, C
        var a = cluster.AddNode("A", NodeRole.Peer, cfg);
        var b = cluster.AddNode("B", NodeRole.Peer, cfg);
        var c = cluster.AddNode("C", NodeRole.Peer, cfg);

        // Îlot 2 : D, E, F
        var d = cluster.AddNode("D", NodeRole.Peer, cfg);
        var e = cluster.AddNode("E", NodeRole.Peer, cfg);
        var f = cluster.AddNode("F", NodeRole.Peer, cfg);

        void Link(NodeState x, NodeState y)
        {
            x.HyParView.ActiveView.Add(y.HyParView.SelfId);
            y.HyParView.ActiveView.Add(x.HyParView.SelfId);
            x.HyParView.SeenNodesInCurrentEpoch.Add(y.HyParView.SelfId);
            y.HyParView.SeenNodesInCurrentEpoch.Add(x.HyParView.SelfId);
        }

        Link(a, b); Link(b, c); Link(c, a);
        Link(d, e); Link(e, f); Link(f, d);

        // C a un vieux souvenir de D dans son PeerCache (hors de son îlot courant)
        c.HyParView.PeerCacheMetadata[d.HyParView.SelfId] =
            new CachedPeerEntry(d.HyParView.SelfId, NodeRole.Peer, null, DateTimeOffset.UtcNow.AddHours(-2), SuccessCount: 3);

        // Déclencher PartitionHealTimer sur C -> envoie un Shuffle inter-îlots vers D via DHT
        var healActions = NodeOrchestrator.OnTimerExpired(c, new TimerKind.PartitionHealTimer(), cluster.Rng);
        Assert(healActions.Any(act => act is OutAction.Connect { Target: var t, AllowDhtLookup: true } && t == d.HyParView.SelfId),
            "PartitionHeal doit émettre Connect(D, AllowDhtLookup: true).");

        cluster.Dispatch(c.HyParView.SelfId, healActions);
        cluster.PumpAllMessages();

        // Vérifier qu'au moins un nœud de l'Îlot 2 (D, E ou F) a intégré un nœud de l'Îlot 1 (A, B ou C) dans sa PassiveView
        bool island2LearnedIsland1 = new[] { d, e, f }.Any(n =>
            n.HyParView.PassiveView.Contains(a.HyParView.SelfId)
            || n.HyParView.PassiveView.Contains(b.HyParView.SelfId)
            || n.HyParView.PassiveView.Contains(c.HyParView.SelfId));

        Assert(island2LearnedIsland1,
            "Les Vues Passives des deux îlots doivent s'être fusionnées après PartitionHeal.");
    }

    // =========================================================================
    // NIVEAU 2 : Intégration SQLite réelle
    // =========================================================================
    private static async Task TestSqlitePeerCacheRepositoryAsync()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"whispernet_test_{Guid.NewGuid():N}.db");
        try
        {
            var repo = new SqlitePeerCacheRepository(dbPath);
            await repo.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            var entries = new[]
            {
                new CachedPeerEntry(new NodeId("P_OLD"), NodeRole.Peer, "t1", now.AddDays(-10), SuccessCount: 1),
                new CachedPeerEntry(new NodeId("P_FRESH"), NodeRole.Peer, "t2", now.AddMinutes(-1), SuccessCount: 5),
                new CachedPeerEntry(new NodeId("P_FAIL"), NodeRole.Peer, "t3", now.AddMinutes(-2), SuccessCount: 1, ConsecutiveFailures: 5),
                new CachedPeerEntry(new NodeId("P_MP"), NodeRole.MeetingPoint, "t4", now.AddDays(-30), SuccessCount: 20, ConsecutiveFailures: 8),
            };

            await repo.ApplyCacheUpdateAsync(entries, Array.Empty<NodeId>());
            var loaded = await repo.LoadCachedPeersAsync();
            Assert(loaded.Count == 4, $"Attendu 4 entrées, obtenu {loaded.Count}.");
            Assert(loaded[0].NodeId == new NodeId("P_MP"), "SQLite doit retourner MeetingPoint en premier.");
            Assert(loaded[1].NodeId == new NodeId("P_FRESH"), "SQLite doit retourner le pair frais en 2e.");

            int pruned = await repo.PruneExpiredAndFailedPeersAsync(now, TimeSpan.FromDays(7), maxConsecutiveFailures: 5);
            Assert(pruned == 2, $"Attendu 2 pairs purgés (P_OLD et P_FAIL), obtenu {pruned}.");

            var afterPrune = await repo.LoadCachedPeersAsync();
            Assert(afterPrune.Count == 2, "Il doit rester P_MP (protégé) et P_FRESH.");
            Assert(afterPrune.Any(e => e.NodeId == new NodeId("P_MP")), "MeetingPoint ne doit pas être purgé par SQLite.");
        }
        finally
        {
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    // =========================================================================
    // NIVEAU 3 : Test Réseau Réel Iroh QUIC + Mainline DHT (par NodeId seul)
    // =========================================================================
    private static async Task TestRealIrohMainlineDhtDirectMessagingAsync()
    {
        const string alpn = "/whispernet/direct-test/1";
        using var aliceTransport = IrohEndpointAdapter.CreateAndBind(alpn: alpn, enableRelay: true, onlineTimeoutMs: 3000);
        using var bobTransport = IrohEndpointAdapter.CreateAndBind(alpn: alpn, enableRelay: true, onlineTimeoutMs: 3000);

        var aliceDirect = new GroupMeshService(aliceTransport);
        var bobDirect = new GroupMeshService(bobTransport);

        var bobReceivedTcs = new TaskCompletionSource<DirectChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        bobDirect.MessageReceived += msg => bobReceivedTcs.TrySetResult(msg);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        bobTransport.StartAcceptLoop(bobDirect.HandleIncomingPayload, cts.Token);

        // Alice ne connaît QUE le NodeId de Bob (aucun ticket fourni) -> résolution via Mainline DHT / Pkarr / mDNS
        aliceDirect.RegisterConversation("room-1to1", new[] { bobTransport.SelfId });
        var sendResults = await aliceDirect.SendMessageAsync("room-1to1", "Alice", "Salut Bob via Mainline DHT !", cts.Token);

        Assert(sendResults.TryGetValue(bobTransport.SelfId, out bool sentOk) && sentOk,
            "L'envoi 1-to-1 d'Alice vers le NodeId de Bob via Iroh/DHT a échoué.");

        DirectChatMessage received = await bobReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert(received.Content == "Salut Bob via Mainline DHT !", $"Contenu inattendu : {received.Content}");
        Assert(received.SenderId == aliceTransport.SelfId, "SenderId incorrect.");
    }

    private static async Task TestRealIrohMainlineDhtIsolatedAsync()
    {
        const string alpn = "/whispernet/dht-only-test/1";
        // (DiscoveryConfig)4 correspond à DiscoveryConfig::MainlineDht dans notre binaire natif :
        // AUCUN serveur DNS/Pkarr de n0, AUCUN mDNS local -> 100 % BitTorrent Mainline DHT !
        const N0.IrohNet.DiscoveryConfig mainlineDhtOnly = (N0.IrohNet.DiscoveryConfig)4;

        using var aliceTransport = IrohEndpointAdapter.CreateAndBind(
            alpn: alpn, enableRelay: true, onlineTimeoutMs: 5000, discoveryConfig: mainlineDhtOnly);
        using var bobTransport = IrohEndpointAdapter.CreateAndBind(
            alpn: alpn, enableRelay: true, onlineTimeoutMs: 5000, discoveryConfig: mainlineDhtOnly);

        var aliceDirect = new GroupMeshService(aliceTransport);
        var bobDirect = new GroupMeshService(bobTransport);

        var bobReceivedTcs = new TaskCompletionSource<DirectChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        bobDirect.MessageReceived += msg => bobReceivedTcs.TrySetResult(msg);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        bobTransport.StartAcceptLoop(bobDirect.HandleIncomingPayload, cts.Token);

        // Laisser le temps à Bob de publier son paquet Pkarr BEP-44 sur la Mainline DHT
        await Task.Delay(TimeSpan.FromSeconds(4), cts.Token);

        aliceDirect.RegisterConversation("room-dht-only", new[] { bobTransport.SelfId });
        var sendResults = await aliceDirect.SendMessageAsync("room-dht-only", "Alice", "Preuve Mainline DHT pure !", cts.Token);

        Assert(sendResults.TryGetValue(bobTransport.SelfId, out bool sentOk) && sentOk,
            "L'envoi 1-to-1 via Mainline DHT pure (sans mDNS ni n0_dns) a échoué.");

        DirectChatMessage received = await bobReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert(received.Content == "Preuve Mainline DHT pure !", $"Contenu inattendu : {received.Content}");
    }

    // =========================================================================
    // NIVEAU 2.2 : Création de compte sécurisée (.App)
    // =========================================================================
    private static async Task TestAccountServiceAsync()
    {
        // Vérification de la résolution multiplateforme des chemins
        string defaultDataDir = WhispernetPaths.GetDataDirectory();
        if (OperatingSystem.IsWindows())
        {
            Assert(defaultDataDir.EndsWith("Whispernet", StringComparison.Ordinal),
                $"Unexpected Windows data path: {defaultDataDir}");
        }
        else
        {
            Assert(defaultDataDir.EndsWith(Path.Combine(".local", "share", "whispernet"), StringComparison.Ordinal) ||
                   defaultDataDir.EndsWith("whispernet", StringComparison.Ordinal),
                $"Unexpected Linux data path: {defaultDataDir}");
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_acc_test_{Guid.NewGuid():N}");
        try
        {
            var service = new AccountService(tempRoot);

            // 1. Compte protégé par mot de passe
            AccountProfile alice = await service.CreateAccountAsync("Alice", "MySuperSecretPassword!2026");
            Assert(alice.AuthorId.IsValid, "AuthorId must be a valid 64-char hex SHA-256.");
            Assert(alice.IsPasswordProtected, "Alice account must be marked as password-protected.");

            byte[] pubSpki = Convert.FromBase64String(alice.PublicKeySpkiBase64);
            string expectedAuthorId = Convert.ToHexStringLower(SHA256.HashData(pubSpki));
            Assert(alice.AuthorId.Value == expectedAuthorId, "AuthorId must match SHA-256 of SPKI public key.");

            string aliceDir = WhispernetPaths.GetAccountDirectory(alice.AuthorId, tempRoot);
            Assert(File.Exists(Path.Combine(aliceDir, "profile.json")), "Missing profile.json.");
            Assert(File.Exists(Path.Combine(aliceDir, "identity.key.enc")), "Missing identity.key.enc.");
            Assert(File.Exists(Path.Combine(aliceDir, "folder.dek.enc")), "Missing folder.dek.enc.");
            Assert(!File.Exists(Path.Combine(aliceDir, "identity.key")), "No plaintext key file should exist.");

            // Mauvais mot de passe -> doit lever CryptographicException
            bool wrongPasswordRejected = false;
            try
            {
                using var _ = await service.UnlockAccountAsync(alice.AuthorId, "WrongPassword");
            }
            catch (CryptographicException)
            {
                wrongPasswordRejected = true;
            }
            Assert(wrongPasswordRejected, "Wrong password must be rejected by AES-GCM.");

            // Bon mot de passe -> déverrouillage, signature et coffre chiffré
            using (AccountSession session = await service.UnlockAccountAsync(alice.AuthorId, "MySuperSecretPassword!2026"))
            {
                Assert(session.IsFolderEncrypted, "Password-protected session must enable folder encryption.");
                byte[] message = Encoding.UTF8.GetBytes("Message signed by Alice");
                byte[] sig = service.SignData(session, message);
                Assert(service.VerifySignature(pubSpki, message, sig), "ECDSA P-256 signature must be valid.");

                byte[] secretNote = Encoding.UTF8.GetBytes("Confidential vault content");
                await service.WriteVaultFileAsync(session, "notes/secret.txt", secretNote);

                string diskPath = Path.Combine(aliceDir, "vault", "notes", "secret.txt");
                byte[] diskBytes = await File.ReadAllBytesAsync(diskPath);
                Assert(!diskBytes.AsSpan().SequenceEqual(secretNote), "Vault file must not be stored in plaintext.");

                byte[] decryptedNote = await service.ReadVaultFileAsync(session, "notes/secret.txt");
                Assert(decryptedNote.AsSpan().SequenceEqual(secretNote), "Vault decryption must restore exact plaintext.");
            }

            // 2. Compte sans mot de passe (optionnel)
            AccountProfile bob = await service.CreateAccountAsync("Bob", password: null);
            Assert(!bob.IsPasswordProtected, "Bob account without password must have IsPasswordProtected = false.");
            using (AccountSession bobSession = await service.UnlockAccountAsync(bob.AuthorId))
            {
                Assert(!bobSession.IsFolderEncrypted, "Without password, folder encryption is disabled.");
                byte[] msg = Encoding.UTF8.GetBytes("Hello Bob");
                byte[] sig = service.SignData(bobSession, msg);
                Assert(service.VerifySignature(Convert.FromBase64String(bob.PublicKeySpkiBase64), msg, sig),
                    "Signature without password must be valid.");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static void TestAdaptiveTopologyHysteresis()
    {
        var state = new HyParViewState(new NodeId("self"), NodeRole.Peer, HyParViewConfig.AdaptiveGroupDefaults);
        var actions = new List<OutAction>();
        var rng = new Random(42);

        // 1. Add up to 16 peers -> stays in Full Mesh (<= 16)
        for (int i = 1; i <= 16; i++)
        {
            state.ActiveView.Add(new NodeId($"p{i}"));
        }
        HyParViewEngine.TrimActiveViewToEffectiveCapacity(state, actions, rng);
        Assert(!state.IsInPlumtreeOverlayMode, "At 16 online peers, must remain in Full Mesh.");
        Assert(state.EffectiveMaxActiveViewSize == 16, "EffectiveMaxActiveViewSize must be 16 in Full Mesh.");
        Assert(state.ActiveView.Count == 16, "All 16 peers must stay in ActiveView.");

        // 2. 17th peer joins (> 16) -> switches to Plumtree ceil(ln(18)) + 2 = 5
        state.ActiveView.Add(new NodeId("p17"));
        HyParViewEngine.TrimActiveViewToEffectiveCapacity(state, actions, rng);
        Assert(state.IsInPlumtreeOverlayMode, "At 17 online peers (>16), must switch to Plumtree overlay.");
        Assert(state.EffectiveMaxActiveViewSize == 5, $"Expected ceil(ln(18))+2=5, got {state.EffectiveMaxActiveViewSize}.");
        Assert(state.ActiveView.Count == 5, $"ActiveView must trim to 5, got {state.ActiveView.Count}.");
        Assert(state.PassiveView.Count == 12, $"Excess 12 peers must move to PassiveView, got {state.PassiveView.Count}.");

        // 3. Peers drop to 12 (hysteresis band 12..16) -> must STAY in Plumtree (no thrashing)
        while (state.KnownOnlinePeersCount > 12)
        {
            NodeId toRemove = state.PassiveView.First();
            state.PassiveView.Remove(toRemove);
        }
        HyParViewEngine.TrimActiveViewToEffectiveCapacity(state, actions, rng);
        Assert(state.KnownOnlinePeersCount == 12, "Expected 12 online peers.");
        Assert(state.IsInPlumtreeOverlayMode, "At 12 peers (not < 12), hysteresis must keep Plumtree mode.");

        // 4. Peers drop below 12 (11 peers) -> collapses back to Full Mesh
        state.PassiveView.Remove(state.PassiveView.First());
        HyParViewEngine.TrimActiveViewToEffectiveCapacity(state, actions, rng);
        Assert(state.KnownOnlinePeersCount == 11, "Expected 11 online peers.");
        Assert(!state.IsInPlumtreeOverlayMode, "Below 12 peers (< 12), must collapse back to Full Mesh.");
        Assert(state.EffectiveMaxActiveViewSize == 16, "EffectiveMaxActiveViewSize must return to 16.");
    }

    private static void TestGroupGovernancePhase1()
    {
        static bool VerifyEcdsa(ReadOnlySpan<byte> pubSpki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> sig)
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(pubSpki, out _);
            return ecdsa.VerifyData(data, sig, HashAlgorithmName.SHA256);
        }

        static GroupManifest SignManifest(ECDsa ownerKey, GroupManifest unsignedManifest)
        {
            byte[] sig = ownerKey.SignData(unsignedManifest.BuildSignableBytes(), HashAlgorithmName.SHA256);
            return unsignedManifest with { OwnerSignatureBase64 = Convert.ToBase64String(sig) };
        }

        static ModerationAction SignAction(ECDsa signerKey, ModerationAction unsignedAction)
        {
            byte[] sig = signerKey.SignData(unsignedAction.BuildSignableBytes(), HashAlgorithmName.SHA256);
            return unsignedAction with { SignatureBase64 = Convert.ToBase64String(sig) };
        }

        using var ownerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var modAKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var modBKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var userXKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        byte[] ownerPub = ownerKey.ExportSubjectPublicKeyInfo();
        byte[] modAPub = modAKey.ExportSubjectPublicKeyInfo();
        byte[] modBPub = modBKey.ExportSubjectPublicKeyInfo();
        byte[] userXPub = userXKey.ExportSubjectPublicKeyInfo();

        GroupId groupId = GroupId.FromOwnerPublicKeySpki(ownerPub);
        var modAId = new AuthorId(Convert.ToHexStringLower(SHA256.HashData(modAPub)));
        var modBId = new AuthorId(Convert.ToHexStringLower(SHA256.HashData(modBPub)));
        var userXId = new AuthorId(Convert.ToHexStringLower(SHA256.HashData(userXPub)));

        var mods = new Dictionary<AuthorId, string>
        {
            [modAId] = Convert.ToBase64String(modAPub),
            [modBId] = Convert.ToBase64String(modBPub)
        };

        GroupManifest v1 = SignManifest(ownerKey, new GroupManifest(
            groupId, Convert.ToBase64String(ownerPub), Version: 1, "Dev Group",
            IsPasswordProtected: false, null, null, null, IsTerminated: false,
            mods, DateTimeOffset.UtcNow, string.Empty));

        // 1. Reject forged manifest signed by a moderator instead of the Owner
        var state = new GroupGovernanceState(v1);
        GroupManifest forgedV2 = new(
            groupId, Convert.ToBase64String(ownerPub), Version: 2, "Hijacked",
            false, null, null, null, false, mods, DateTimeOffset.UtcNow,
            Convert.ToBase64String(modAKey.SignData(
                (v1 with { Version = 2, Title = "Hijacked" }).BuildSignableBytes(),
                HashAlgorithmName.SHA256)));
        Assert(!GroupGovernanceEngine.TryApplyManifest(state, forgedV2, VerifyEcdsa, out _),
            "Moderator must not be able to forge a GroupManifest.");

        // 2. Multi-moderator LWW convergence across out-of-order delivery
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ModerationAction admitX = SignAction(modAKey, new ModerationAction(
            groupId, 1, LamportClock: 1, userXId, Convert.ToBase64String(userXPub),
            new NodeId("node_x"), MemberStatus.Admitted, modAId, "Approved", now, string.Empty));
        ModerationAction silenceX = SignAction(modAKey, new ModerationAction(
            groupId, 1, LamportClock: 2, userXId, Convert.ToBase64String(userXPub),
            new NodeId("node_x"), MemberStatus.Silenced, modAId, "Spam", now.AddSeconds(1), string.Empty));
        ModerationAction banX = SignAction(modBKey, new ModerationAction(
            groupId, 1, LamportClock: 3, userXId, Convert.ToBase64String(userXPub),
            new NodeId("node_x"), MemberStatus.Banned, modBId, "Abuse", now.AddSeconds(2), string.Empty));

        var peer1State = new GroupGovernanceState(v1);
        var peer2State = new GroupGovernanceState(v1);

        // Peer 1 receives in order: admit -> silence -> ban
        Assert(GroupGovernanceEngine.TryApplyModerationAction(peer1State, admitX, VerifyEcdsa, out _, out _), "peer1 admit");
        Assert(GroupGovernanceEngine.CanAuthorPost(peer1State, userXId), "Admitted user must be able to post.");
        Assert(GroupGovernanceEngine.TryApplyModerationAction(peer1State, silenceX, VerifyEcdsa, out _, out _), "peer1 silence");
        Assert(!GroupGovernanceEngine.CanAuthorPost(peer1State, userXId) && GroupGovernanceEngine.CanAuthorReceive(peer1State, userXId),
            "Silenced user cannot post but can receive.");
        Assert(GroupGovernanceEngine.TryApplyModerationAction(peer1State, banX, VerifyEcdsa, out var banActions, out _), "peer1 ban");
        Assert(!GroupGovernanceEngine.CanAuthorReceive(peer1State, userXId), "Banned user cannot receive.");
        Assert(banActions.Any(a => a is OutAction.CloseConnection c && c.Target == new NodeId("node_x")),
            "Ban must emit CloseConnection for target NodeId.");

        // Peer 2 receives in reverse order: ban -> silence -> admit
        Assert(GroupGovernanceEngine.TryApplyModerationAction(peer2State, banX, VerifyEcdsa, out _, out _), "peer2 ban");
        Assert(GroupGovernanceEngine.TryApplyModerationAction(peer2State, silenceX, VerifyEcdsa, out _, out _), "peer2 silence");
        Assert(GroupGovernanceEngine.TryApplyModerationAction(peer2State, admitX, VerifyEcdsa, out _, out _), "peer2 admit");

        Assert(peer1State.GetMemberStatus(userXId) == MemberStatus.Banned, "Peer1 must converge to Banned.");
        Assert(peer2State.GetMemberStatus(userXId) == MemberStatus.Banned, "Peer2 must converge to Banned.");
        Assert(peer1State.ComputeModerationStateHash() == peer2State.ComputeModerationStateHash(),
            "Both peers must converge to identical ModerationStateHash.");

        // 3. Revoked moderator & termination tombstone
        var modsWithoutB = new Dictionary<AuthorId, string> { [modAId] = Convert.ToBase64String(modAPub) };
        GroupManifest v2 = SignManifest(ownerKey, v1 with { Version = 2, ModeratorPublicKeysSpkiBase64 = modsWithoutB });
        Assert(GroupGovernanceEngine.TryApplyManifest(peer1State, v2, VerifyEcdsa, out _), "Owner v2 update must succeed.");

        ModerationAction revokedAction = SignAction(modBKey, new ModerationAction(
            groupId, 2, LamportClock: 4, userXId, Convert.ToBase64String(userXPub),
            null, MemberStatus.Admitted, modBId, "Backdoor", now.AddSeconds(5), string.Empty));
        Assert(!GroupGovernanceEngine.TryApplyModerationAction(peer1State, revokedAction, VerifyEcdsa, out _, out _),
            "Revoked moderator must be rejected.");

        GroupManifest v3Terminate = SignManifest(ownerKey, v2 with { Version = 3, IsTerminated = true });
        Assert(GroupGovernanceEngine.TryApplyManifest(peer1State, v3Terminate, VerifyEcdsa, out _), "Termination must apply.");
        GroupManifest v4Revive = SignManifest(ownerKey, v3Terminate with { Version = 4, IsTerminated = false });
        Assert(!GroupGovernanceEngine.TryApplyManifest(peer1State, v4Revive, VerifyEcdsa, out _),
            "Termination tombstone must be irreversible.");
    }

    private static void TestGovernanceDagReplayAndCompaction()
    {
        static bool VerifyEcdsa(ReadOnlySpan<byte> pubSpki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> sig)
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(pubSpki, out _);
            return ecdsa.VerifyData(data, sig, HashAlgorithmName.SHA256);
        }

        static ModerationAction SignAction(ECDsa key, ModerationAction unsigned)
        {
            byte[] sig = key.SignData(unsigned.BuildSignableBytes(), HashAlgorithmName.SHA256);
            return unsigned with { SignatureBase64 = Convert.ToBase64String(sig) };
        }

        using var groupKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var modBKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var aliceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        byte[] groupPub = groupKey.ExportSubjectPublicKeyInfo();
        byte[] modBPub = modBKey.ExportSubjectPublicKeyInfo();
        byte[] alicePub = aliceKey.ExportSubjectPublicKeyInfo();

        GroupId groupId = GroupId.FromOwnerPublicKeySpki(groupPub);
        var ownerAuthorId = new AuthorId(groupId.Value);
        var modBId = new AuthorId(Convert.ToHexStringLower(SHA256.HashData(modBPub)));
        var aliceId = new AuthorId(Convert.ToHexStringLower(SHA256.HashData(alicePub)));

        var mods = new Dictionary<AuthorId, string> { [modBId] = Convert.ToBase64String(modBPub) };
        var unsignedManifest = new GroupManifest(
            groupId, Convert.ToBase64String(groupPub), 1, "DAG Mod Room",
            false, null, null, null, false, mods, DateTimeOffset.UtcNow, string.Empty);
        GroupManifest manifest = unsignedManifest with
        {
            OwnerSignatureBase64 = Convert.ToBase64String(groupKey.SignData(unsignedManifest.BuildSignableBytes(), HashAlgorithmName.SHA256))
        };

        DateTimeOffset t0 = DateTimeOffset.UtcNow;

        // 1. ModB admits Alice at clock=1
        ModerationAction admitAlice = SignAction(modBKey, new ModerationAction(
            groupId, 1, LamportClock: 1, aliceId, Convert.ToBase64String(alicePub),
            new NodeId("node_alice"), MemberStatus.Admitted, modBId, "Welcome", t0, string.Empty));

        // 2. Owner demotes ModB at clock=2, while ModB goes rogue and bans Alice at clock=2 (even backdating IssuedAtUtc!)
        ModerationAction demoteModB = SignAction(groupKey, new ModerationAction(
            groupId, 1, LamportClock: 2, modBId, Convert.ToBase64String(modBPub),
            null, MemberStatus.Unknown, ownerAuthorId, "Demoted", t0.AddSeconds(5), string.Empty,
            Parents: new[] { admitAlice.ComputeActionId() },
            Kind: GovernanceActionKind.DemoteModerator));

        ModerationAction rogueBanAlice = SignAction(modBKey, new ModerationAction(
            groupId, 1, LamportClock: 2, aliceId, Convert.ToBase64String(alicePub),
            new NodeId("node_alice"), MemberStatus.Banned, modBId, "Rogue ban", t0.AddMinutes(-10), string.Empty,
            Parents: new[] { admitAlice.ComputeActionId() },
            Kind: GovernanceActionKind.MemberModeration));

        // Peer receives admitAlice, THEN rogueBanAlice (before demotion arrives!)
        var peerState = new GroupGovernanceState(manifest);
        Assert(GroupGovernanceEngine.TryApplyModerationAction(peerState, admitAlice, VerifyEcdsa, out _, out _), "Admit failed");
        Assert(GroupGovernanceEngine.TryApplyModerationAction(peerState, rogueBanAlice, VerifyEcdsa, out _, out _), "Rogue ban ingest failed");
        Assert(peerState.GetMemberStatus(aliceId) == MemberStatus.Banned, "Before demotion arrives, Alice is temporarily Banned.");

        // Now demoteModB arrives late -> DAG sorts demoteModB BEFORE rogueBanAlice -> rogueBanAlice is voided on replay!
        Assert(GroupGovernanceEngine.TryApplyModerationAction(peerState, demoteModB, VerifyEcdsa, out _, out _), "Demote ingest failed");
        Assert(peerState.GetMemberStatus(aliceId) == MemberStatus.Admitted,
            "Late demotion must undo ModB's rogue ban and restore Alice to Admitted!");
        Assert(!peerState.ActiveModerators.ContainsKey(modBId), "ModB must no longer be an active moderator.");

        // 3. Test Log Compaction: add 60 newer actions and compact old superseded/voided ones
        for (ulong c = 3; c <= 65; c++)
        {
            ModerationAction refresh = SignAction(groupKey, new ModerationAction(
                groupId, 1, LamportClock: c, aliceId, Convert.ToBase64String(alicePub),
                new NodeId("node_alice"), MemberStatus.Admitted, ownerAuthorId, "Refresh", t0.AddSeconds(c), string.Empty,
                Parents: peerState.PrepareNextGovernanceContext().Parents));
            Assert(GroupGovernanceEngine.TryApplyModerationAction(peerState, refresh, VerifyEcdsa, out _, out _), "Refresh failed");
        }

        string hashBeforeCompact = peerState.ComputeModerationStateHash();
        int pruned = GroupGovernanceEngine.CompactGovernanceLog(peerState, recentWindow: 10);
        Assert(pruned > 0, "CompactGovernanceLog must prune superseded/voided historical events.");
        Assert(peerState.ComputeModerationStateHash() == hashBeforeCompact,
            "Compaction must preserve the exact derived ModerationStateHash.");
    }

    // =========================================================================
    // NIVEAU 2.3 : Gouvernance de groupe (.App) + Anti-Entropie + Repli Non-Ami
    // =========================================================================
    private static async Task TestGroupGovernancePhase2Async()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_grp2_test_{Guid.NewGuid():N}");
        try
        {
            var accountService = new AccountService(tempRoot);
            var govService = new GroupGovernanceService(accountService);

            AccountProfile aliceProf = await accountService.CreateAccountAsync("Alice", "AlicePwd!2026");
            AccountProfile bobProf = await accountService.CreateAccountAsync("Bob", null);
            AccountProfile charlieProf = await accountService.CreateAccountAsync("Charlie", null);
            AccountProfile bob2Prof = await accountService.CreateAccountAsync("Bob2", null);

            using AccountSession alice = await accountService.UnlockAccountAsync(aliceProf.AuthorId, "AlicePwd!2026");
            using AccountSession bob = await accountService.UnlockAccountAsync(bobProf.AuthorId);
            using AccountSession charlie = await accountService.UnlockAccountAsync(charlieProf.AuthorId);
            using AccountSession bob2 = await accountService.UnlockAccountAsync(bob2Prof.AuthorId);

            // 1. Alice creates two independent groups -> distinct GroupIds (dedicated per-group ECDSA P-256 keys)
            GroupGovernanceState groupA = await govService.CreateGroupAsync(
                alice, "Room Alpha", joinPassword: "JoinSecret!42", creatorNodeId: new NodeId("node_alice"));
            GroupGovernanceState groupB = await govService.CreateGroupAsync(
                alice, "Room Beta", joinPassword: null, creatorNodeId: new NodeId("node_alice"));

            Assert(groupA.GroupId != groupB.GroupId, "Two groups by the same creator must have distinct GroupIds.");
            Assert(groupA.GroupId.Value != aliceProf.AuthorId.Value, "GroupId must be independent of creator's AuthorId.");
            Assert(groupA.GetMemberStatus(aliceProf.AuthorId) == MemberStatus.Admitted, "Creator must be Admitted.");

            // Reload from encrypted vault
            GroupGovernanceState reloadedA = await govService.LoadGroupFromVaultAsync(alice, groupA.GroupId);
            Assert(reloadedA.CurrentManifest.Title == "Room Alpha", "Reloaded manifest title mismatch.");

            // 2. JoinApprovalRequest with wrong/right password -> Pending queue -> Accept
            JoinApprovalRequest badReq = govService.CreateJoinApprovalRequest(
                bob, groupA.GroupId, new NodeId("node_bob"), joinPassword: "WrongPassword");
            Assert(!govService.TryProcessJoinApprovalRequest(groupA, badReq, out _),
                "Wrong group join password must be rejected.");

            JoinApprovalRequest bobReq = govService.CreateJoinApprovalRequest(
                bob, groupA.GroupId, new NodeId("node_bob"), joinPassword: "JoinSecret!42");
            Assert(govService.TryProcessJoinApprovalRequest(groupA, bobReq, out _),
                "Valid join request must be queued.");

            JoinApprovalRequest charlieReq = govService.CreateJoinApprovalRequest(
                charlie, groupA.GroupId, new NodeId("node_charlie"), joinPassword: "JoinSecret!42");
            Assert(govService.TryProcessJoinApprovalRequest(groupA, charlieReq, out _),
                "Charlie join request must be queued.");

            Assert(govService.GetPendingJoinRequests(groupA.GroupId).Count == 2, "Expected 2 pending join requests.");

            govService.AcceptPendingMember(alice, groupA, bobProf.AuthorId);
            govService.AcceptPendingMember(alice, groupA, charlieProf.AuthorId);
            Assert(govService.GetPendingJoinRequests(groupA.GroupId).Count == 0, "Pending queue must be empty after accept.");

            // 3. Anti-entropy sync & untrusted peer fallback via GroupMeshService
            using var aliceTransport = IrohEndpointAdapter.CreateAndBind("/whispernet/grp2-a/1", enableRelay: false, onlineTimeoutMs: 500);
            using var charlieTransport = IrohEndpointAdapter.CreateAndBind("/whispernet/grp2-c/1", enableRelay: false, onlineTimeoutMs: 500);

            var aliceMesh = new GroupMeshService(aliceTransport);
            var charlieMesh = new GroupMeshService(charlieTransport);

            aliceMesh.RegisterGroup(groupA);
            GroupRosterSyncPayload syncPayload = aliceMesh.BuildSyncPayload(groupA.GroupId);
            Assert(charlieMesh.ApplySyncPayload(syncPayload, accountService.VerifySignature, out string? syncErr),
                $"Charlie sync failed: {syncErr}");

            // Charlie has 0 online trustedPeers -> falls back to untrusted peer Admitted room members (Alice & Bob)
            IReadOnlyList<NodeId> fallbackTargets = charlieMesh.GetReconnectTargets(groupA.GroupId, onlineTrustedPeers: Array.Empty<NodeId>());
            Assert(fallbackTargets.Contains(new NodeId("node_alice")) && fallbackTargets.Contains(new NodeId("node_bob")),
                "Zero-trusted-peers fallback must return Admitted untrusted peer room EndpointIds.");

            // 4. Multi-group QUIC ref-counting: Bob is in both groupA and groupB
            ModerationAction admitBobInB = govService.SignModerationAction(
                alice, groupB, bobProf.AuthorId, bobProf.PublicKeySpkiBase64, MemberStatus.Admitted, "Welcome", new NodeId("node_bob"));
            Assert(GroupGovernanceEngine.TryApplyModerationAction(groupB, admitBobInB, accountService.VerifySignature, out _, out _),
                "Admit Bob in groupB failed.");
            aliceMesh.RegisterGroup(groupB);

            Assert(!aliceMesh.ShouldClosePhysicalConnection(new NodeId("node_bob"), groupA.GroupId.Value),
                "Must NOT close physical QUIC link to Bob while groupB still uses it.");

            // 5. Ban Bob1 & reject new account Bob2 (Unknown) + Silenced hop-1 filtering
            ModerationAction silenceCharlie = govService.SignModerationAction(
                alice, groupA, charlieProf.AuthorId, charlieProf.PublicKeySpkiBase64, MemberStatus.Silenced, "Cooldown", new NodeId("node_charlie"));
            Assert(GroupGovernanceEngine.TryApplyModerationAction(groupA, silenceCharlie, accountService.VerifySignature, out _, out _),
                "Silence Charlie failed.");
            Assert(!aliceMesh.CanAcceptGroupPost(groupA.GroupId, charlieProf.AuthorId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                "Silenced author post must be rejected.");

            ModerationAction banBob = govService.SignModerationAction(
                alice, groupA, bobProf.AuthorId, bobProf.PublicKeySpkiBase64, MemberStatus.Banned, "Ban", new NodeId("node_bob"));
            Assert(GroupGovernanceEngine.TryApplyModerationAction(groupA, banBob, accountService.VerifySignature, out _, out _),
                "Ban Bob failed.");
            Assert(!aliceMesh.CanAcceptGroupPost(groupA.GroupId, bobProf.AuthorId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                "Banned author post must be rejected.");
            Assert(!aliceMesh.CanAcceptGroupPost(groupA.GroupId, bob2Prof.AuthorId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                "Unknown new account Bob2 must be rejected.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestLiveInvitationLinkAndPreApprovalAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_inv_test_{Guid.NewGuid():N}");
        try
        {
            var accountService = new AccountService(tempRoot);
            var govService = new GroupGovernanceService(accountService);

            AccountProfile aliceProf = await accountService.CreateAccountAsync("Alice", null);
            AccountProfile bobProf = await accountService.CreateAccountAsync("Bob", null);
            using AccountSession alice = await accountService.UnlockAccountAsync(aliceProf.AuthorId);
            using AccountSession bob = await accountService.UnlockAccountAsync(bobProf.AuthorId);

            const string alpn = "/whispernet/invite-test/1";
            using var aliceTransport = IrohEndpointAdapter.CreateAndBind(alpn: alpn, enableRelay: true, onlineTimeoutMs: 3000);
            using var bobTransport = IrohEndpointAdapter.CreateAndBind(alpn: alpn, enableRelay: true, onlineTimeoutMs: 3000);

            GroupGovernanceState aliceGroup = await govService.CreateGroupAsync(
                alice, "VIP Room", joinPassword: null, creatorNodeId: aliceTransport.SelfId);

            // 1. Non-moderator (Bob) cannot create an invitation link
            bool nonModRejected = false;
            try
            {
                govService.CreateInvitationLink(bob, aliceGroup, bobTransport.SelfId);
            }
            catch (UnauthorizedAccessException)
            {
                nonModRejected = true;
            }
            Assert(nonModRejected, "Non-moderator must be blocked from creating invitation links.");

            // 2. Moderator (Alice) creates a pre-approved invite link for Bob
            string inviteLink = govService.CreateInvitationLink(
                alice, aliceGroup, aliceTransport.SelfId, preApprove: true, targetAuthorId: bobProf.AuthorId);
            Assert(inviteLink.StartsWith("whispernet://invite/", StringComparison.Ordinal), "Invalid invite link prefix.");

            var aliceMesh = new GroupMeshService(aliceTransport);
            var bobMesh = new GroupMeshService(bobTransport);
            aliceMesh.RegisterGroup(aliceGroup);

            var bobSyncedTcs = new TaskCompletionSource<GroupRosterSyncPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            var aliceChatTcs = new TaskCompletionSource<DirectChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

            aliceMesh.JoinRequestReceived += req =>
            {
                if (govService.TryProcessJoinApprovalRequest(aliceGroup, req, out _, out ModerationAction? autoAdmitted, alice) &&
                    autoAdmitted is not null)
                {
                    aliceMesh.RegisterGroup(aliceGroup);
                    _ = aliceMesh.SendSyncPayloadAsync(req.RequesterNodeId, aliceMesh.BuildSyncPayload(aliceGroup.GroupId));
                }
            };
            aliceMesh.MessageReceived += msg => aliceChatTcs.TrySetResult(msg);

            bobMesh.RosterSyncReceived += sync =>
            {
                if (bobMesh.ApplySyncPayload(sync, accountService.VerifySignature, out _))
                {
                    bobSyncedTcs.TrySetResult(sync);
                }
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            aliceTransport.StartAcceptLoop(aliceMesh.HandleIncomingPayload, cts.Token);
            bobTransport.StartAcceptLoop(bobMesh.HandleIncomingPayload, cts.Token);

            // 3. Bob parses the link, sends JoinApprovalRequest over live QUIC, gets auto-admitted & synced
            GroupInvitationData parsed = GroupGovernanceService.ParseInvitationLink(inviteLink);
            JoinApprovalRequest bobReq = govService.CreateJoinApprovalRequest(
                bob, parsed.GroupId, bobTransport.SelfId, preApprovalTicket: parsed.PreApprovalTicket);
            await bobMesh.SendJoinRequestAsync(parsed.BootstrapNodeId, bobReq, cts.Token);

            GroupRosterSyncPayload synced = await bobSyncedTcs.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            Assert(synced.Manifest.Title == "VIP Room", "Synced manifest title mismatch.");
            Assert(aliceGroup.GetMemberStatus(bobProf.AuthorId) == MemberStatus.Admitted, "Bob must be auto-admitted.");

            // 4. Bob sends a governed chat message to Alice
            await bobMesh.SendMessageAsync(parsed.GroupId.Value, "Bob", "Thanks for the pre-approved invite!", cts.Token, bobProf.AuthorId);
            DirectChatMessage received = await aliceChatTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
            Assert(received.Content == "Thanks for the pre-approved invite!", "Chat message content mismatch.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestLiveDagTopologicalSliceSyncAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_dagsync_test_{Guid.NewGuid():N}");
        try
        {
            var accountService = new AccountService(tempRoot);
            var chatEventService = new ChatEventService(accountService);

            AccountProfile aliceProf = await accountService.CreateAccountAsync("Alice", null);
            AccountProfile bobProf = await accountService.CreateAccountAsync("Bob", null);
            using AccountSession alice = await accountService.UnlockAccountAsync(aliceProf.AuthorId);
            using AccountSession bob = await accountService.UnlockAccountAsync(bobProf.AuthorId);

            using var groupKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            GroupId groupId = GroupId.FromOwnerPublicKeySpki(groupKey.ExportSubjectPublicKeyInfo());
            byte[] roomIdBytes = Convert.FromHexString(groupId.Value);

            var aliceDag = new ChatRoomDagState(roomIdBytes);
            var bobDag = new ChatRoomDagState(roomIdBytes);

            ulong t0 = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Shared prefix E1 -> E2 on both Alice and Bob
            ChatEvent e1 = chatEventService.CreateSignedEvent(alice, roomIdBytes, Array.Empty<byte[]>(), 1, t0 + 1, "E1");
            ChatEvent e2 = chatEventService.CreateSignedEvent(bob, roomIdBytes, new[] { e1.EventId }, 2, t0 + 2, "E2");
            Assert(chatEventService.TryIngestEvent(aliceDag, e1, out _), "Alice E1");
            Assert(chatEventService.TryIngestEvent(aliceDag, e2, out _), "Alice E2");
            Assert(chatEventService.TryIngestEvent(bobDag, e1, out _), "Bob E1");
            Assert(chatEventService.TryIngestEvent(bobDag, e2, out _), "Bob E2");

            // Alice goes offline while Bob creates 1,050 new events (3 batches: 500 + 500 + 50)
            for (int i = 0; i < 1050; i++)
            {
                (IReadOnlyList<byte[]> parents, ulong nextClock) = CausalDagEngine.PrepareNextEventCausalContext(bobDag);
                ChatEvent next = chatEventService.CreateSignedEvent(
                    bob, roomIdBytes, parents, nextClock, t0 + (ulong)(10 + i), $"Msg-{i}");
                Assert(chatEventService.TryIngestEvent(bobDag, next, out string? err), $"Bob ingest {i}: {err}");
            }
            Assert(bobDag.SortedHistory.Count == 1052, "Bob must have 1052 events.");

            const string alpn = "/whispernet/dag-sync-test/1";
            using var aliceTransport = IrohEndpointAdapter.CreateAndBind(alpn: alpn, enableRelay: true, onlineTimeoutMs: 3000);
            using var bobTransport = IrohEndpointAdapter.CreateAndBind(alpn: alpn, enableRelay: true, onlineTimeoutMs: 3000);

            var aliceMesh = new GroupMeshService(aliceTransport);
            var bobMesh = new GroupMeshService(bobTransport);

            var syncCompletedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int receivedBatches = 0;

            bobMesh.DagSyncRequestReceived += req =>
            {
                _ = bobMesh.StreamTopologicalSliceAsync(req.RequesterNodeId, req.GroupId, bobDag, req.KnownHeadIds);
            };

            aliceMesh.DagSyncBatchReceived += batch =>
            {
                Assert(chatEventService.TryIngestBatch(aliceDag, batch.Events, out string? err), $"Alice batch ingest: {err}");

                if (Interlocked.Increment(ref receivedBatches) == batch.TotalBatches)
                {
                    syncCompletedTcs.TrySetResult(true);
                }
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            aliceTransport.StartAcceptLoop(aliceMesh.HandleIncomingPayload, cts.Token);
            bobTransport.StartAcceptLoop(bobMesh.HandleIncomingPayload, cts.Token);

            // Alice sends only her HeadIds ([E2]) over stream 0x02
            await aliceMesh.SendDagSyncRequestAsync(bobTransport.SelfId, groupId, aliceDag, cts.Token);
            await syncCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);

            Assert(receivedBatches == 3, $"Expected 3 batches (500+500+50), got {receivedBatches}.");
            Assert(aliceDag.SortedHistory.Count == 1052, $"Expected 1052 events on Alice, got {aliceDag.SortedHistory.Count}.");
            Assert(aliceDag.SortedHistory[^1].EventIdHex == bobDag.SortedHistory[^1].EventIdHex,
                "Alice and Bob must converge to identical DAG head.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static void TestPeerActivityTimetableAndProphetRelays()
    {
        var selfId = new AuthorId(new string('a', 64));
        var recipientId = new AuthorId(new string('b', 64));
        var relay1 = new AuthorId(new string('1', 64)); // Matches recipient weekday 14h & weekend 20h
        var relay2 = new AuthorId(new string('2', 64)); // Matches recipient weekday 14h
        var relay3 = new AuthorId(new string('3', 64)); // Matches recipient weekend 20h
        var relay4 = new AuthorId(new string('4', 64)); // Opposite hours (03h)

        // Build a governed group with self, recipient, and 4 mutual peers
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] spki = ecdsa.ExportSubjectPublicKeyInfo();
        string spkiB64 = Convert.ToBase64String(spki);
        var groupId = GroupId.FromOwnerPublicKeySpki(spki);
        var manifest = new GroupManifest(groupId, spkiB64, 1, "MutualGroup", false, null, null, null, false,
            new Dictionary<AuthorId, string> { [selfId] = spkiB64 }, DateTimeOffset.UtcNow, "sig", 0, null,
            new[] { new GroupChannel(ChannelId.DefaultGeneralFor(groupId), "general", DateTimeOffset.UtcNow) });
        var gov = new GroupGovernanceState(manifest);
        void AddMember(AuthorId id, string nodeName)
        {
            gov.MemberStates[id] = new ModerationAction(groupId, 1, 1, id, spkiB64, new NodeId(nodeName),
                MemberStatus.Admitted, selfId, "ok", DateTimeOffset.UtcNow, "sig");
        }
        AddMember(selfId, "node-self");
        AddMember(recipientId, "node-rec");
        AddMember(relay1, "node-r1");
        AddMember(relay2, "node-r2");
        AddMember(relay3, "node-r3");
        AddMember(relay4, "node-r4");

        // Use Monday 14:00 local and Saturday 20:00 local
        var weekday14 = new DateTimeOffset(2026, 11, 23, 14, 0, 0, TimeSpan.Zero).ToLocalTime();
        var weekday03 = new DateTimeOffset(2026, 11, 23, 3, 0, 0, TimeSpan.Zero).ToLocalTime();
        var weekend20 = new DateTimeOffset(2026, 11, 28, 20, 0, 0, TimeSpan.Zero).ToLocalTime();

        var profiles = new Dictionary<AuthorId, PeerActivityProfile>
        {
            [recipientId] = new PeerActivityProfile(recipientId, new NodeId("node-rec")),
            [relay1] = new PeerActivityProfile(relay1, new NodeId("node-r1")),
            [relay2] = new PeerActivityProfile(relay2, new NodeId("node-r2")),
            [relay3] = new PeerActivityProfile(relay3, new NodeId("node-r3")),
            [relay4] = new PeerActivityProfile(relay4, new NodeId("node-r4"))
        };

        for (int i = 0; i < 5; i++)
        {
            PeerActivityTimetable.RecordObservation(profiles[recipientId], weekday14);
            PeerActivityTimetable.RecordObservation(profiles[recipientId], weekend20);
            PeerActivityTimetable.RecordObservation(profiles[relay1], weekday14);
            PeerActivityTimetable.RecordObservation(profiles[relay1], weekend20);
            PeerActivityTimetable.RecordObservation(profiles[relay2], weekday14);
            PeerActivityTimetable.RecordObservation(profiles[relay3], weekend20);
            PeerActivityTimetable.RecordObservation(profiles[relay4], weekday03);
        }

        var prophet = new Dictionary<AuthorId, double>
        {
            [relay1] = 0.85,
            [relay2] = 0.75,
            [relay3] = 0.65,
            [relay4] = 0.10
        };

        IReadOnlyList<RelayCandidateScore> top3 = ProphetRoutingEngine.SelectTopRelays(
            selfId, recipientId, new[] { gov }, profiles, prophet, weekday14, maxRelays: 3);

        Assert(top3.Count == 3, $"Expected top 3 relays, got {top3.Count}.");
        Assert(top3[0].AuthorId == relay1, "Relay1 (best weekday+weekend match) must rank first.");
        Assert(!top3.Any(r => r.AuthorId == relay4), "Relay4 (mismatching 03h schedule) must be excluded from top 3.");
    }

    private static async Task TestDirectMessageCryptoAndDedupAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_dm_crypto_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var svcA = new AccountService(Path.Combine(tempRoot, "a"));
            var svcB = new AccountService(Path.Combine(tempRoot, "b"));
            AccountProfile profA = await svcA.CreateAccountAsync("Alice");
            AccountProfile profB = await svcB.CreateAccountAsync("Bob");
            using AccountSession sessA = await svcA.UnlockAccountAsync(profA.AuthorId);
            using AccountSession sessB = await svcB.UnlockAccountAsync(profB.AuthorId);

            byte[] secretAB = svcA.DerivePairSecret(sessA, Convert.FromBase64String(profB.PublicKeySpkiBase64));
            byte[] secretBA = svcB.DerivePairSecret(sessB, Convert.FromBase64String(profA.PublicKeySpkiBase64));
            Assert(secretAB.SequenceEqual(secretBA), "ECDH P-256 pair_secret must be symmetric.");

            string tag1 = DirectMessagingService.ComputeBlindRoutingTagHex(secretAB, 100);
            string tag2 = DirectMessagingService.ComputeBlindRoutingTagHex(secretBA, 100);
            string tagNext = DirectMessagingService.ComputeBlindRoutingTagHex(secretAB, 101);
            Assert(tag1 == tag2 && tag1.Length == 64, "Blind routing tag must match for the same epoch.");
            Assert(tag1 != tagNext, "Blind routing tag must rotate across epochs.");

            var repo = new SqliteDirectMessageRepository(WhispernetPaths.GetDirectMessagesDbPath(tempRoot));
            await repo.InitializeAsync();
            Guid uuid = Guid.NewGuid();
            var rec = new DirectMessageRecord(uuid, profA.AuthorId, false, "Hello via QUIC+DTN", DirectMessageStatus.Delivered, DateTimeOffset.UtcNow);
            bool firstInsert = await repo.TryInsertMessageAsync(rec);
            bool secondInsert = await repo.TryInsertMessageAsync(rec);
            Assert(firstInsert && !secondInsert, "SQLite direct_messages must deduplicate identical MessageUuid.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestLiveDirectMessagingAckAndDtnFallbackAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_dm_live_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var svcA = new AccountService(Path.Combine(tempRoot, "alice"));
            var svcB = new AccountService(Path.Combine(tempRoot, "bob"));
            var svcR = new AccountService(Path.Combine(tempRoot, "relay"));

            AccountProfile profA = await svcA.CreateAccountAsync("Alice");
            AccountProfile profB = await svcB.CreateAccountAsync("Bob");
            AccountProfile profR = await svcR.CreateAccountAsync("RelayPeer");

            using AccountSession sessA = await svcA.UnlockAccountAsync(profA.AuthorId);
            using AccountSession sessB = await svcB.UnlockAccountAsync(profB.AuthorId);
            using AccountSession sessR = await svcR.UnlockAccountAsync(profR.AuthorId);

            using var tA = IrohEndpointAdapter.CreateAndBind(alpn: "/whispernet/dm-test/1", enableRelay: true, onlineTimeoutMs: 2500);
            using var tB = IrohEndpointAdapter.CreateAndBind(alpn: "/whispernet/dm-test/1", enableRelay: true, onlineTimeoutMs: 2500);
            using var tR = IrohEndpointAdapter.CreateAndBind(alpn: "/whispernet/dm-test/1", enableRelay: true, onlineTimeoutMs: 2500);

            var meshA = new GroupMeshService(tA);
            var meshB = new GroupMeshService(tB);
            var meshR = new GroupMeshService(tR);

            var repoA = new SqliteDirectMessageRepository(WhispernetPaths.GetDirectMessagesDbPath(Path.Combine(tempRoot, "alice")));
            var repoB = new SqliteDirectMessageRepository(WhispernetPaths.GetDirectMessagesDbPath(Path.Combine(tempRoot, "bob")));
            var repoR = new SqliteDirectMessageRepository(WhispernetPaths.GetDirectMessagesDbPath(Path.Combine(tempRoot, "relay")));
            await repoA.InitializeAsync();
            await repoB.InitializeAsync();
            await repoR.InitializeAsync();

            // Shared governed group so RelayPeer is a mutual trusted peer in the same group
            var groupId = GroupId.FromOwnerPublicKeySpki(Convert.FromBase64String(profA.PublicKeySpkiBase64));
            var manifest = new GroupManifest(groupId, profA.PublicKeySpkiBase64, 1, "DmTestGroup", false, null, null, null, false,
                new Dictionary<AuthorId, string> { [profA.AuthorId] = profA.PublicKeySpkiBase64 }, DateTimeOffset.UtcNow, "sig", 0, null,
                new[] { new GroupChannel(ChannelId.DefaultGeneralFor(groupId), "general", DateTimeOffset.UtcNow) });
            var gov = new GroupGovernanceState(manifest);
            gov.MemberStates[profA.AuthorId] = new ModerationAction(groupId, 1, 1, profA.AuthorId, profA.PublicKeySpkiBase64, tA.SelfId, MemberStatus.Admitted, profA.AuthorId, "owner", DateTimeOffset.UtcNow, "sig");
            gov.MemberStates[profB.AuthorId] = new ModerationAction(groupId, 1, 2, profB.AuthorId, profB.PublicKeySpkiBase64, tB.SelfId, MemberStatus.Admitted, profA.AuthorId, "ok", DateTimeOffset.UtcNow, "sig");
            gov.MemberStates[profR.AuthorId] = new ModerationAction(groupId, 1, 3, profR.AuthorId, profR.PublicKeySpkiBase64, tR.SelfId, MemberStatus.Admitted, profA.AuthorId, "ok", DateTimeOffset.UtcNow, "sig");

            using var dmA = new DirectMessagingService(svcA, sessA, tA, meshA, repoA, () => new[] { gov });
            using var dmB = new DirectMessagingService(svcB, sessB, tB, meshB, repoB, () => new[] { gov });
            using var dmR = new DirectMessagingService(svcR, sessR, tR, meshR, repoR, () => new[] { gov });

            dmA.RegisterContactsFromGroup(gov);
            dmB.RegisterContactsFromGroup(gov);
            dmR.RegisterContactsFromGroup(gov);
            dmA.RecordPeerActivity(profR.AuthorId, tR.SelfId);
            dmA.RecordPeerActivity(profB.AuthorId, tB.SelfId);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            tA.StartAcceptLoop(meshA.HandleIncomingPayload, cts.Token);
            tB.StartAcceptLoop(meshB.HandleIncomingPayload, cts.Token);
            tR.StartAcceptLoop(meshR.HandleIncomingPayload, cts.Token);

            // 1. Live direct QUIC stream + immediate ACK + typing indicator
            var bobGotLive = new TaskCompletionSource<DirectMessageRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            var aliceGotAck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bobGotTyping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            dmB.DirectMessageReceived += rec => bobGotLive.TrySetResult(rec);
            dmB.TypingIndicatorReceived += t => { if (t.IsTyping) bobGotTyping.TrySetResult(true); };
            Guid liveUuid = Guid.Empty;
            dmA.MessageStatusChanged += (uuid, st, _) =>
            {
                if (uuid == liveUuid && st == DirectMessageStatus.Delivered)
                {
                    aliceGotAck.TrySetResult(true);
                }
            };

            DirectMessageRecord liveRec = await dmA.SendDirectMessageAsync(profB.AuthorId, "Live QUIC 1-on-1 hello!", ct: cts.Token);
            liveUuid = liveRec.MessageUuid;
            DirectMessageRecord deliveredB = await bobGotLive.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
            await aliceGotAck.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
            Assert(deliveredB.MessageUuid == liveUuid && deliveredB.Content == "Live QUIC 1-on-1 hello!", "Bob must receive live 1-on-1 message.");

            await dmA.SendTypingIndicatorAsync(profB.AuthorId, isTyping: true, cts.Token);
            Assert(await bobGotTyping.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token), "Bob must receive ephemeral typing indicator.");

            // 2. Unreachable recipient -> Blind-tagged DTN bundle handed to RelayPeer -> QueuedViaRelay -> Bob pulls on reconnect
            var offlinePeerId = new AuthorId(new string('f', 64));
            using var offlineEcdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string offlineSpkiB64 = Convert.ToBase64String(offlineEcdsa.ExportSubjectPublicKeyInfo());
            // Use Bob's real SPKI with an unreachable NodeId so Bob can later pull & decrypt from RelayPeer!
            var unreachableNode = new NodeId(new string('0', 64));
            var relayStoredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var queuedViaRelayTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            meshR.DtnBundleReceived += _ => relayStoredTcs.TrySetResult(true);
            dmA.MessageStatusChanged += (_, st, _) =>
            {
                if (st == DirectMessageStatus.QueuedViaRelay)
                {
                    queuedViaRelayTcs.TrySetResult(true);
                }
            };

            DirectMessageRecord queuedRec = await dmA.SendDirectMessageAsync(
                profB.AuthorId,
                "Offline DTN blind bundle!",
                recipientNodeId: unreachableNode,
                ct: cts.Token);
            await queuedViaRelayTcs.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            await relayStoredTcs.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);

            var bobGotDtn = new TaskCompletionSource<DirectMessageRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            dmB.DirectMessageReceived += rec =>
            {
                if (rec.MessageUuid == queuedRec.MessageUuid)
                {
                    bobGotDtn.TrySetResult(rec);
                }
            };

            // Bob reconnects and queries RelayPeer with its blind tags
            await dmB.QueryPeerForBlindTaggedBundlesAsync(tR.SelfId, DateTimeOffset.UtcNow);
            DirectMessageRecord dtnDeliveredB = await bobGotDtn.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
            Assert(dtnDeliveredB.Content == "Offline DTN blind bundle!", "Bob must decrypt blind-tagged DTN bundle from RelayPeer.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestDaemonUnattendedBlindRelayAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_daemon_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. Start unattended WhispernetDaemonHost (0 accounts logged in)
            string daemonDir = Path.Combine(tempRoot, "daemon");
            await using var daemon = new WhispernetDaemonHost(daemonDir, "/whispernet/daemon-test/1");
            await daemon.StartAsync();

            // 2. Bob sends a blind-tagged DTN bundle for offline Arvo to the unattended daemon
            var svcBob = new AccountService(Path.Combine(tempRoot, "bob"));
            var svcArvo = new AccountService(Path.Combine(tempRoot, "arvo"));
            AccountProfile profBob = await svcBob.CreateAccountAsync("Bob");
            AccountProfile profArvo = await svcArvo.CreateAccountAsync("Arvo");
            using AccountSession sessBob = await svcBob.UnlockAccountAsync(profBob.AuthorId);
            using AccountSession sessArvo = await svcArvo.UnlockAccountAsync(profArvo.AuthorId);

            using var tBob = IrohEndpointAdapter.CreateAndBind(alpn: "/whispernet/daemon-test/1", enableRelay: true, onlineTimeoutMs: 2500);
            var meshBob = new GroupMeshService(tBob);
            var repoBob = new SqliteDirectMessageRepository(WhispernetPaths.GetDirectMessagesDbPath(Path.Combine(tempRoot, "bob")));
            await repoBob.InitializeAsync();

            var groupId = GroupId.FromOwnerPublicKeySpki(Convert.FromBase64String(profBob.PublicKeySpkiBase64));
            var manifest = new GroupManifest(groupId, profBob.PublicKeySpkiBase64, 1, "DaemonGroup", false, null, null, null, false,
                new Dictionary<AuthorId, string> { [profBob.AuthorId] = profBob.PublicKeySpkiBase64 }, DateTimeOffset.UtcNow, "sig", 0, null,
                new[] { new GroupChannel(ChannelId.DefaultGeneralFor(groupId), "general", DateTimeOffset.UtcNow) });
            var gov = new GroupGovernanceState(manifest);
            gov.MemberStates[profBob.AuthorId] = new ModerationAction(groupId, 1, 1, profBob.AuthorId, profBob.PublicKeySpkiBase64, tBob.SelfId, MemberStatus.Admitted, profBob.AuthorId, "owner", DateTimeOffset.UtcNow, "sig");
            gov.MemberStates[profArvo.AuthorId] = new ModerationAction(groupId, 1, 2, profArvo.AuthorId, profArvo.PublicKeySpkiBase64, new NodeId(new string('0', 64)), MemberStatus.Admitted, profBob.AuthorId, "ok", DateTimeOffset.UtcNow, "sig");
            var relayAuthor = new AuthorId(new string('d', 64));
            gov.MemberStates[relayAuthor] = new ModerationAction(groupId, 1, 3, relayAuthor, profBob.PublicKeySpkiBase64, daemon.SelfId, MemberStatus.Admitted, profBob.AuthorId, "daemon", DateTimeOffset.UtcNow, "sig");

            using var dmBob = new DirectMessagingService(svcBob, sessBob, tBob, meshBob, repoBob, () => new[] { gov });
            dmBob.RegisterContactsFromGroup(gov);
            dmBob.RecordPeerActivity(relayAuthor, daemon.SelfId);

            var daemonStored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            daemon.LogEmitted += log => { if (log.Contains("Stored blind DTN bundle", StringComparison.Ordinal)) daemonStored.TrySetResult(true); };

            await dmBob.SendDirectMessageAsync(profArvo.AuthorId, "Unattended daemon relay message!");
            await daemonStored.Task.WaitAsync(TimeSpan.FromSeconds(15));

            // 3. Arvo logs in later and registers its rotating BlindTags with the unattended daemon
            byte[] pairSecret = svcArvo.DerivePairSecret(sessArvo, Convert.FromBase64String(profBob.PublicKeySpkiBase64));
            long epoch = dmBob.GetEpoch(DateTimeOffset.UtcNow);
            string expectedTag = DirectMessagingService.ComputeBlindRoutingTagHex(pairSecret, epoch);

            IReadOnlyList<byte[]> claimed = await daemon.RegisterWatchTagsAsync(
                new RegisterWatchTagsRequest(profArvo.AuthorId, new[] { expectedTag }));

            Assert(claimed.Count == 1, $"Expected daemon to return 1 matching blind-tagged bundle for Arvo, got {claimed.Count}.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static void TestTrustedPeerGraphEngineProtocol()
    {
        using var aliceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var bobKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] aliceSpki = aliceKey.ExportSubjectPublicKeyInfo();
        byte[] bobSpki = bobKey.ExportSubjectPublicKeyInfo();
        string aliceSpkiB64 = Convert.ToBase64String(aliceSpki);
        string bobSpkiB64 = Convert.ToBase64String(bobSpki);
        var aliceId = new AuthorId(Convert.ToHexStringLower(SHA256.HashData(aliceSpki)));
        var bobId = new AuthorId(Convert.ToHexStringLower(SHA256.HashData(bobSpki)));

        static bool VerifySig(ReadOnlySpan<byte> spki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> sig)
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out _);
            return ecdsa.VerifyData(data, sig, HashAlgorithmName.SHA256);
        }

        var bobState = new TrustedPeerGraphState(bobId);
        var reqUnsigned = new TrustedPeerRequestPacket(
            Guid.NewGuid(), aliceId, bobId, aliceSpkiB64, "Alice", new NodeId("node-alice"), 1, DateTimeOffset.UtcNow, string.Empty);
        var reqSigned = reqUnsigned with { SignatureBase64 = Convert.ToBase64String(aliceKey.SignData(reqUnsigned.BuildSignableBytes(), HashAlgorithmName.SHA256)) };

        // Forged signature must fail
        var forged = reqSigned with { SenderDisplayName = "Mallory" };
        Assert(!TrustedPeerGraphEngine.TryApplyIncomingRequest(bobState, forged, VerifySig, out _, out _), "Forged trust request should be rejected.");

        // Valid incoming request
        Assert(TrustedPeerGraphEngine.TryApplyIncomingRequest(bobState, reqSigned, VerifySig, out bool autoAccepted, out string? err), $"Valid request failed: {err}");
        Assert(!autoAccepted && bobState.GetStatus(aliceId) == TrustedPeerStatus.PendingIncoming, "Expected PendingIncoming.");

        // Stale request with same/lower clock must fail
        Assert(!TrustedPeerGraphEngine.TryApplyIncomingRequest(bobState, reqSigned, VerifySig, out _, out _), "Stale clock request should be rejected.");

        // Accept on Alice's side via TrustedPeerResponsePacket
        var aliceState = new TrustedPeerGraphState(aliceId);
        aliceState.Entries[bobId] = new TrustedPeerEntry(bobId, bobSpkiB64, "Bob", new NodeId("node-bob"), TrustedPeerStatus.PendingOutgoing, 1, DateTimeOffset.UtcNow);
        var respUnsigned = new TrustedPeerResponsePacket(
            Guid.NewGuid(), bobId, aliceId, bobSpkiB64, "Bob", new NodeId("node-bob"), Accepted: true, LogicalClock: 2, DateTimeOffset.UtcNow, string.Empty);
        var respSigned = respUnsigned with { SignatureBase64 = Convert.ToBase64String(bobKey.SignData(respUnsigned.BuildSignableBytes(), HashAlgorithmName.SHA256)) };
        Assert(TrustedPeerGraphEngine.TryApplyIncomingResponse(aliceState, respSigned, VerifySig, out err), $"Valid accept response failed: {err}");
        Assert(aliceState.IsTrustedPeer(bobId), "Alice should now have Bob as Accepted trusted peer.");

        // Remove on Alice's side via TrustedPeerRemovePacket from Bob
        var remUnsigned = new TrustedPeerRemovePacket(Guid.NewGuid(), bobId, aliceId, bobSpkiB64, 3, DateTimeOffset.UtcNow, string.Empty);
        var remSigned = remUnsigned with { SignatureBase64 = Convert.ToBase64String(bobKey.SignData(remUnsigned.BuildSignableBytes(), HashAlgorithmName.SHA256)) };
        Assert(TrustedPeerGraphEngine.TryApplyIncomingRemove(aliceState, remSigned, VerifySig, out err), $"Valid remove failed: {err}");
        Assert(!aliceState.IsTrustedPeer(bobId) && aliceState.GetStatus(bobId) == TrustedPeerStatus.Removed, "Expected Removed status.");

        // Simultaneous mutual trusted peer request -> autoAccepted
        var mutualState = new TrustedPeerGraphState(bobId);
        mutualState.Entries[aliceId] = new TrustedPeerEntry(aliceId, aliceSpkiB64, "Alice", null, TrustedPeerStatus.PendingOutgoing, 1, DateTimeOffset.UtcNow);
        Assert(TrustedPeerGraphEngine.TryApplyIncomingRequest(mutualState, reqSigned, VerifySig, out bool mutualAccepted, out err), $"Mutual request failed: {err}");
        Assert(mutualAccepted && mutualState.IsTrustedPeer(aliceId), "Simultaneous mutual request should auto-promote to Accepted.");
    }

    private sealed class ToggleableMeshTransport : IMeshTransport
    {
        private readonly Dictionary<NodeId, ToggleableMeshTransport> _bus;
        private Action<byte[]>? _onPacket;
        public NodeId SelfId { get; }
        public string SelfTicket => $"ticket-{SelfId.Value}";
        public bool Online { get; set; } = true;

        public ToggleableMeshTransport(NodeId selfId, Dictionary<NodeId, ToggleableMeshTransport> bus)
        {
            SelfId = selfId;
            _bus = bus;
            bus[selfId] = this;
        }

        public bool HasActiveConnection(NodeId target) => _bus.TryGetValue(target, out ToggleableMeshTransport? peer) && peer.Online;
        public Task<bool> ConnectSmartAsync(NodeId target, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default)
            => Task.FromResult(HasActiveConnection(target));
        public List<NodeId> ClosedConnections { get; } = new();
        public void StartAcceptLoop(Action<byte[]> onPayloadReceived, CancellationToken ct) => _onPacket = onPayloadReceived;
        public void CloseConnection(NodeId target) => ClosedConnections.Add(target);
        public Task SendUniAsync(NodeId target, byte[] payload, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default)
        {
            if (!Online || !_bus.TryGetValue(target, out ToggleableMeshTransport? peer) || !peer.Online)
            {
                throw new InvalidOperationException($"Peer {target} is offline.");
            }
            peer._onPacket?.Invoke(payload);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<byte[]>> RegisterWatchTagsAsync(AuthorId authorId, IReadOnlyList<string> blindTagsHex, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<byte[]>>(Array.Empty<byte[]>());
        public Task SubscribeGroupAsync(GroupId groupId, IEnumerable<NodeId> knownPeers, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static async Task TestModeratorFacadeAndSyncOrderAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_mod_facade_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var acct = new AccountService(tempRoot);
            AccountProfile pAlice = await acct.CreateAccountAsync("Alice", null);
            AccountProfile pBob = await acct.CreateAccountAsync("Bob", null);
            AccountProfile pCarol = await acct.CreateAccountAsync("Carol", null);
            using AccountSession sAlice = await acct.UnlockAccountAsync(pAlice.AuthorId, null);
            using AccountSession sBob = await acct.UnlockAccountAsync(pBob.AuthorId, null);

            var govService = new GroupGovernanceService(acct);
            var chatService = new ChatEventService(acct);
            var tpService = new TrustedpeerService(acct);
            var facade = new WhispernetClientFacade(acct, govService, chatService, tpService);

            var bus = new Dictionary<NodeId, ToggleableMeshTransport>();
            var nAlice = new NodeId("mod-alice");
            var nBob = new NodeId("mod-bob");
            var nCarol = new NodeId("mod-carol");
            using var tAlice = new ToggleableMeshTransport(nAlice, bus);
            using var tBob = new ToggleableMeshTransport(nBob, bus);
            using var tCarol = new ToggleableMeshTransport(nCarol, bus);
            var mAlice = new GroupMeshService(tAlice);
            var mCarol = new GroupMeshService(tCarol);
            facade.AttachRuntime(sAlice, tAlice, mAlice, null);

            GroupGovernanceState gAlice = await facade.CreateGroupAsync("Mod Group");
            await facade.AddModeratorAsync(gAlice, pBob.AuthorId, pBob.PublicKeySpkiBase64, targetLastKnownNodeId: nBob);
            Assert(facade.GetModerators(gAlice).ContainsKey(pBob.AuthorId), "Bob must be in ActiveModerators after AddModeratorAsync.");

            // Bob (now moderator) silences Carol; ensure BuildSyncPayload orders PromoteModerator BEFORE MemberModeration
            govService.SetMemberStatus(sBob, gAlice, pCarol.AuthorId, pCarol.PublicKeySpkiBase64, MemberStatus.Silenced, "mute", nCarol);
            GroupRosterSyncPayload sync = mAlice.BuildSyncPayload(gAlice.GroupId);
            int promoteIdx = -1;
            int silenceIdx = -1;
            for (int i = 0; i < sync.MemberActions.Count; i++)
            {
                if (sync.MemberActions[i].Kind == GovernanceActionKind.PromoteModerator)
                {
                    promoteIdx = i;
                }
                if (sync.MemberActions[i].TargetAuthorId == pCarol.AuthorId &&
                    sync.MemberActions[i].Kind == GovernanceActionKind.MemberModeration)
                {
                    silenceIdx = i;
                }
            }
            Assert(promoteIdx >= 0 && silenceIdx >= 0 && promoteIdx < silenceIdx,
                $"PromoteModerator ({promoteIdx}) must precede MemberModeration ({silenceIdx}) in sync payload.");

            // Even if MemberActions are shuffled (silence before promote), ApplySyncPayload must apply moderators first
            var reversedSync = sync with { MemberActions = sync.MemberActions.Reverse().ToList() };
            Assert(mCarol.ApplySyncPayload(reversedSync, acct.VerifySignature, out string? applyErr),
                $"ApplySyncPayload failed: {applyErr}");
            Assert(mCarol.TryGetGroupGovernanceState(gAlice.GroupId, out GroupGovernanceState? gCarol) &&
                   gCarol is not null &&
                   gCarol.ActiveModerators.ContainsKey(pBob.AuthorId) &&
                   gCarol.GetMemberStatus(pCarol.AuthorId) == MemberStatus.Silenced,
                "Carol's synced state must have Bob as moderator and Carol as Silenced.");

            await facade.RemoveModeratorAsync(gAlice, pBob.AuthorId);
            Assert(!facade.GetModerators(gAlice).ContainsKey(pBob.AuthorId), "Bob must be removed after RemoveModeratorAsync.");

            // Verify a moderator cannot silence/ban another active moderator, and it only takes effect after demotion
            using AccountSession sCarol = await acct.UnlockAccountAsync(pCarol.AuthorId, null);
            await facade.AddModeratorAsync(gAlice, pBob.AuthorId, pBob.PublicKeySpkiBase64, targetLastKnownNodeId: nBob);
            await facade.AddModeratorAsync(gAlice, pCarol.AuthorId, pCarol.PublicKeySpkiBase64, targetLastKnownNodeId: nCarol);
            govService.SetMemberStatus(sAlice, gAlice, pBob.AuthorId, pBob.PublicKeySpkiBase64, MemberStatus.Admitted, "active", nBob);
            govService.SetMemberStatus(sAlice, gAlice, pCarol.AuthorId, pCarol.PublicKeySpkiBase64, MemberStatus.Admitted, "active", nCarol);

            // Carol (mod) tries to ban Bob (mod) at clock C -> ignored while Bob is still an active moderator
            ModerationAction carolBansBob = govService.SignModerationAction(
                sCarol, gAlice, pBob.AuthorId, pBob.PublicKeySpkiBase64, MemberStatus.Banned, "mod coup", nBob);
            Assert(GroupGovernanceEngine.TryApplyModerationAction(gAlice, carolBansBob, acct.VerifySignature, out _, out _),
                "Action should be ingested into log.");
            Assert(gAlice.GetMemberStatus(pBob.AuthorId) == MemberStatus.Admitted,
                "Active moderator Bob must NOT be banned by another moderator Carol.");

            // Owner demotes Bob at an earlier/same clock (or Carol re-issues after demotion) -> now Bob is demoted and ban applies
            await facade.RemoveModeratorAsync(gAlice, pBob.AuthorId);
            ModerationAction carolBansDemotedBob = govService.SignModerationAction(
                sCarol, gAlice, pBob.AuthorId, pBob.PublicKeySpkiBase64, MemberStatus.Banned, "after demote", nBob);
            Assert(GroupGovernanceEngine.TryApplyModerationAction(gAlice, carolBansDemotedBob, acct.VerifySignature, out _, out _),
                "Ban after demotion should succeed.");
            Assert(gAlice.GetMemberStatus(pBob.AuthorId) == MemberStatus.Banned,
                "Once Bob is demoted, Carol's ban must apply.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestGroupScopedBanAndComposerBlockAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_ban_scope_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var acct = new AccountService(tempRoot);
            AccountProfile pAlice = await acct.CreateAccountAsync("Alice", null);
            AccountProfile pBob = await acct.CreateAccountAsync("Bob", null);
            using AccountSession sAlice = await acct.UnlockAccountAsync(pAlice.AuthorId, null);

            var govService = new GroupGovernanceService(acct);
            var chatService = new ChatEventService(acct);
            var tpService = new TrustedpeerService(acct);
            var facade = new WhispernetClientFacade(acct, govService, chatService, tpService);

            var bus = new Dictionary<NodeId, ToggleableMeshTransport>();
            var nAlice = new NodeId("ban-alice");
            var nBob = new NodeId("ban-bob");
            using var tAlice = new ToggleableMeshTransport(nAlice, bus);
            using var tBob = new ToggleableMeshTransport(nBob, bus);
            var mAlice = new GroupMeshService(tAlice);
            var mBob = new GroupMeshService(tBob);
            tAlice.StartAcceptLoop(mAlice.HandleIncomingPayload, CancellationToken.None);
            tBob.StartAcceptLoop(mBob.HandleIncomingPayload, CancellationToken.None);

            // Create Group A (Alice + Bob) and Group B (Alice + Bob)
            GroupGovernanceState gA = await govService.CreateGroupAsync(sAlice, "Group A", creatorNodeId: nAlice);
            GroupGovernanceState gB = await govService.CreateGroupAsync(sAlice, "Group B", creatorNodeId: nAlice);
            govService.SetMemberStatus(sAlice, gA, pBob.AuthorId, pBob.PublicKeySpkiBase64, MemberStatus.Admitted, "join", nBob);
            govService.SetMemberStatus(sAlice, gB, pBob.AuthorId, pBob.PublicKeySpkiBase64, MemberStatus.Admitted, "join", nBob);

            mAlice.RegisterGroup(gA);
            mAlice.RegisterGroup(gB);

            // Ban Bob in Group A ONLY -> Bob still shares Group B, so physical connection MUST NOT close
            govService.SetMemberStatus(sAlice, gA, pBob.AuthorId, pBob.PublicKeySpkiBase64, MemberStatus.Banned, "spam", nBob);
            mAlice.RegisterGroup(gA);
            Assert(mAlice.TryGetConversationState(gA.GroupId.Value, out NodeState? stateA) && !stateA!.HyParView.ActiveView.Contains(nBob),
                "Banned Bob must be evicted from Group A ActiveView.");
            Assert(!tAlice.ClosedConnections.Contains(nBob), "Physical connection to Bob must remain open while Group B is shared.");

            // Group A DagSyncRequest from Bob must be dropped; Group B DagSyncRequest must still fire
            var syncRequests = new List<GroupId>();
            mAlice.DagSyncRequestReceived += req => syncRequests.Add(req.GroupId);
            var emptyDagA = new ChatRoomDagState(ChannelId.DefaultGeneralFor(gA.GroupId).ToBytes());
            var emptyDagB = new ChatRoomDagState(ChannelId.DefaultGeneralFor(gB.GroupId).ToBytes());
            await mBob.SendDagSyncRequestAsync(nAlice, gA.GroupId, emptyDagA);
            await mBob.SendDagSyncRequestAsync(nAlice, gB.GroupId, emptyDagB);
            Assert(!syncRequests.Contains(gA.GroupId) && syncRequests.Contains(gB.GroupId),
                "DagSyncRequest must be rejected only for Group A, not Group B.");

            // Remove Bob from Group B as well (no shared groups, not trusted peer) -> banning/re-registering closes connection
            govService.SetMemberStatus(sAlice, gB, pBob.AuthorId, pBob.PublicKeySpkiBase64, MemberStatus.Banned, "left", nBob);
            mAlice.RegisterGroup(gB);
            Assert(tAlice.ClosedConnections.Contains(nBob), "Physical connection to Bob must close when no groups/trusted-peer links remain.");

            // Verify ComposerBlockChanged & IsComposerBlocked for Silenced/Banned moderation
            var blockEvents = new List<(bool Blocked, int? Bits)>();
            facade.ComposerBlockChanged += (b, bits) => blockEvents.Add((b, bits));
            facade.SetComposerModerationBlocked(true);
            Assert(facade.IsComposerBlocked, "IsComposerBlocked must be true when silenced/banned.");
            facade.SetComposerModerationBlocked(false);
            Assert(!facade.IsComposerBlocked, "IsComposerBlocked must be false when unblocked.");
            Assert(blockEvents.Count == 2 && blockEvents[0] == (true, null) && blockEvents[1] == (false, null),
                "ComposerBlockChanged must fire (true, null) then (false, null) on moderation block toggle.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestGroupHotColdSaturationControlAsync()
    {
        Assert(GroupMeshService.DefaultMaxHotGroups == 10, "DefaultMaxHotGroups must be 10.");
        Assert(GroupMeshService.DefaultColdActiveViewSize == 2, "DefaultColdActiveViewSize must be 2.");

        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_hotcold_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var accountService = new AccountService(tempRoot);
            AccountProfile prof = await accountService.CreateAccountAsync("Alice", null);
            using AccountSession session = await accountService.UnlockAccountAsync(prof.AuthorId, null);
            var govService = new GroupGovernanceService(accountService);
            var chatService = new ChatEventService(accountService);
            var tpService = new TrustedpeerService(accountService);
            var facade = new WhispernetClientFacade(accountService, govService, chatService, tpService);

            var bus = new Dictionary<NodeId, ToggleableMeshTransport>();
            using var transport = new ToggleableMeshTransport(new NodeId("self-node"), bus);
            var mesh = new GroupMeshService(transport, maxHotGroups: 2, coldActiveViewSize: 2);
            facade.AttachRuntime(session, transport, mesh, null);

            var transitions = new List<(GroupId Id, GroupActivityState State)>();
            facade.GroupStateChanged += (gid, st) => transitions.Add((gid, st));

            var peers = new[]
            {
                new NodeId("p1"),
                new NodeId("p2"),
                new NodeId("p3"),
                new NodeId("p4")
            };

            GroupGovernanceState g1 = await govService.CreateGroupAsync(session, "Group 1", creatorNodeId: transport.SelfId);
            GroupGovernanceState g2 = await govService.CreateGroupAsync(session, "Group 2", creatorNodeId: transport.SelfId);
            GroupGovernanceState g3 = await govService.CreateGroupAsync(session, "Group 3", creatorNodeId: transport.SelfId);

            mesh.RegisterGroup(g1, peers);
            await Task.Delay(15);
            mesh.RegisterGroup(g2, peers);

            // Below threshold (<= 2 Hot groups): EvaluateColdTransitions must NOT make any group dormant
            int cooledBelow = mesh.EvaluateColdTransitions(DateTimeOffset.UtcNow.AddHours(2));
            Assert(cooledBelow == 0, "Below MaxHotGroups threshold, no group should go Cold.");
            Assert(facade.GetGroupState(g1.GroupId) == GroupActivityState.Hot && facade.GetGroupState(g2.GroupId) == GroupActivityState.Hot,
                "Both groups must remain Hot below threshold.");

            // Adding a 3rd group exceeds MaxHotGroups=2 -> LRU group (g1) transitions to Cold with 2 active connections kept
            await Task.Delay(15);
            mesh.RegisterGroup(g3, peers);
            Assert(facade.GetGroupState(g1.GroupId) == GroupActivityState.Cold, "LRU group g1 should transition to Cold above threshold.");
            Assert(facade.GetGroupState(g2.GroupId) == GroupActivityState.Hot && facade.GetGroupState(g3.GroupId) == GroupActivityState.Hot,
                "g2 and g3 should remain Hot.");
            Assert(mesh.TryGetConversationState(g1.GroupId.Value, out NodeState? g1State) &&
                   g1State is not null &&
                   g1State.HyParView.ActiveView.Count == 2,
                $"Cold group g1 must keep 2 active connections, got {g1State?.HyParView.ActiveView.Count}.");
            Assert(transitions.Any(t => t.Id == g1.GroupId && t.State == GroupActivityState.Cold),
                "Facade.GroupStateChanged should fire Cold for g1.");

            // Promote g1 back to Hot via Facade -> g1 becomes Hot (4 peers restored), g2 becomes Cold (2 peers kept)
            GroupActivityState newState = await facade.SetGroupHotAsync(g1.GroupId);
            Assert(newState == GroupActivityState.Hot, "SetGroupHotAsync must return Hot.");
            Assert(mesh.TryGetConversationState(g1.GroupId.Value, out NodeState? g1Hot) &&
                   g1Hot is not null &&
                   g1Hot.HyParView.ActiveView.Count == 4,
                $"Restored Hot group g1 should have 4 active connections, got {g1Hot?.HyParView.ActiveView.Count}.");
            Assert(facade.GetGroupState(g2.GroupId) == GroupActivityState.Cold, "g2 should now be Cold.");
            Assert(facade.GetAllGroupStates().Count == 3, "GetAllGroupStates should report all 3 groups.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestDailyMutualTrustedPeerSyncAndRelayAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_mutual_sync_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var acctAlice = new AccountService(Path.Combine(tempRoot, "alice"));
            var acctBob = new AccountService(Path.Combine(tempRoot, "bob"));
            var acctCarol = new AccountService(Path.Combine(tempRoot, "carol"));
            var acctDave = new AccountService(Path.Combine(tempRoot, "dave"));
            var acctEve = new AccountService(Path.Combine(tempRoot, "eve"));

            AccountProfile pAlice = await acctAlice.CreateAccountAsync("Alice", null);
            AccountProfile pBob = await acctBob.CreateAccountAsync("Bob", null);
            AccountProfile pCarol = await acctCarol.CreateAccountAsync("Carol", null);
            AccountProfile pDave = await acctDave.CreateAccountAsync("Dave", null);
            AccountProfile pEve = await acctEve.CreateAccountAsync("Eve", null);

            using AccountSession sAlice = await acctAlice.UnlockAccountAsync(pAlice.AuthorId, null);
            using AccountSession sBob = await acctBob.UnlockAccountAsync(pBob.AuthorId, null);

            var bus = new Dictionary<NodeId, ToggleableMeshTransport>();
            var nAlice = new NodeId("n-alice");
            var nBob = new NodeId("n-bob");
            var nCarol = new NodeId("n-carol");
            var nDave = new NodeId("n-dave");
            var nEve = new NodeId("n-eve");

            using var tAlice = new ToggleableMeshTransport(nAlice, bus);
            using var tBob = new ToggleableMeshTransport(nBob, bus);
            var mAlice = new GroupMeshService(tAlice);
            var mBob = new GroupMeshService(tBob);
            tAlice.StartAcceptLoop(mAlice.HandleIncomingPayload, CancellationToken.None);
            tBob.StartAcceptLoop(mBob.HandleIncomingPayload, CancellationToken.None);

            using var fAlice = new TrustedpeerService(acctAlice);
            using var fBob = new TrustedpeerService(acctBob);
            await fAlice.LoadFromVaultAsync(sAlice);
            await fBob.LoadFromVaultAsync(sBob);

            static async Task MakeMutualTrustedPeersAsync(TrustedpeerService a, AccountProfile pa, NodeId na, TrustedpeerService b, AccountProfile pb, NodeId nb)
            {
                await a.SendTrustedPeerRequestAsync(pb.AuthorId, pb.PublicKeySpkiBase64, pb.Username, nb);
                await b.SendTrustedPeerRequestAsync(pa.AuthorId, pa.PublicKeySpkiBase64, pa.Username, na);
            }

            mAlice.TrustedPeerRequestReceived += pkt => _ = fAlice.HandleIncomingTrustedPeerRequestAsync(pkt);
            mAlice.TrustedPeerResponseReceived += pkt => _ = fAlice.HandleIncomingTrustedPeerResponseAsync(pkt);
            mAlice.TrustedPeerPacketAckReceived += ack => _ = fAlice.HandleIncomingTrustedPeerPacketAckAsync(ack);
            mAlice.MutualTrustedPeerSyncReceived += pkt => _ = fAlice.HandleIncomingMutualTrustedPeerSyncAsync(pkt);

            mBob.TrustedPeerRequestReceived += pkt => _ = fBob.HandleIncomingTrustedPeerRequestAsync(pkt);
            mBob.TrustedPeerResponseReceived += pkt => _ = fBob.HandleIncomingTrustedPeerResponseAsync(pkt);
            mBob.TrustedPeerPacketAckReceived += ack => _ = fBob.HandleIncomingTrustedPeerPacketAckAsync(ack);
            mBob.MutualTrustedPeerSyncReceived += pkt => _ = fBob.HandleIncomingMutualTrustedPeerSyncAsync(pkt);

            fAlice.AttachMesh(tAlice, mAlice, null);
            fBob.AttachMesh(tBob, mBob, null);

            // Alice <-> Bob
            await MakeMutualTrustedPeersAsync(fAlice, pAlice, nAlice, fBob, pBob, nBob);
            for (int i = 0; i < 20 && (!fAlice.IsTrustedPeer(pBob.AuthorId) || !fBob.IsTrustedPeer(pAlice.AuthorId)); i++)
            {
                await Task.Delay(30);
            }
            Assert(fAlice.IsTrustedPeer(pBob.AuthorId) && fBob.IsTrustedPeer(pAlice.AuthorId), "Alice and Bob must be Accepted trusted peers.");

            // Add Carol as mutual trusted peer, Dave only for Alice, Eve only for Bob (no shared groups)
            using AccountSession sCarol = await acctCarol.UnlockAccountAsync(pCarol.AuthorId, null);
            using AccountSession sDave = await acctDave.UnlockAccountAsync(pDave.AuthorId, null);
            using AccountSession sEve = await acctEve.UnlockAccountAsync(pEve.AuthorId, null);
            using var tCarol = new ToggleableMeshTransport(nCarol, bus);
            using var tDave = new ToggleableMeshTransport(nDave, bus);
            using var tEve = new ToggleableMeshTransport(nEve, bus);
            var mCarol = new GroupMeshService(tCarol);
            var mDave = new GroupMeshService(tDave);
            var mEve = new GroupMeshService(tEve);
            tCarol.StartAcceptLoop(mCarol.HandleIncomingPayload, CancellationToken.None);
            tDave.StartAcceptLoop(mDave.HandleIncomingPayload, CancellationToken.None);
            tEve.StartAcceptLoop(mEve.HandleIncomingPayload, CancellationToken.None);
            using var fCarol = new TrustedpeerService(acctCarol);
            using var fDave = new TrustedpeerService(acctDave);
            using var fEve = new TrustedpeerService(acctEve);
            await fCarol.LoadFromVaultAsync(sCarol);
            await fDave.LoadFromVaultAsync(sDave);
            await fEve.LoadFromVaultAsync(sEve);
            mCarol.TrustedPeerRequestReceived += pkt => _ = fCarol.HandleIncomingTrustedPeerRequestAsync(pkt);
            mDave.TrustedPeerRequestReceived += pkt => _ = fDave.HandleIncomingTrustedPeerRequestAsync(pkt);
            mEve.TrustedPeerRequestReceived += pkt => _ = fEve.HandleIncomingTrustedPeerRequestAsync(pkt);
            fCarol.AttachMesh(tCarol, mCarol, null);
            fDave.AttachMesh(tDave, mDave, null);
            fEve.AttachMesh(tEve, mEve, null);

            await fAlice.SendTrustedPeerRequestAsync(pCarol.AuthorId, pCarol.PublicKeySpkiBase64, "Carol", nCarol);
            await fCarol.AcceptTrustedPeerRequestAsync(pAlice.AuthorId);
            await fBob.SendTrustedPeerRequestAsync(pCarol.AuthorId, pCarol.PublicKeySpkiBase64, "Carol", nCarol);
            await fCarol.AcceptTrustedPeerRequestAsync(pBob.AuthorId);
            await fAlice.SendTrustedPeerRequestAsync(pDave.AuthorId, pDave.PublicKeySpkiBase64, "Dave", nDave);
            await fDave.AcceptTrustedPeerRequestAsync(pAlice.AuthorId);
            await fBob.SendTrustedPeerRequestAsync(pEve.AuthorId, pEve.PublicKeySpkiBase64, "Eve", nEve);
            await fEve.AcceptTrustedPeerRequestAsync(pBob.AuthorId);

            // Wait for Carol/Dave/Eve accept responses to land
            for (int i = 0; i < 40 && (!fAlice.IsTrustedPeer(pCarol.AuthorId) || !fBob.IsTrustedPeer(pCarol.AuthorId) || !fAlice.IsTrustedPeer(pDave.AuthorId) || !fBob.IsTrustedPeer(pEve.AuthorId)); i++)
            {
                await Task.Delay(30);
            }

            // Trigger daily mutual trusted peer sync between Alice and Bob
            await fAlice.SyncMutualTrustedPeersIfDueAsync(nBob);
            for (int i = 0; i < 40 && (fAlice.GetMutualTrustedPeersWith(pBob.AuthorId).Count == 0 || fBob.GetMutualTrustedPeersWith(pAlice.AuthorId).Count == 0); i++)
            {
                await Task.Delay(30);
            }

            IReadOnlySet<AuthorId> aliceMutuals = fAlice.GetMutualTrustedPeersWith(pBob.AuthorId);
            IReadOnlySet<AuthorId> bobMutuals = fBob.GetMutualTrustedPeersWith(pAlice.AuthorId);
            Assert(aliceMutuals.Count == 1 && aliceMutuals.Contains(pCarol.AuthorId), "Alice should discover only Carol as mutual trusted peer with Bob.");
            Assert(bobMutuals.Count == 1 && bobMutuals.Contains(pCarol.AuthorId), "Bob should discover only Carol as mutual trusted peer with Alice.");

            // SelectTopRelays with NO shared groups must pick Carol (mutual trusted peer) first
            IReadOnlyList<RelayCandidateScore> relays = ProphetRoutingEngine.SelectTopRelays(
                pAlice.AuthorId,
                pBob.AuthorId,
                Array.Empty<GroupGovernanceState>(),
                new Dictionary<AuthorId, PeerActivityProfile>(),
                new Dictionary<AuthorId, double>(),
                DateTimeOffset.UtcNow,
                maxRelays: 1,
                acceptedTrustedPeers: fAlice.GetAcceptedTrustedPeers(),
                mutualTrustedPeersWithRecipient: aliceMutuals);
            Assert(relays.Count == 1 && relays[0].AuthorId == pCarol.AuthorId, "SelectTopRelays must select mutual trusted peer Carol when no shared groups exist.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestTrustedPeerRetryAckAndTtlAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_trustedPeer_ack_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            // Use separate storage roots so [TEST-ONLY] same-daemon filesystem loopback does not short-circuit network delivery
            var acctAlice = new AccountService(Path.Combine(tempRoot, "alice"));
            var acctBob = new AccountService(Path.Combine(tempRoot, "bob"));
            AccountProfile profAlice = await acctAlice.CreateAccountAsync("Alice", null);
            AccountProfile profBob = await acctBob.CreateAccountAsync("Bob", null);
            using AccountSession sessAlice = await acctAlice.UnlockAccountAsync(profAlice.AuthorId, null);
            using AccountSession sessBob = await acctBob.UnlockAccountAsync(profBob.AuthorId, null);

            var bus = new Dictionary<NodeId, ToggleableMeshTransport>();
            var nodeAlice = new NodeId("node-alice");
            var nodeBob = new NodeId("node-bob");
            using var transAlice = new ToggleableMeshTransport(nodeAlice, bus);
            using var transBob = new ToggleableMeshTransport(nodeBob, bus) { Online = false };
            var meshAlice = new GroupMeshService(transAlice);
            var meshBob = new GroupMeshService(transBob);
            transAlice.StartAcceptLoop(meshAlice.HandleIncomingPayload, CancellationToken.None);
            transBob.StartAcceptLoop(meshBob.HandleIncomingPayload, CancellationToken.None);

            using var trustedPeerAlice = new TrustedpeerService(acctAlice, retryInterval: TimeSpan.FromMilliseconds(60), pendingLifetime: TimeSpan.FromDays(7));
            using var trustedPeerBob = new TrustedpeerService(acctBob, retryInterval: TimeSpan.FromMilliseconds(60), pendingLifetime: TimeSpan.FromDays(7));
            await trustedPeerAlice.LoadFromVaultAsync(sessAlice);
            await trustedPeerBob.LoadFromVaultAsync(sessBob);

            meshAlice.TrustedPeerRequestReceived += pkt => _ = trustedPeerAlice.HandleIncomingTrustedPeerRequestAsync(pkt);
            meshAlice.TrustedPeerResponseReceived += pkt => _ = trustedPeerAlice.HandleIncomingTrustedPeerResponseAsync(pkt);
            meshAlice.TrustedPeerPacketAckReceived += ack => _ = trustedPeerAlice.HandleIncomingTrustedPeerPacketAckAsync(ack);

            meshBob.TrustedPeerRequestReceived += pkt => _ = trustedPeerBob.HandleIncomingTrustedPeerRequestAsync(pkt);
            meshBob.TrustedPeerResponseReceived += pkt => _ = trustedPeerBob.HandleIncomingTrustedPeerResponseAsync(pkt);
            meshBob.TrustedPeerPacketAckReceived += ack => _ = trustedPeerBob.HandleIncomingTrustedPeerPacketAckAsync(ack);

            trustedPeerAlice.AttachMesh(transAlice, meshAlice, null);
            trustedPeerBob.AttachMesh(transBob, meshBob, null);

            // 1. Alice sends trust request while Bob is offline -> queued for retry
            await trustedPeerAlice.SendTrustedPeerRequestAsync(profBob.AuthorId, profBob.PublicKeySpkiBase64, "Bob", nodeBob);
            Assert(trustedPeerAlice.PendingOutboundCount == 1, "TrustedPeerRequest should be queued awaiting ACK.");
            Assert(trustedPeerBob.GetIncomingRequests().Count == 0, "Offline Bob should not have received request yet.");

            // 2. Bob comes online -> 60ms retry loop delivers TrustedPeerRequest, Bob sends TrustedPeerPacketAck, Alice clears queue
            transBob.Online = true;
            for (int i = 0; i < 40 && (trustedPeerBob.GetIncomingRequests().Count == 0 || trustedPeerAlice.PendingOutboundCount > 0); i++)
            {
                await Task.Delay(50);
            }
            Assert(trustedPeerBob.GetIncomingRequests().Count == 1, "Bob should receive retried TrustedPeerRequest after coming online.");
            Assert(trustedPeerAlice.PendingOutboundCount == 0, "Alice should clear TrustedPeerRequest from pending outbound after receiving TrustedPeerPacketAck.");

            // 3. Alice goes offline; Bob accepts -> TrustedPeerResponse queued awaiting Alice's ACK
            transAlice.Online = false;
            await trustedPeerBob.AcceptTrustedPeerRequestAsync(profAlice.AuthorId);
            Assert(trustedPeerBob.IsTrustedPeer(profAlice.AuthorId), "Bob should have Alice as Accepted.");
            Assert(trustedPeerBob.PendingOutboundCount == 1, "Bob should queue TrustedPeerResponse awaiting Alice's ACK.");

            // 4. Alice comes back online -> retry loop delivers TrustedPeerResponse, Alice sends TrustedPeerPacketAck, Bob clears queue
            transAlice.Online = true;
            for (int i = 0; i < 40 && (!trustedPeerAlice.IsTrustedPeer(profBob.AuthorId) || trustedPeerBob.PendingOutboundCount > 0); i++)
            {
                await Task.Delay(50);
            }
            Assert(trustedPeerAlice.IsTrustedPeer(profBob.AuthorId), "Alice should become Accepted after receiving retried TrustedPeerResponse.");
            Assert(trustedPeerBob.PendingOutboundCount == 0, "Bob should clear TrustedPeerResponse from pending outbound after receiving TrustedPeerPacketAck.");

            // 5. 7-day TTL expiration for PendingOutgoing ("pending sent")
            var acctTtl = new AccountService(Path.Combine(tempRoot, "ttl"));
            AccountProfile profTtl = await acctTtl.CreateAccountAsync("TtlUser", null);
            using AccountSession sessTtl = await acctTtl.UnlockAccountAsync(profTtl.AuthorId, null);
            using var trustedPeerTtl = new TrustedpeerService(acctTtl, retryInterval: TimeSpan.FromMinutes(30), pendingLifetime: TimeSpan.FromMilliseconds(50));
            await trustedPeerTtl.LoadFromVaultAsync(sessTtl);
            await trustedPeerTtl.SendTrustedPeerRequestAsync(profBob.AuthorId, profBob.PublicKeySpkiBase64, "Bob", new NodeId("offline-bob"));
            Assert(trustedPeerTtl.GetOutgoingRequests().Count == 1 && trustedPeerTtl.PendingOutboundCount == 1, "PendingOutgoing should exist before TTL.");

            await Task.Delay(90);
            await trustedPeerTtl.FlushPendingOutboundAsync();
            Assert(trustedPeerTtl.GetOutgoingRequests().Count == 0, "PendingOutgoing should expire and disappear after TTL.");
            Assert(trustedPeerTtl.PendingOutboundCount == 0, "Expired outbound packet should be pruned after TTL.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestTrustedpeerServiceVaultAndPolicyAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_trustedPeer_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var accountService = new AccountService(tempRoot);
            AccountProfile profAlice = await accountService.CreateAccountAsync("Alice", null);
            AccountProfile profBob = await accountService.CreateAccountAsync("Bob", null);
            using AccountSession sessAlice = await accountService.UnlockAccountAsync(profAlice.AuthorId, null);
            using AccountSession sessBob = await accountService.UnlockAccountAsync(profBob.AuthorId, null);

            var aliceTrustedPeers = new TrustedpeerService(accountService);
            var bobTrustedPeers = new TrustedpeerService(accountService);
            await aliceTrustedPeers.LoadFromVaultAsync(sessAlice);
            await bobTrustedPeers.LoadFromVaultAsync(sessBob);

            string bobLink = bobTrustedPeers.CreateTrustedPeerLink(sessBob, new NodeId("node-bob"));
            TrustedPeerInvitationData parsed = TrustedpeerService.ParseTrustedPeerLink(bobLink);
            Assert(parsed.AuthorId == profBob.AuthorId && parsed.DisplayName == "Bob", "Trusted peer link round-trip mismatch.");

            // Alice sends request to Bob (local account on same root -> writes to [TEST-ONLY] test-loopback-trusted-peer-inbox)
            TrustedPeerEntry outEntry = await aliceTrustedPeers.SendTrustedPeerRequestAsync(
                parsed.AuthorId, parsed.PublicKeySpkiBase64, parsed.DisplayName, recipientNodeId: null);
            Assert(outEntry.Status == TrustedPeerStatus.PendingOutgoing, "Expected PendingOutgoing on Alice.");

            // Bob consumes the [TEST-ONLY] loopback inbox and sees Alice's incoming request
            await bobTrustedPeers.ConsumeTestLoopbackInboxAsync();
            Assert(bobTrustedPeers.GetIncomingRequests().Count == 1, "Expected 1 incoming request on Bob via loopback inbox.");

            // Bob accepts
            await bobTrustedPeers.AcceptTrustedPeerRequestAsync(profAlice.AuthorId);
            Assert(bobTrustedPeers.IsTrustedPeer(profAlice.AuthorId), "Bob should have Alice as trusted peer.");

            // Test same-daemon DM loopback between Bob and Alice
            var sameDaemonNode = new NodeId("same-daemon-node");
            using var sharedTransport = new SameDaemonLoopbackTestTransport(sameDaemonNode);
            var sharedMesh = new GroupMeshService(sharedTransport);
            var bobDmRepo = new SqliteDirectMessageRepository(WhispernetPaths.GetDirectMessagesDbPath(tempRoot, profBob.AuthorId));
            var aliceDmRepo = new SqliteDirectMessageRepository(WhispernetPaths.GetDirectMessagesDbPath(tempRoot, profAlice.AuthorId));
            await bobDmRepo.InitializeAsync();
            await aliceDmRepo.InitializeAsync();
            using var bobDm = new DirectMessagingService(accountService, sessBob, sharedTransport, sharedMesh, bobDmRepo, () => Array.Empty<GroupGovernanceState>());
            using var aliceDm = new DirectMessagingService(accountService, sessAlice, sharedTransport, sharedMesh, aliceDmRepo, () => Array.Empty<GroupGovernanceState>());

            DirectMessageRecord? aliceGotDm = null;
            aliceDm.DirectMessageReceived += rec => aliceGotDm = rec;

            DirectMessageRecord sentDm = await bobDm.SendDirectMessageAsync(
                profAlice.AuthorId,
                "Hello Alice on same daemon!",
                profAlice.PublicKeySpkiBase64,
                sameDaemonNode);
            Assert(sentDm.Status == DirectMessageStatus.Delivered, $"Expected Delivered via same-daemon loopback, got {sentDm.Status}.");

            await aliceDm.ConsumeTestLoopbackInboxAsync();
            Assert(aliceGotDm is not null && aliceGotDm.Content == "Hello Alice on same daemon!", "Alice should receive Bob's DM via same-daemon loopback.");

            // Test DM policy toggle & vault persistence
            Assert(bobTrustedPeers.IsAuthorAllowedForDm(new AuthorId("stranger")), "By default untrusted peers should be allowed for DMs.");
            await bobTrustedPeers.SetRestrictDmsToTrustedPeersAsync(true);
            Assert(!bobTrustedPeers.IsAuthorAllowedForDm(new AuthorId("stranger")), "Non-trustedPeer should be blocked when RestrictDmsToTrustedPeers=true.");
            Assert(bobTrustedPeers.IsAuthorAllowedForDm(profAlice.AuthorId), "Accepted trusted peer should remain allowed.");

            // Reload from vault and verify persistence
            var bobReloaded = new TrustedpeerService(accountService);
            await bobReloaded.LoadFromVaultAsync(sessBob);
            Assert(bobReloaded.IsTrustedPeer(profAlice.AuthorId), "Accepted trusted peer should persist in vault.");
            Assert(bobReloaded.RestrictDmsToTrustedPeers, "RestrictDmsToTrustedPeers setting should persist in vault.");

            // Remove trustedPeer
            await bobReloaded.RemoveTrustedPeerAsync(profAlice.AuthorId);
            Assert(!bobReloaded.IsTrustedPeer(profAlice.AuthorId), "TrustedPeer should be removed.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private sealed class SameDaemonLoopbackTestTransport : IMeshTransport
    {
        public SameDaemonLoopbackTestTransport(NodeId selfId) => SelfId = selfId;
        public NodeId SelfId { get; }
        public string SelfTicket => SelfId.Value;
        public bool HasActiveConnection(NodeId target) => false;
        public Task<bool> ConnectSmartAsync(NodeId target, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default) => Task.FromResult(false);
        public Task SendUniAsync(NodeId target, byte[] payload, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default) => Task.CompletedTask;
        public void CloseConnection(NodeId target) { }
        public void StartAcceptLoop(Action<byte[]> onPayloadReceived, CancellationToken ct = default) { }
        public void Dispose() { }
    }

    private static void TestNotificationHeadVsMiddleHistory()
    {
        using var aliceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var bobKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] aliceSpki = aliceKey.ExportSubjectPublicKeyInfo();
        byte[] bobSpki = bobKey.ExportSubjectPublicKeyInfo();
        var aliceId = new AuthorId(Convert.ToHexStringLower(SHA256.HashData(aliceSpki)));
        var bobId = new AuthorId(Convert.ToHexStringLower(SHA256.HashData(bobSpki)));
        byte[] roomId = SHA256.HashData(Encoding.UTF8.GetBytes("test-room"));

        ChatEvent MakeEvt(ECDsa key, byte[] spki, ulong clock, byte[][] parents, string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            byte[] eventId = CausalDagEngine.ComputeEventId(parents, payload);
            ulong ts = 1700000000000UL + clock;
            byte[] signable = ChatEvent.BuildSignableBytes(eventId, roomId, spki, parents, clock, ts, payload);
            byte[] sig = key.SignData(signable, HashAlgorithmName.SHA256);
            return new ChatEvent(eventId, roomId, spki, parents, clock, ts, payload, sig);
        }

        ChatEvent e1 = MakeEvt(bobKey, bobSpki, 1, Array.Empty<byte[]>(), "msg-1");
        ChatEvent e2 = MakeEvt(bobKey, bobSpki, 2, new[] { e1.EventId }, "msg-2");
        ChatEvent e3Middle = MakeEvt(bobKey, bobSpki, 3, new[] { e2.EventId }, "msg-3-middle");
        ChatEvent e5Head = MakeEvt(bobKey, bobSpki, 5, new[] { e2.EventId }, "msg-5-head");
        ChatEvent e6NewHead = MakeEvt(bobKey, bobSpki, 6, new[] { e5Head.EventId }, "msg-6-new-head");
        ChatEvent e7SelfHead = MakeEvt(aliceKey, aliceSpki, 7, new[] { e6NewHead.EventId }, "msg-7-self");

        static bool VerifySig(ReadOnlySpan<byte> spki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> sig)
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out _);
            return ecdsa.VerifyData(data, sig, HashAlgorithmName.SHA256);
        }

        var dag = new ChatRoomDagState(roomId);
        Assert(CausalDagEngine.TryIngestEvent(dag, e1, VerifySig, out _), "e1 insert");
        Assert(CausalDagEngine.TryIngestEvent(dag, e2, VerifySig, out _), "e2 insert");
        Assert(CausalDagEngine.TryIngestEvent(dag, e5Head, VerifySig, out _), "e5 insert");

        // Insert e3 in the middle of history -> must NOT notify
        List<ChatEvent> beforeMiddle = dag.SortedHistory.ToList();
        Assert(CausalDagEngine.TryIngestEvent(dag, e3Middle, VerifySig, out _), "e3 insert");
        Assert(!NotificationEvaluator.IsHeadMessageInsertion(beforeMiddle, dag.SortedHistory, new[] { e3Middle }, aliceId, out _),
            "Middle-of-history insertion must NOT trigger notification.");

        // Insert e6 at the top/head -> MUST notify
        List<ChatEvent> beforeHead = dag.SortedHistory.ToList();
        Assert(CausalDagEngine.TryIngestEvent(dag, e6NewHead, VerifySig, out _), "e6 insert");
        Assert(NotificationEvaluator.IsHeadMessageInsertion(beforeHead, dag.SortedHistory, new[] { e6NewHead }, aliceId, out ChatEvent? headEvt) && headEvt?.EventIdHex == e6NewHead.EventIdHex,
            "Head insertion must trigger notification.");

        // Insert e7 authored by self -> must NOT notify
        List<ChatEvent> beforeSelf = dag.SortedHistory.ToList();
        Assert(CausalDagEngine.TryIngestEvent(dag, e7SelfHead, VerifySig, out _), "e7 insert");
        Assert(!NotificationEvaluator.IsHeadMessageInsertion(beforeSelf, dag.SortedHistory, new[] { e7SelfHead }, aliceId, out _),
            "Self-authored head message must NOT trigger notification.");

        // DM head vs older message check
        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        var dmLatest = new DirectMessageRecord(Guid.NewGuid(), bobId, false, "latest", DirectMessageStatus.Delivered, t0);
        var dmOlder = new DirectMessageRecord(Guid.NewGuid(), bobId, false, "old-backfill", DirectMessageStatus.Delivered, t0.AddMinutes(-5));
        var dmNewer = new DirectMessageRecord(Guid.NewGuid(), bobId, false, "newer", DirectMessageStatus.Delivered, t0.AddSeconds(5));
        Assert(!NotificationEvaluator.IsHeadDirectMessage(new[] { dmLatest }, dmOlder), "Older DM backfill must NOT notify.");
        Assert(NotificationEvaluator.IsHeadDirectMessage(new[] { dmLatest }, dmNewer), "Newer DM must notify.");
    }

    private static async Task TestFacadeAndLinksNotificationsAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_facade_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var accountService = new AccountService(tempRoot);
            var govService = new GroupGovernanceService(accountService);
            var chatService = new ChatEventService(accountService);
            var trustedPeerService = new TrustedpeerService(accountService);
            var facade = new WhispernetClientFacade(accountService, govService, chatService, trustedPeerService);

            var received = new List<WhispernetNotification>();
            facade.NotificationRaised += received.Add;

            AccountProfile alice = await facade.CreateAccountAsync("Alice", "pw");
            using AccountSession session = await facade.UnlockAccountAsync(alice.AuthorId, "pw");
            using var transport = new SameDaemonLoopbackTestTransport(new NodeId("facade-node"));
            var mesh = new GroupMeshService(transport);
            facade.AttachRuntime(session, transport, mesh, dmService: null);

            GroupGovernanceState group = await facade.CreateGroupAsync("Test Group", "secret");
            string invite = facade.CreateInviteLink(group, preApprove: true);
            Assert(invite.StartsWith("whispernet://invite/", StringComparison.Ordinal), "Expected invite link.");

            string trustedPeerLink = facade.CreateTrustedPeerLink();
            Assert(trustedPeerLink.StartsWith("whispernet://trustedpeer/", StringComparison.Ordinal), "Expected trusted peer link.");

            // Verify 4096-char group message limit
            byte[] roomBytes = Convert.FromHexString(group.GroupId.Value);
            bool threwOversized = false;
            try
            {
                chatService.CreateSignedEvent(session, roomBytes, Array.Empty<byte[]>(), 1, 1000, new string('a', 4097));
            }
            catch (ArgumentException)
            {
                threwOversized = true;
            }
            Assert(threwOversized, "Expected >4096-char group message to be rejected.");
            ChatEvent okMaxEvt = chatService.CreateSignedEvent(session, roomBytes, Array.Empty<byte[]>(), 1, 1000, new string('a', 4096));
            Assert(okMaxEvt.Payload.Length == 4096, "Expected 4096-char group message to succeed.");

            facade.NotifyNewMessage("Bob", "Hey!");
            facade.NotifyTrustedPeerRequest(new AuthorId("bob"), "Bob");
            facade.NotifyGroupJoinRequest(group.GroupId, group.CurrentManifest.Title, new AuthorId("charlie"), "Charlie");

            Assert(received.Count == 3, $"Expected 3 notifications, got {received.Count}.");
            Assert(received[0].Kind == NotificationKind.NewMessage, "Expected NewMessage.");
            Assert(received[1].Kind == NotificationKind.TrustedPeerRequest, "Expected TrustedPeerRequest.");
            Assert(received[2].Kind == NotificationKind.GroupJoinRequest, "Expected GroupJoinRequest.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static void TestHashcashMemoryHardAndExponentialDifficulty()
    {
        var state = new HashcashRateLimiterState();
        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        string peerKey = "peer-spammer";
        string ctx = "deadbeef";

        // 1. Free quota (8 HumanMessage packets) allowed with no stamp
        for (int i = 0; i < 8; i++)
        {
            PeerRateLimitDecision d = HashcashRateLimiterEngine.Evaluate(state, peerKey, TrafficClass.HumanMessage, null, ctx, t0);
            Assert(d.Allowed && d.RequiredDifficultyBits == 0, $"Packet {i + 1} within quota should be free.");
        }

        // 2. Excess packets without stamp trigger exponentially increasing difficulty
        PeerRateLimitDecision d1 = HashcashRateLimiterEngine.Evaluate(state, peerKey, TrafficClass.HumanMessage, null, ctx, t0);
        PeerRateLimitDecision d2 = HashcashRateLimiterEngine.Evaluate(state, peerKey, TrafficClass.HumanMessage, null, ctx, t0);
        Assert(!d1.Allowed && d1.RequiredDifficultyBits == 4, $"Expected 4 bits on 1st excess, got {d1.RequiredDifficultyBits}.");
        Assert(!d2.Allowed && d2.RequiredDifficultyBits > d1.RequiredDifficultyBits,
            $"Expected escalating difficulty, got {d2.RequiredDifficultyBits} <= {d1.RequiredDifficultyBits}.");

        // 3. Solving a valid memory-hard stamp allows the packet
        PeerRateLimitDecision d3 = HashcashRateLimiterEngine.Evaluate(state, peerKey, TrafficClass.HumanMessage, null, ctx, t0);
        HashcashStamp solved = HashcashRateLimiterEngine.Solve(ctx, d3.RequiredDifficultyBits, t0.ToUnixTimeMilliseconds());
        // Tampered context must fail
        Assert(!HashcashRateLimiterEngine.VerifyStamp(solved, "badctx", d3.RequiredDifficultyBits, t0, TimeSpan.FromMinutes(5)),
            "Tampered context binding must fail verification.");
        // Valid stamp passes (even with slightly higher excess from next Evaluate)
        int nextExpectedBits = d3.RequiredDifficultyBits + 4; // +1 count + 1 penalty from d3
        HashcashStamp solvedNext = HashcashRateLimiterEngine.Solve(ctx, nextExpectedBits, t0.ToUnixTimeMilliseconds());
        PeerRateLimitDecision d4 = HashcashRateLimiterEngine.Evaluate(state, peerKey, TrafficClass.HumanMessage, solvedNext, ctx, t0);
        Assert(d4.Allowed, $"Valid memory-hard stamp should allow packet: {d4.Reason}");

        // 4. Invalid signature immediately increases required difficulty
        var sigState = new HashcashRateLimiterState();
        HashcashRateLimiterEngine.RecordInvalidSignature(sigState, "bad-sig-peer", t0);
        PeerRateLimitDecision dSig = HashcashRateLimiterEngine.Evaluate(sigState, "bad-sig-peer", TrafficClass.UnsolicitedRequest, null, ctx, t0);
        Assert(!dSig.Allowed && dSig.RequiredDifficultyBits >= 6, "Invalid signature penalty should immediately require PoW.");
    }

    private static async Task TestFacadeComposerBlockWhileSolvingHashcashAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_pow_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var accountService = new AccountService(tempRoot);
            var govService = new GroupGovernanceService(accountService);
            var chatService = new ChatEventService(accountService);
            var trustedPeerService = new TrustedpeerService(accountService);
            var facade = new WhispernetClientFacade(accountService, govService, chatService, trustedPeerService);

            var events = new List<(bool Blocked, int? Bits)>();
            facade.ComposerBlockChanged += (blocked, bits) => events.Add((blocked, bits));

            HashcashStamp stamp = await facade.SolveHashcashChallengeAsync("ctx-abc", 6);
            Assert(stamp.DifficultyBits == 6, "Expected solved 6-bit stamp.");
            Assert(!facade.IsComposerBlocked && facade.ActiveHashcashDifficultyBits is null, "Composer must be unblocked after solve.");
            Assert(events.Count == 2 && events[0] == (true, 6) && events[1] == (false, null),
                $"Expected block(true,6) then block(false,null), got {events.Count} events.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static void TestBoundedDagResyncNewestFirst()
    {
        Assert(CausalDagEngine.DefaultMaxSyncMessages == 5000, "DefaultMaxSyncMessages must be 5000.");
        Assert(CausalDagEngine.DefaultMaxSyncAge == TimeSpan.FromDays(30), "DefaultMaxSyncAge must be 30 days.");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] spki = key.ExportSubjectPublicKeyInfo();
        byte[] roomId = new byte[32];
        roomId[0] = 0x42;

        var dag = new ChatRoomDagState(roomId);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ulong cutoffMs = (ulong)(now - TimeSpan.FromDays(30)).ToUnixTimeMilliseconds();

        static bool VerifySig(ReadOnlySpan<byte> pk, ReadOnlySpan<byte> data, ReadOnlySpan<byte> sig)
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(pk, out _);
            return ecdsa.VerifyData(data, sig, HashAlgorithmName.SHA256);
        }

        // 3 old events (>30 days ago) + 7 recent events (within 30 days)
        for (int i = 0; i < 10; i++)
        {
            (IReadOnlyList<byte[]> parents, ulong clock) = CausalDagEngine.PrepareNextEventCausalContext(dag);
            ulong tsMs = i < 3
                ? (ulong)(now - TimeSpan.FromDays(40 - i)).ToUnixTimeMilliseconds()
                : (ulong)(now - TimeSpan.FromMinutes(10 - i)).ToUnixTimeMilliseconds();
            byte[] payload = System.Text.Encoding.UTF8.GetBytes($"msg-{i}");
            byte[] evtId = ChatEvent.ComputeEventId(parents, payload);
            byte[] signable = ChatEvent.BuildSignableBytes(evtId, roomId, spki, parents, clock, tsMs, payload);
            byte[] sig = key.SignData(signable, HashAlgorithmName.SHA256);
            var evt = new ChatEvent(evtId, roomId, spki, parents, clock, tsMs, payload, sig);
            Assert(CausalDagEngine.TryIngestEvent(dag, evt, VerifySig, out string? err), $"Insert failed: {err}");
        }

        // Cap to maxMessages=5 and 30 days -> must return msg-5..msg-9 in causal order
        IReadOnlyList<ChatEvent> slice = CausalDagEngine.ComputeMissingTopologicalSlice(
            dag, Array.Empty<string>(), maxMessages: 5, minTimestampMs: cutoffMs);
        Assert(slice.Count == 5, $"Expected 5 events in bounded slice, got {slice.Count}.");
        Assert(slice[0].LogicalClock == 6 && slice[4].LogicalClock == 10, "Slice must keep the 5 newest events in causal order.");

        // Chunk newest-first (batchSize=2) -> batch 0 has [msg-8, msg-9], batch 1 has [msg-6, msg-7], batch 2 has [msg-5]
        IReadOnlyList<IReadOnlyList<ChatEvent>> batches = CausalDagEngine.ChunkTopologicalSlice(slice, batchSize: 2, newestFirst: true);
        Assert(batches.Count == 3, $"Expected 3 batches, got {batches.Count}.");
        Assert(batches[0].Count == 2 && batches[0][0].LogicalClock == 9 && batches[0][1].LogicalClock == 10, "Batch 0 must contain newest events.");
        Assert(batches[2].Count == 1 && batches[2][0].LogicalClock == 6, "Last batch must contain oldest retained event.");

        // Ingest newest-first on an empty DAG (msg-8's parent msg-7 is not present until batch 1)
        var targetDag = new ChatRoomDagState(roomId);
        foreach (IReadOnlyList<ChatEvent> batch in batches)
        {
            Assert(CausalDagEngine.TryIngestBatch(targetDag, batch, VerifySig, out string? err),
                $"Newest-first batch ingest failed: {err}");
        }
        Assert(targetDag.SortedHistory.Count == 5, "Target DAG must contain all 5 events.");
        Assert(targetDag.SortedHistory[0].LogicalClock == 6 && targetDag.SortedHistory[4].LogicalClock == 10,
            "Target DAG must sort backfilled events in causal order.");
        Assert(targetDag.HeadIds.Count == 1 && targetDag.HeadIds.Contains(slice[4].EventIdHex),
            "Target DAG HeadIds must converge to the newest head.");
    }

    public static async Task TestTwoDaemonsTrustedPeerAndGroupSyncAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_two_daemons_{Guid.NewGuid():N}");
        string dir1 = Path.Combine(tempRoot, "d1");
        string dir2 = Path.Combine(tempRoot, "d2");
        Directory.CreateDirectory(dir1);
        Directory.CreateDirectory(dir2);

        try
        {
            await using var host1 = new Whispernet.Daemon.Core.WhispernetDaemonHost(dir1);
            await using var host2 = new Whispernet.Daemon.Core.WhispernetDaemonHost(dir2);
            await host1.StartAsync();
            await host2.StartAsync();

            var tcsReceivedOn1 = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            host1.IncomingPacketAvailable += dto => tcsReceivedOn1.TrySetResult(dto.SerializedPacket);

            byte[] payload = System.Text.Encoding.UTF8.GetBytes("hello-from-daemon-2");
            bool sent = await host2.SendWirePacketAsync(new Whispernet.Daemon.Contracts.SendWirePacketRequest(
                host1.SelfId,
                payload,
                host1.SelfTicket,
                AllowDhtLookup: true));
            Assert(sent, "host2 failed to send wire packet to host1.");

            Task completed = await Task.WhenAny(tcsReceivedOn1.Task, Task.Delay(15000));
            Assert(completed == tcsReceivedOn1.Task, "host1 did not receive packet from host2 within 15s.");
            Assert(System.Text.Encoding.UTF8.GetString(await tcsReceivedOn1.Task) == "hello-from-daemon-2", "Payload mismatch.");

            // Also test JoinApprovalRequest over GroupMeshService between host1 and host2
            var accountService = new AccountService(tempRoot);
            AccountProfile profBob = await accountService.CreateAccountAsync("Bob", null);
            AccountProfile profAlice = await accountService.CreateAccountAsync("Alice", null);
            using AccountSession sessBob = await accountService.UnlockAccountAsync(profBob.AuthorId, null);
            using AccountSession sessAlice = await accountService.UnlockAccountAsync(profAlice.AuthorId, null);
            var govService = new GroupGovernanceService(accountService);

            GroupGovernanceState bobGroup = await govService.CreateGroupAsync(sessBob, "DaemonGroup", creatorNodeId: host1.SelfId);
            string invite = govService.CreateInvitationLink(sessBob, bobGroup, host1.SelfId, preApprove: true);
            GroupInvitationData parsed = GroupGovernanceService.ParseInvitationLink(invite);

            var tcsJoinOn1 = new TaskCompletionSource<JoinApprovalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var mesh1 = new GroupMeshService(new DirectDaemonHostTransportAdapter(host1));
            mesh1.JoinRequestReceived += req => tcsJoinOn1.TrySetResult(req);
            host1.IncomingPacketAvailable += dto => mesh1.HandleIncomingPayload(dto.SerializedPacket);

            JoinApprovalRequest joinReq = govService.CreateJoinApprovalRequest(sessAlice, parsed.GroupId, host2.SelfId, null, parsed.PreApprovalTicket);
            var packetBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(GroupWirePacketKind.JoinRequest, JoinRequest: joinReq));
            bool joinSent = await host2.SendWirePacketAsync(new Whispernet.Daemon.Contracts.SendWirePacketRequest(
                parsed.BootstrapNodeId,
                packetBytes,
                null,
                AllowDhtLookup: true));
            Assert(joinSent, "host2 failed to send JoinRequest to host1.");

            Task joinCompleted = await Task.WhenAny(tcsJoinOn1.Task, Task.Delay(15000));
            Assert(joinCompleted == tcsJoinOn1.Task, "host1 did not receive JoinRequest from host2.");

            // Also verify D-Bus IPC (LinuxDBusServer + DaemonMeshTransport) when a D-Bus session bus is present
            string? dbusAddr = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
            if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(dbusAddr))
            {
                await using var dbusServer = new Whispernet.Daemon.Core.LinuxDBusServer(host2, dbusAddr);
                await dbusServer.StartAsync();
                using var dbusClient = new Whispernet.Daemon.Client.DaemonMeshTransport(dbusAddr);
                await dbusClient.ConnectAsync();
                Assert(dbusClient.SelfId == host2.SelfId, "D-Bus client SelfId mismatch.");

                var tcsDbusJoin = new TaskCompletionSource<JoinApprovalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
                var mesh1b = new GroupMeshService(new DirectDaemonHostTransportAdapter(host1));
                mesh1b.JoinRequestReceived += req => tcsDbusJoin.TrySetResult(req);
                host1.IncomingPacketAvailable += dto => mesh1b.HandleIncomingPayload(dto.SerializedPacket);

                bool connOk = await dbusClient.ConnectSmartAsync(parsed.BootstrapNodeId, allowDhtLookup: true);
                Console.WriteLine($"[3.7] ConnectSmartAsync={connOk}");
                await dbusClient.SendUniAsync(parsed.BootstrapNodeId, packetBytes, allowDhtLookup: true);
                Task dbusJoinDone = await Task.WhenAny(tcsDbusJoin.Task, Task.Delay(15000));
                Assert(dbusJoinDone == tcsDbusJoin.Task, "host1 did not receive JoinRequest sent via DaemonMeshTransport over D-Bus.");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static Task TestHybernatingModeActiveViewCapAsync()
    {
        var config = new ConnectionBudgetConfig { MaxHybernatingPeersInActiveView = 2 };
        using var transport = new LoopbackMockTransport(new NodeId("self-node-1"));
        var mesh = new GroupMeshService(transport, budgetConfig: config);

        var gid = new GroupId(new string('a', 64));
        var openPeers = new[] { new NodeId("open-1"), new NodeId("open-2"), new NodeId("open-3") };
        var hibPeers = new[] { new NodeId("hib-1"), new NodeId("hib-2"), new NodeId("hib-3"), new NodeId("hib-4") };

        foreach (NodeId hib in hibPeers)
        {
            mesh.SetPeerAvailability(gid, hib, PeerAvailabilityState.HybernatingMode);
        }

        mesh.RegisterConversation(gid.Value, openPeers.Concat(hibPeers));

        Assert(mesh.TryGetConversationState(gid.Value, out NodeState? state) && state is not null,
            "Conversation state should exist.");
        int hibCountInActive = state!.HyParView.ActiveView.Count(p => hibPeers.Contains(p));
        int openCountInActive = state.HyParView.ActiveView.Count(p => openPeers.Contains(p));
        Assert(hibCountInActive == 2, $"Expected exactly 2 HybernatingMode peers in ActiveView, got {hibCountInActive}.");
        Assert(openCountInActive == 3, $"Expected all 3 Open peers in ActiveView, got {openCountInActive}.");

        IReadOnlyList<NodeId> syncOrder = mesh.GetPreferredSyncPeers(gid, maxPeers: 5);
        Assert(syncOrder.Count == 5, $"Expected 5 preferred sync peers, got {syncOrder.Count}.");
        Assert(syncOrder.Take(3).All(p => openPeers.Contains(p)), "Open peers must be prioritized before HybernatingMode peers.");
        Assert(syncOrder.Skip(3).All(p => hibPeers.Contains(p)), "Remaining sync slots should use up to 2 HybernatingMode peers.");
        return Task.CompletedTask;
    }

    private static async Task TestDaemonHybernatingGroupRelayAndSqliteBufferAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_test_hib_{Guid.NewGuid():N}");
        try
        {
            var budget = new ConnectionBudgetConfig
            {
                MaxHybernatingRelayPeersPerGroup = 3,
                HybernatingGroupRelayRateLimitPer10s = 2,
                MaxBufferedGroupPacketsPerGroup = 5
            };

            var gid = new GroupId(new string('b', 64));
            var peers = Enumerable.Range(1, 5).Select(i => new NodeId($"peer-{i}")).ToList();

            await using (var host = new WhispernetDaemonHost(tempRoot, budgetConfig: budget))
            {
                await host.StartAsync();
                Assert(host.CurrentAvailability == PeerAvailabilityState.HybernatingMode,
                    "Daemon with 0 IPC clients should be in HybernatingMode.");

                IReadOnlyList<byte[]> initial = await host.SubscribeGroupAsync(new SubscribeGroupRequest(gid, peers));
                Assert(initial.Count == 0, "Initial SubscribeGroupAsync should have 0 buffered packets.");

                for (int i = 1; i <= 4; i++)
                {
                    var chat = new DirectChatMessage(gid.Value, new NodeId("peer-1"), "Alice", $"msg-{i}", DateTimeOffset.UtcNow);
                    byte[] bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(GroupWirePacketKind.Chat, Chat: chat));
                    await host.ProcessIncomingRawPayloadAsync(bytes);
                    // Duplicate injection should not duplicate SQLite buffer entries
                    await host.ProcessIncomingRawPayloadAsync(bytes);
                }
            }

            // Simulate daemon restart & UI reconnect: SQLite buffer must survive and replay all 4 unique messages
            await using (var restartedHost = new WhispernetDaemonHost(tempRoot, budgetConfig: budget))
            {
                await restartedHost.StartAsync();
                restartedHost.NotifyIpcClientConnected();
                Assert(restartedHost.CurrentAvailability == PeerAvailabilityState.Open,
                    "Daemon with connected IPC client should switch to Open.");

                IReadOnlyList<byte[]> replayed = await restartedHost.SubscribeGroupAsync(new SubscribeGroupRequest(gid, peers));
                Assert(replayed.Count == 4, $"Expected 4 unique SQLite-buffered packets on reconnect, got {replayed.Count}.");

                IReadOnlyList<byte[]> afterDrain = await restartedHost.SubscribeGroupAsync(new SubscribeGroupRequest(gid, peers));
                Assert(afterDrain.Count == 0, "Buffer should be empty after draining.");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestDaemonGroupPeerReferralOptionAAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_test_ref_{Guid.NewGuid():N}");
        try
        {
            var budget = new ConnectionBudgetConfig { MaxReferredPeersPerResponse = 4 };
            var gid = new GroupId(new string('c', 64));
            var onlineOpen1 = new NodeId("online-open-1");
            var onlineHib1 = new NodeId("online-hib-1");
            var offlineOpen1 = new NodeId("offline-open-1");
            var offlineOpen2 = new NodeId("offline-open-2");
            var requester = new NodeId("requester-1");

            await using (var host = new WhispernetDaemonHost(tempRoot, budgetConfig: budget))
            {
                await host.StartAsync();
                await host.SubscribeGroupAsync(new SubscribeGroupRequest(
                    gid,
                    new[] { onlineOpen1, onlineHib1, offlineOpen1, offlineOpen2 }));
            }

            // Restart daemon: SQLite daemon_group_peers must retain the group's peers
            await using (var restarted = new WhispernetDaemonHost(tempRoot, budgetConfig: budget))
            {
                await restarted.StartAsync();

                // Mark onlineOpen1 and onlineHib1 as recently seen via incoming packets
                byte[] chatBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                    GroupWirePacketKind.Chat,
                    Chat: new DirectChatMessage(gid.Value, onlineOpen1, "Bob", "hi", DateTimeOffset.UtcNow)));
                await restarted.ProcessIncomingRawPayloadAsync(chatBytes);

                byte[] noticeHibBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                    GroupWirePacketKind.PeerAvailabilityNotice,
                    PeerAvailability: new PeerAvailabilityNoticePacket(gid, onlineHib1, PeerAvailabilityState.HybernatingMode, DateTimeOffset.UtcNow)));
                await restarted.ProcessIncomingRawPayloadAsync(noticeHibBytes);

                // Make onlineOpen1 & onlineHib1 recently seen in _onlinePeers via RosterSync / DagSyncBatch
                byte[] batchOpen = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                    GroupWirePacketKind.DagSyncBatch,
                    DagSyncBatch: new ChatDagSyncBatch(gid, 0, 1, Array.Empty<ChatEvent>(), SenderNodeId: onlineOpen1)));
                await restarted.ProcessIncomingRawPayloadAsync(batchOpen);

                byte[] batchHib = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                    GroupWirePacketKind.DagSyncBatch,
                    DagSyncBatch: new ChatDagSyncBatch(gid, 0, 1, Array.Empty<ChatEvent>(), SenderNodeId: onlineHib1)));
                await restarted.ProcessIncomingRawPayloadAsync(batchHib);

                // Stranger (not in subscribed group) must be ignored and never added to group peers or SQLite buffer
                var stranger = new NodeId("stranger-1");
                byte[] strangerDiscovery = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                    GroupWirePacketKind.GroupPeerDiscoveryRequest,
                    PeerDiscoveryRequest: new GroupPeerDiscoveryRequestPacket(gid, stranger, DateTimeOffset.UtcNow)));
                await restarted.ProcessIncomingRawPayloadAsync(strangerDiscovery);

                byte[] strangerChat = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                    GroupWirePacketKind.Chat,
                    Chat: new DirectChatMessage(gid.Value, stranger, "Stranger", "spam", DateTimeOffset.UtcNow)));
                await restarted.ProcessIncomingRawPayloadAsync(strangerChat);

                IReadOnlyList<ReferredGroupPeer> referrals = restarted.BuildGroupPeerReferrals(gid, requester);
                Assert(referrals.All(r => r.NodeId != stranger), "Stranger must never be added or referred.");
                Assert(referrals.Count == 4, $"Expected 4 referred peers (online + offline fallback), got {referrals.Count}.");
                Assert(referrals[0].NodeId == onlineOpen1 && referrals[0].Availability == PeerAvailabilityState.Open,
                    "1st referral must be recently-online Open peer.");
                Assert(referrals[1].NodeId == onlineHib1 && referrals[1].Availability == PeerAvailabilityState.HybernatingMode,
                    "2nd referral must be recently-online HybernatingMode peer.");

                // Feed the referral notice into requester's GroupMeshService
                using var reqTransport = new LoopbackMockTransport(requester);
                var reqMesh = new GroupMeshService(reqTransport, budgetConfig: budget);
                reqMesh.RegisterConversation(gid.Value, new[] { restarted.SelfId });

                GroupId? referredGroup = null;
                reqMesh.GroupPeersReferred += (g, _) => referredGroup = g;

                byte[] referralNoticeBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                    GroupWirePacketKind.PeerAvailabilityNotice,
                    PeerAvailability: new PeerAvailabilityNoticePacket(
                        gid,
                        restarted.SelfId,
                        PeerAvailabilityState.HybernatingMode,
                        DateTimeOffset.UtcNow,
                        SuggestedPeers: referrals)));
                reqMesh.HandleIncomingPayload(referralNoticeBytes);

                Assert(referredGroup == gid, "GroupPeersReferred should fire for the group.");
                Assert(reqMesh.TryGetConversationState(gid.Value, out NodeState? reqState) && reqState is not null,
                    "Requester conversation state should exist.");
                Assert(reqState!.HyParView.ActiveView.Contains(onlineOpen1),
                    "Requester ActiveView should include newly referred Open peer.");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task TestPartitionedGroupDigestSyncAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_test_digest_{Guid.NewGuid():N}");
        try
        {
            var accA = new AccountService(Path.Combine(tempRoot, "alice"));
            AccountProfile profA = await accA.CreateAccountAsync("Alice");
            AccountSession sessA = await accA.UnlockAccountAsync(profA.AuthorId);

            var accB = new AccountService(Path.Combine(tempRoot, "bob"));
            AccountProfile profB = await accB.CreateAccountAsync("Bob");
            AccountSession sessB = await accB.UnlockAccountAsync(profB.AuthorId);

            var govSvcA = new GroupGovernanceService(accA);
            GroupGovernanceState govA = await govSvcA.CreateGroupAsync(sessA, "DigestGroup");
            govSvcA.SetMemberStatus(sessA, govA, profB.AuthorId, profB.PublicKeySpkiBase64, MemberStatus.Admitted, "ok", new NodeId("bob-node"));

            var sentToBob = new List<byte[]>();
            using var transportA = new CaptureSendTransport(new NodeId("alice-node"), sentToBob);
            var meshA = new GroupMeshService(transportA);
            meshA.RegisterGroup(govA);

            using var transportB = new LoopbackMockTransport(new NodeId("bob-node"));
            var meshB = new GroupMeshService(transportB);

            // Bob starts with full sync from Alice
            GroupRosterSyncPayload fullSync = meshA.BuildSyncPayload(govA.GroupId);
            Assert(!fullSync.ManifestOmitted, "Full sync should include manifest.");
            Assert(meshB.ApplySyncPayload(fullSync, accB.VerifySignature, out _), "Bob should apply full sync.");
            GroupGovernanceState govB = meshB.TryGetGroupGovernanceState(govA.GroupId, out GroupGovernanceState? gb) ? gb! : throw new InvalidOperationException();

            // 1. Both peers have identical digest -> 0 packets sent
            sentToBob.Clear();
            byte[] sameDigestPkt = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                GroupWirePacketKind.GroupDigestSync,
                GroupDigest: new GroupDigestSyncPacket(govB.GetDigest(), new NodeId("bob-node"))));
            meshA.HandleIncomingPayload(sameDigestPkt);
            await Task.Delay(50);
            Assert(sentToBob.Count == 0, $"Expected 0 RosterSync packets when digests match, got {sentToBob.Count}.");

            // 2. Alice admits Charlie -> only MembersStateHash changes -> Alice sends partial RosterSync with ManifestOmitted=true
            var accC = new AccountService(Path.Combine(tempRoot, "charlie"));
            AccountProfile profC = await accC.CreateAccountAsync("Charlie");
            govSvcA.SetMemberStatus(sessA, govA, profC.AuthorId, profC.PublicKeySpkiBase64, MemberStatus.Admitted, "welcome");

            sentToBob.Clear();
            meshA.HandleIncomingPayload(sameDigestPkt);
            await Task.Delay(50);
            Assert(sentToBob.Count == 1, $"Expected 1 partial RosterSync packet, got {sentToBob.Count}.");

            GroupWirePacket? wire = System.Text.Json.JsonSerializer.Deserialize<GroupWirePacket>(sentToBob[0]);
            Assert(wire?.Kind == GroupWirePacketKind.RosterSync && wire.SyncPayload is not null, "Expected RosterSync reply.");
            Assert(wire!.SyncPayload!.ManifestOmitted, "Manifest should be omitted when ManifestVersion already matches.");
            Assert(meshB.ApplySyncPayload(wire.SyncPayload, accB.VerifySignature, out string? applyErr),
                $"Bob failed to apply partial RosterSync: {applyErr}");
            Assert(govB.ComputeModerationStateHash() == govA.ComputeModerationStateHash(),
                "Bob and Alice must converge to the exact same ModerationStateHash after partial sync.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    private sealed class CaptureSendTransport : IMeshTransport
    {
        private readonly List<byte[]> _sent;
        public CaptureSendTransport(NodeId selfId, List<byte[]> sent) { SelfId = selfId; _sent = sent; }
        public NodeId SelfId { get; }
        public string SelfTicket => string.Empty;
        public bool HasActiveConnection(NodeId target) => false;
        public Task<bool> ConnectSmartAsync(NodeId target, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default) => Task.FromResult(true);
        public Task SendUniAsync(NodeId target, byte[] payload, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default)
        {
            _sent.Add(payload);
            return Task.CompletedTask;
        }
        public void CloseConnection(NodeId target) { }
        public void StartAcceptLoop(Action<byte[]> onPayloadReceived, CancellationToken ct = default) { }
        public void Dispose() { }
    }

    private sealed class LoopbackMockTransport : IMeshTransport
    {
        public LoopbackMockTransport(NodeId selfId) => SelfId = selfId;
        public NodeId SelfId { get; }
        public string SelfTicket => string.Empty;
        public bool HasActiveConnection(NodeId target) => false;
        public Task<bool> ConnectSmartAsync(NodeId target, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default) => Task.FromResult(true);
        public Task SendUniAsync(NodeId target, byte[] payload, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default) => Task.CompletedTask;
        public void CloseConnection(NodeId target) { }
        public void StartAcceptLoop(Action<byte[]> onPayloadReceived, CancellationToken ct = default) { }
        public void Dispose() { }
    }

    private sealed class DirectDaemonHostTransportAdapter : IMeshTransport
    {
        private readonly Whispernet.Daemon.Core.WhispernetDaemonHost _host;
        public DirectDaemonHostTransportAdapter(Whispernet.Daemon.Core.WhispernetDaemonHost host) => _host = host;
        public NodeId SelfId => _host.SelfId;
        public string SelfTicket => _host.SelfTicket;
        public bool HasActiveConnection(NodeId target) => false;
        public Task<bool> ConnectSmartAsync(NodeId target, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default) => _host.ConnectPeerAsync(target, cachedTicket, allowDhtLookup, ct);
        public Task SendUniAsync(NodeId target, byte[] payload, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default) => _host.SendWirePacketAsync(new Whispernet.Daemon.Contracts.SendWirePacketRequest(target, payload, cachedTicket, allowDhtLookup), ct);
        public void CloseConnection(NodeId target) { }
        public void StartAcceptLoop(Action<byte[]> onPayloadReceived, CancellationToken ct = default) => _host.IncomingPacketAvailable += dto => onPayloadReceived(dto.SerializedPacket);
        public void Dispose() { }
    }
}
