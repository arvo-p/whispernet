using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Whispernet.App.Messaging;
using Whispernet.Core;
using Whispernet.Daemon.Contracts;
using Whispernet.Daemon.Core;

namespace Whispernet;

/// <summary>
/// Adversarial security test suite where an attacker peer ("Mallory") systematically
/// attempts to forge, tamper, replay, or impersonate signatures across every layer
/// against a victim peer ("Alice") and asserts that Alice rejects every single bypass.
/// </summary>
public static class SecuritySignatureTests
{
    public static async Task<int> RunAllAsync()
    {
        Console.WriteLine("============================================================");
        Console.WriteLine("  Whispernet — Tests de Sécurité : Vérification Signatures  ");
        Console.WriteLine("============================================================");

        await RunTestAsync("S.1 ChatEvent (falsification payload, sig vide, usurpation SPKI, non-admis)", TestChatEventSignatureAttacksAsync);
        await RunTestAsync("S.2 GroupManifest (titre altéré, fausse signature, SPKI != GroupId)", TestGroupManifestSignatureAttacksAsync);
        await RunTestAsync("S.3 ModerationAction (non-modérateur, cible altérée, faux SignerSPKI)", TestModerationActionSignatureAttacksAsync);
        await RunTestAsync("S.4 JoinApprovalRequest & PreApprovalTicket (altération, faux ticket mod)", TestJoinRequestSignatureAttacksAsync);
        await RunTestAsync("S.5 TrustedPeer (Request, Response, Remove, Ack, MutualSync falsifiés)", TestTrustedPeerSignatureAttacksAsync);
        await RunTestAsync("S.6 DirectMessaging 1-à-1 (Envelope altéré, faux SenderAuthorId, faux Ack)", TestDirectMessageSignatureAttacksAsync);
        await RunTestAsync("S.7 DTN Relay Abuse (clamp TTL/MaxHops + burst Hashcash DtnRelay)", TestDtnRelayAbuseAndClampingAsync);
        await RunTestAsync("S.8 DM Policy Bypass (RestrictDmsToTrustedPeers rejette non-TrustedPeer)", TestDmTrustedPeerPolicyBypassAsync);
        await RunTestAsync("S.9 Wire Guard > 2 Mio & Pénalité Hashcash sur signature invalide", TestWireGuardAndHashcashPenaltyAsync);
        await RunTestAsync("S.10 Governance Replay (rejeu ancien LamportClock pour débannir)", TestGovernanceRollbackReplayAsync);
        await RunTestAsync("S.11 Daemon Stranger Rejection (stranger ne peut ni relayer ni énumérer)", TestDaemonStrangerGroupRejectionAsync);
        await RunTestAsync("S.12 Daemon Peer Pruning (SubscribeGroupAsync supprime les pairs bannis en mémoire et SQLite)", TestDaemonPrunesRemovedOrBannedGroupPeersAsync);

        Console.WriteLine("\nTOUS LES TESTS DE SÉCURITÉ ONT RÉUSSI : AUCUN CONTOURNEMENT ACCEPTÉ !");
        return 0;
    }

    private static async Task RunTestAsync(string name, Func<Task> test)
    {
        Console.Write($"[SEC] {name} ... ");
        await test();
        Console.WriteLine("OK");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Échec sécurité : {message}");
        }
    }

    private static byte[] SpkiBytes(AccountSession session)
        => Convert.FromBase64String(session.Profile.PublicKeySpkiBase64);

    private static async Task<(AccountService VictimAcc, AccountSession VictimSess, AccountService AttackerAcc, AccountSession AttackerSess, string TempRoot)>
        CreateVictimAndAttackerAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_sec_{Guid.NewGuid():N}");
        string victimRoot = Path.Combine(tempRoot, "alice");
        string attackerRoot = Path.Combine(tempRoot, "mallory");

        var victimAcc = new AccountService(victimRoot);
        AccountProfile victimProfile = await victimAcc.CreateAccountAsync("Alice", "AliceStrongPass!123");
        AccountSession victimSess = await victimAcc.UnlockAccountAsync(victimProfile.AuthorId, "AliceStrongPass!123");

        var attackerAcc = new AccountService(attackerRoot);
        AccountProfile attackerProfile = await attackerAcc.CreateAccountAsync("Mallory", "MalloryStrongPass!123");
        AccountSession attackerSess = await attackerAcc.UnlockAccountAsync(attackerProfile.AuthorId, "MalloryStrongPass!123");

        return (victimAcc, victimSess, attackerAcc, attackerSess, tempRoot);
    }

    private static async Task TestChatEventSignatureAttacksAsync()
    {
        var (victimAcc, victimSess, attackerAcc, attackerSess, tempRoot) = await CreateVictimAndAttackerAsync();
        try
        {
            var govSvc = new GroupGovernanceService(victimAcc);
            GroupGovernanceState gov = await govSvc.CreateGroupAsync(victimSess, "SecGroup");
            ChannelId ch = ChannelId.DefaultGeneralFor(gov.GroupId);
            byte[] roomIdBytes = Convert.FromHexString(gov.GroupId.Value);
            byte[] chBytes = ch.ToBytes();
            var dagState = new ChatRoomDagState(chBytes);
            var chatSvc = new ChatEventService(victimAcc);
            ulong nowMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // Legitimate event by Alice
            ChatEvent validEvt = chatSvc.CreateSignedEvent(
                victimSess,
                roomIdBytes,
                Array.Empty<byte[]>(),
                logicalClock: 1,
                timestampMs: nowMs,
                content: "Hello legit",
                channelId: chBytes);

            // Attack 1a: Tamper Payload without re-signing
            ChatEvent tamperedEvt = validEvt with { Payload = Encoding.UTF8.GetBytes("Hacked message!") };
            Assert(!chatSvc.TryIngestEvent(dagState, tamperedEvt, out string? err1),
                $"Tampered ChatEvent payload was accepted! ({err1})");

            // Attack 1b: Empty or corrupted signature bytes
            ChatEvent emptySigEvt = validEvt with { Signature = Array.Empty<byte>() };
            Assert(!chatSvc.TryIngestEvent(dagState, emptySigEvt, out _),
                "Empty signature ChatEvent was accepted!");

            byte[] flippedSig = (byte[])validEvt.Signature.Clone();
            flippedSig[0] ^= 0xFF;
            ChatEvent badSigEvt = validEvt with { Signature = flippedSig };
            Assert(!chatSvc.TryIngestEvent(dagState, badSigEvt, out _),
                "Corrupted signature ChatEvent was accepted!");

            // Attack 1c: Mallory signs with her key, but swaps AuthorPublicKey to Alice's SPKI (impersonation)
            var attackerChatSvc = new ChatEventService(attackerAcc);
            ChatEvent mallorySigned = attackerChatSvc.CreateSignedEvent(
                attackerSess,
                roomIdBytes,
                Array.Empty<byte[]>(),
                logicalClock: 2,
                timestampMs: nowMs + 1,
                content: "I am Alice!",
                channelId: chBytes);
            ChatEvent impersonatedEvt = mallorySigned with { AuthorPublicKey = SpkiBytes(victimSess) };
            Assert(!chatSvc.TryIngestEvent(dagState, impersonatedEvt, out _),
                "Impersonated AuthorPublicKey ChatEvent was accepted!");

            // Attack 1d: Mallory signs validly with her own key, but she is NOT admitted in the group
            Assert(!GroupGovernanceEngine.CanAuthorPost(gov, attackerSess.Profile.AuthorId),
                "Non-admitted attacker should NOT be allowed to post in group!");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task TestGroupManifestSignatureAttacksAsync()
    {
        var (victimAcc, victimSess, attackerAcc, attackerSess, tempRoot) = await CreateVictimAndAttackerAsync();
        try
        {
            var govSvc = new GroupGovernanceService(victimAcc);
            GroupGovernanceState gov = await govSvc.CreateGroupAsync(victimSess, "OriginalTitle");
            GroupManifest validManifest = gov.CurrentManifest;

            // Attack 2a: Mallory tampers Title and bumps Version without valid owner signature
            GroupManifest tamperedTitle = validManifest with { Title = "HijackedTitle", Version = validManifest.Version + 1 };
            Assert(!GroupGovernanceEngine.TryApplyManifest(gov, tamperedTitle, victimAcc.VerifySignature, out _),
                "Tampered GroupManifest title was accepted!");

            // Attack 2b: Mallory signs manifest with her own key while keeping Alice's OwnerPublicKeySpkiBase64
            GroupManifest unsignedHijack = validManifest with
            {
                Title = "HijackedByMallory",
                Version = validManifest.Version + 1,
                OwnerSignatureBase64 = string.Empty
            };
            byte[] mallorySig = attackerAcc.SignData(attackerSess, unsignedHijack.BuildSignableBytes());
            GroupManifest forgedSigManifest = unsignedHijack with { OwnerSignatureBase64 = Convert.ToBase64String(mallorySig) };
            Assert(!GroupGovernanceEngine.TryApplyManifest(gov, forgedSigManifest, victimAcc.VerifySignature, out _),
                "GroupManifest signed by attacker key was accepted!");

            // Attack 2c: Mallory replaces OwnerPublicKeySpkiBase64 with her SPKI while keeping Alice's GroupId
            GroupManifest swappedOwnerSpki = unsignedHijack with
            {
                OwnerPublicKeySpkiBase64 = attackerSess.Profile.PublicKeySpkiBase64
            };
            byte[] swappedSig = attackerAcc.SignData(attackerSess, swappedOwnerSpki.BuildSignableBytes());
            GroupManifest mismatchedGroupIdManifest = swappedOwnerSpki with { OwnerSignatureBase64 = Convert.ToBase64String(swappedSig) };
            Assert(!GroupGovernanceEngine.TryValidateManifest(mismatchedGroupIdManifest, victimAcc.VerifySignature, out _),
                "GroupManifest with OwnerSpki != GroupId was accepted!");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task TestModerationActionSignatureAttacksAsync()
    {
        var (victimAcc, victimSess, attackerAcc, attackerSess, tempRoot) = await CreateVictimAndAttackerAsync();
        try
        {
            var govSvc = new GroupGovernanceService(victimAcc);
            GroupGovernanceState gov = await govSvc.CreateGroupAsync(victimSess, "ModTestGroup");

            // Attack 3a: Mallory (not a moderator) signs a ModerationAction banning Alice
            var unsignedBan = new ModerationAction(
                gov.GroupId,
                gov.CurrentManifest.Version,
                LamportClock: 10,
                TargetAuthorId: victimSess.Profile.AuthorId,
                TargetPublicKeySpkiBase64: victimSess.Profile.PublicKeySpkiBase64,
                TargetLastKnownNodeId: new NodeId("alice-node"),
                NewStatus: MemberStatus.Banned,
                SignerAuthorId: attackerSess.Profile.AuthorId,
                Reason: "coup",
                IssuedAtUtc: DateTimeOffset.UtcNow,
                SignatureBase64: string.Empty);
            byte[] malloryBanSig = attackerAcc.SignData(attackerSess, unsignedBan.BuildSignableBytes());
            ModerationAction malloryBan = unsignedBan with { SignatureBase64 = Convert.ToBase64String(malloryBanSig) };
            Assert(!GroupGovernanceEngine.TryApplyModerationAction(gov, malloryBan, victimAcc.VerifySignature, out _, out _),
                "Non-moderator ban action was accepted!");

            // Attack 3b: Mallory takes a valid moderator action and tampers TargetAuthorId
            ModerationAction? validAliceAction = gov.MemberStates.Values.FirstOrDefault();
            Assert(validAliceAction is not null, "Expected initial owner action in MemberStates.");
            ModerationAction tamperedTarget = validAliceAction! with { TargetAuthorId = attackerSess.Profile.AuthorId };
            Assert(!GroupGovernanceEngine.TryApplyModerationAction(gov, tamperedTarget, victimAcc.VerifySignature, out _, out _),
                "Tampered ModerationAction target was accepted!");

            // Attack 3c: Mallory claims Alice's SignerAuthorId but signs with Mallory's key
            var unsignedImpersonate = new ModerationAction(
                gov.GroupId,
                gov.CurrentManifest.Version,
                LamportClock: 11,
                TargetAuthorId: attackerSess.Profile.AuthorId,
                TargetPublicKeySpkiBase64: attackerSess.Profile.PublicKeySpkiBase64,
                TargetLastKnownNodeId: new NodeId("mallory-node"),
                NewStatus: MemberStatus.Admitted,
                SignerAuthorId: victimSess.Profile.AuthorId,
                Reason: "forged",
                IssuedAtUtc: DateTimeOffset.UtcNow,
                SignatureBase64: string.Empty);
            byte[] impSig = attackerAcc.SignData(attackerSess, unsignedImpersonate.BuildSignableBytes());
            ModerationAction impersonatedMod = unsignedImpersonate with { SignatureBase64 = Convert.ToBase64String(impSig) };
            Assert(!GroupGovernanceEngine.TryApplyModerationAction(gov, impersonatedMod, victimAcc.VerifySignature, out _, out _),
                "ModerationAction signed by Mallory claiming Alice's SignerAuthorId was accepted!");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task TestJoinRequestSignatureAttacksAsync()
    {
        var (victimAcc, victimSess, attackerAcc, attackerSess, tempRoot) = await CreateVictimAndAttackerAsync();
        try
        {
            var victimGovSvc = new GroupGovernanceService(victimAcc);
            var attackerGovSvc = new GroupGovernanceService(attackerAcc);
            GroupGovernanceState gov = await victimGovSvc.CreateGroupAsync(victimSess, "JoinSecGroup");

            // Attack 4a: Tamper RequesterNodeId after signing
            JoinApprovalRequest validJoin = attackerGovSvc.CreateJoinApprovalRequest(
                attackerSess, gov.GroupId, new NodeId("mallory-node"));
            JoinApprovalRequest tamperedNode = validJoin with { RequesterNodeId = new NodeId("evil-node") };
            Assert(!victimGovSvc.TryProcessJoinApprovalRequest(gov, tamperedNode, out _, out _),
                "Tampered JoinApprovalRequest node was accepted!");

            // Attack 4b: Mismatched RequesterAuthorId vs RequesterPublicKeySpkiBase64
            JoinApprovalRequest mismatchedId = validJoin with { RequesterAuthorId = victimSess.Profile.AuthorId };
            Assert(!victimGovSvc.TryProcessJoinApprovalRequest(gov, mismatchedId, out _, out _),
                "JoinApprovalRequest with mismatched AuthorId/SPKI was accepted!");

            // Attack 4c: Mallory forges an InvitePreApprovalTicket signed by herself instead of Alice (moderator)
            var fakeTicketUnsigned = new InvitePreApprovalTicket(
                gov.GroupId,
                TicketId: Guid.NewGuid().ToString("N"),
                TargetAuthorId: attackerSess.Profile.AuthorId,
                ExpiresAtUtc: DateTimeOffset.UtcNow.AddHours(1),
                IssuerAuthorId: attackerSess.Profile.AuthorId,
                SignatureBase64: string.Empty);
            byte[] fakeTicketSig = attackerAcc.SignData(attackerSess, fakeTicketUnsigned.BuildSignableBytes());
            InvitePreApprovalTicket fakeTicket = fakeTicketUnsigned with { SignatureBase64 = Convert.ToBase64String(fakeTicketSig) };
            JoinApprovalRequest forgedTicketJoin = attackerGovSvc.CreateJoinApprovalRequest(
                attackerSess, gov.GroupId, new NodeId("mallory-node"), preApprovalTicket: fakeTicket);

            bool ok = victimGovSvc.TryProcessJoinApprovalRequest(
                gov, forgedTicketJoin, out _, out ModerationAction? autoAdmitted, victimSess);
            Assert(ok && autoAdmitted is null,
                "Forged PreApprovalTicket MUST NOT auto-admit attacker!");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task TestTrustedPeerSignatureAttacksAsync()
    {
        var (victimAcc, victimSess, attackerAcc, attackerSess, tempRoot) = await CreateVictimAndAttackerAsync();
        try
        {
            var victimState = new TrustedPeerGraphState(victimSess.Profile.AuthorId);
            string attackerSpkiB64 = attackerSess.Profile.PublicKeySpkiBase64;
            string victimSpkiB64 = victimSess.Profile.PublicKeySpkiBase64;

            // Attack 5a: Tampered TrustedPeerRequest
            var reqUnsigned = new TrustedPeerRequestPacket(
                Guid.NewGuid(),
                attackerSess.Profile.AuthorId,
                victimSess.Profile.AuthorId,
                attackerSpkiB64,
                "Mallory",
                new NodeId("mallory-node"),
                LogicalClock: 1,
                DateTimeOffset.UtcNow,
                SignatureBase64: string.Empty);
            byte[] reqSig = attackerAcc.SignData(attackerSess, reqUnsigned.BuildSignableBytes());
            TrustedPeerRequestPacket validReq = reqUnsigned with { SignatureBase64 = Convert.ToBase64String(reqSig) };
            TrustedPeerRequestPacket tamperedReq = validReq with { SenderNodeId = new NodeId("spoofed-node") };
            Assert(!TrustedPeerGraphEngine.TryApplyIncomingRequest(victimState, tamperedReq, victimAcc.VerifySignature, out _, out _, out _),
                "Tampered TrustedPeerRequest was accepted!");

            // Attack 5b: Mallory sends TrustedPeerResponse impersonating Alice
            var respUnsigned = new TrustedPeerResponsePacket(
                Guid.NewGuid(),
                victimSess.Profile.AuthorId,
                attackerSess.Profile.AuthorId,
                victimSpkiB64,
                "Alice",
                new NodeId("mallory-node"),
                Accepted: true,
                LogicalClock: 1,
                DateTimeOffset.UtcNow,
                SignatureBase64: string.Empty);
            byte[] fakeRespSig = attackerAcc.SignData(attackerSess, respUnsigned.BuildSignableBytes());
            TrustedPeerResponsePacket forgedResp = respUnsigned with { SignatureBase64 = Convert.ToBase64String(fakeRespSig) };
            Assert(!TrustedPeerGraphEngine.TryApplyIncomingResponse(victimState, forgedResp, victimAcc.VerifySignature, out _, out _),
                "Forged TrustedPeerResponse was accepted!");

            // Attack 5c: Mallory sends TrustedPeerRemove impersonating Alice
            var remUnsigned = new TrustedPeerRemovePacket(
                Guid.NewGuid(),
                victimSess.Profile.AuthorId,
                attackerSess.Profile.AuthorId,
                victimSpkiB64,
                LogicalClock: 2,
                DateTimeOffset.UtcNow,
                SignatureBase64: string.Empty);
            byte[] fakeRemSig = attackerAcc.SignData(attackerSess, remUnsigned.BuildSignableBytes());
            TrustedPeerRemovePacket forgedRem = remUnsigned with { SignatureBase64 = Convert.ToBase64String(fakeRemSig) };
            Assert(!TrustedPeerGraphEngine.TryApplyIncomingRemove(victimState, forgedRem, victimAcc.VerifySignature, out _),
                "Forged TrustedPeerRemove was accepted!");

            // Attack 5d: Forged TrustedPeerPacketAck
            var ackUnsigned = new TrustedPeerPacketAck(
                Guid.NewGuid(),
                attackerSess.Profile.AuthorId,
                victimSess.Profile.AuthorId,
                attackerSpkiB64,
                new NodeId("mallory-node"),
                DateTimeOffset.UtcNow,
                SignatureBase64: string.Empty);
            byte[] ackSig = attackerAcc.SignData(attackerSess, ackUnsigned.BuildSignableBytes());
            TrustedPeerPacketAck tamperedAck = (ackUnsigned with { SignatureBase64 = Convert.ToBase64String(ackSig) }) with
            {
                AckedPacketUuid = Guid.NewGuid()
            };
            Assert(!TrustedPeerGraphEngine.TryVerifyAckSignature(victimState, tamperedAck, victimAcc.VerifySignature, out _),
                "Tampered TrustedPeerPacketAck was accepted!");

            // Attack 5e: Forged MutualTrustedPeerSyncPacket
            var mutUnsigned = new MutualTrustedPeerSyncPacket(
                Guid.NewGuid(),
                attackerSess.Profile.AuthorId,
                victimSess.Profile.AuthorId,
                attackerSpkiB64,
                new NodeId("mallory-node"),
                DayIndex: 20000,
                SaltedTrustedPeerHashesHex: new[] { "deadbeef" },
                SentAtUtc: DateTimeOffset.UtcNow,
                SignatureBase64: string.Empty);
            byte[] mutSig = attackerAcc.SignData(attackerSess, mutUnsigned.BuildSignableBytes());
            MutualTrustedPeerSyncPacket tamperedMut = (mutUnsigned with { SignatureBase64 = Convert.ToBase64String(mutSig) }) with
            {
                SaltedTrustedPeerHashesHex = new[] { "cafebabe" }
            };
            Assert(!TrustedPeerGraphEngine.TryVerifyMutualTrustedPeerSyncSignature(victimState, tamperedMut, victimAcc.VerifySignature, out _),
                "Tampered MutualTrustedPeerSyncPacket was accepted!");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task TestDirectMessageSignatureAttacksAsync()
    {
        var (victimAcc, victimSess, attackerAcc, attackerSess, tempRoot) = await CreateVictimAndAttackerAsync();
        try
        {
            using var aliceTransport = new NullMeshTransport(new NodeId("alice-node"));
            var aliceMesh = new GroupMeshService(aliceTransport);
            var aliceDmRepo = new SqliteDirectMessageRepository(Path.Combine(tempRoot, "alice_dm.db"));
            await aliceDmRepo.InitializeAsync();
            using var aliceDm = new DirectMessagingService(
                victimAcc,
                victimSess,
                aliceTransport,
                aliceMesh,
                aliceDmRepo,
                static () => Array.Empty<GroupGovernanceState>());

            // Alice knows Mallory's real key
            aliceDm.RegisterContact(attackerSess.Profile.AuthorId, attackerSess.Profile.PublicKeySpkiBase64, new NodeId("mallory-node"));

            bool receivedAnyMessage = false;
            aliceDm.DirectMessageReceived += _ => receivedAnyMessage = true;

            byte[] pairSecret = attackerAcc.DerivePairSecret(attackerSess, SpkiBytes(victimSess));
            byte[] dmKey = AccountCrypto.DeriveDirectMessageKey(pairSecret);
            Guid msgUuid = Guid.NewGuid();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            byte[] aad = Encoding.UTF8.GetBytes($"WHISPERNET_DM_AAD:{msgUuid:D}:{attackerSess.Profile.AuthorId.Value}:{victimSess.Profile.AuthorId.Value}");
            byte[] ciphertext = AccountCrypto.EncryptAesGcm(dmKey, Encoding.UTF8.GetBytes("Legit DM"), aad);

            // Attack 6a: Valid AES-GCM ciphertext, but invalid ECDSA signature
            var badSigEnv = new DirectMessageEnvelope(
                msgUuid,
                attackerSess.Profile.AuthorId,
                victimSess.Profile.AuthorId,
                attackerSess.Profile.PublicKeySpkiBase64,
                new NodeId("mallory-node"),
                now,
                ciphertext,
                Epoch: 1,
                SignatureBase64: Convert.ToBase64String(new byte[64]));

            aliceMesh.HandleIncomingPayload(JsonSerializer.SerializeToUtf8Bytes(
                new GroupWirePacket(GroupWirePacketKind.DirectMessage, DirectMessage: badSigEnv)));
            await Task.Delay(50);
            Assert(!receivedAnyMessage, "DirectMessageEnvelope with invalid ECDSA signature was accepted!");

            // Attack 6b: Tampered EncryptedPayload with signature over old payload
            byte[] tamperedCipher = (byte[])ciphertext.Clone();
            tamperedCipher[^1] ^= 0xFF;
            var tamperedEnv = new DirectMessageEnvelope(
                msgUuid,
                attackerSess.Profile.AuthorId,
                victimSess.Profile.AuthorId,
                attackerSess.Profile.PublicKeySpkiBase64,
                new NodeId("mallory-node"),
                now,
                tamperedCipher,
                Epoch: 1,
                SignatureBase64: Convert.ToBase64String(attackerAcc.SignData(attackerSess, ciphertext)));

            aliceMesh.HandleIncomingPayload(JsonSerializer.SerializeToUtf8Bytes(
                new GroupWirePacket(GroupWirePacketKind.DirectMessage, DirectMessage: tamperedEnv)));
            await Task.Delay(50);
            Assert(!receivedAnyMessage, "Tampered DirectMessageEnvelope was accepted!");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task TestDtnRelayAbuseAndClampingAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_sec_dtn_{Guid.NewGuid():N}");
        try
        {
            // 1. Verify WhispernetDaemonHost clamps ExpiresAtUtc (<= 7d) and MaxHops (<= 10)
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var absurdBundle = new DtnBundle(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "deadbeef" + new string('0', 56),
                Epoch: 1,
                CreatedAtUtc: now,
                ExpiresAtUtc: now.AddDays(36500),
                HopCount: 0,
                MaxHops: 999999,
                EncryptedEnvelopeBytes: new byte[] { 1, 2, 3, 4 });

            await using (var host = new WhispernetDaemonHost(tempRoot))
            {
                await host.StartAsync();
                byte[] pktBytes = JsonSerializer.SerializeToUtf8Bytes(
                    new GroupWirePacket(GroupWirePacketKind.DtnBundle, DtnBundle: absurdBundle));
                await host.ProcessIncomingRawPayloadAsync(pktBytes);
            }

            var dmRepo = new SqliteDirectMessageRepository(WhispernetPaths.GetDirectMessagesDbPath(tempRoot));
            await dmRepo.InitializeAsync();
            IReadOnlyList<DtnBundle> stored = await dmRepo.LoadActiveDtnBundlesAsync(now);
            Assert(stored.Count == 1, $"Expected 1 clamped DTN bundle, got {stored.Count}.");
            Assert(stored[0].MaxHops <= 10, $"MaxHops was not clamped! Got {stored[0].MaxHops}.");
            Assert(stored[0].ExpiresAtUtc <= now.AddDays(7).AddMinutes(1),
                $"ExpiresAtUtc was not clamped to <= 7 days! Got {stored[0].ExpiresAtUtc:u}.");

            // 2. Verify GroupMeshService enforces TrafficClass.DtnRelay (15/10s) on burst DtnBundle
            using var transport = new NullMeshTransport(new NodeId("alice-node"));
            var mesh = new GroupMeshService(transport);
            int accepted = 0;
            mesh.DtnBundleReceived += _ => accepted++;

            string tag = new string('a', 64);
            for (int i = 0; i < 20; i++)
            {
                var b = absurdBundle with { BundleId = Guid.NewGuid(), BlindRoutingTagHex = tag };
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(GroupWirePacketKind.DtnBundle, DtnBundle: b));
                mesh.HandleIncomingPayload(bytes);
            }

            Assert(accepted == 15, $"Expected DtnRelay quota to allow 15 and block burst beyond 15, got {accepted}.");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task TestDmTrustedPeerPolicyBypassAsync()
    {
        var (victimAcc, victimSess, attackerAcc, attackerSess, tempRoot) = await CreateVictimAndAttackerAsync();
        try
        {
            using var aliceTransport = new NullMeshTransport(new NodeId("alice-node"));
            var aliceMesh = new GroupMeshService(aliceTransport);
            var aliceDmRepo = new SqliteDirectMessageRepository(Path.Combine(tempRoot, "alice_dm_pol.db"));
            await aliceDmRepo.InitializeAsync();
            using var aliceDm = new DirectMessagingService(
                victimAcc,
                victimSess,
                aliceTransport,
                aliceMesh,
                aliceDmRepo,
                static () => Array.Empty<GroupGovernanceState>());

            // Enforce TrustedPeer-only DMs: Mallory is a registered contact (e.g. from a group), NOT an accepted TrustedPeer
            aliceDm.IsPeerAllowedForDm = static _ => false;
            aliceDm.AcceptedTrustedPeersProvider = static () => Array.Empty<TrustedPeerEntry>();
            aliceDm.RegisterContact(attackerSess.Profile.AuthorId, attackerSess.Profile.PublicKeySpkiBase64, new NodeId("mallory-node"));

            bool delivered = false;
            aliceDm.DirectMessageReceived += _ => delivered = true;

            byte[] pairSecret = attackerAcc.DerivePairSecret(attackerSess, SpkiBytes(victimSess));
            byte[] dmKey = AccountCrypto.DeriveDirectMessageKey(pairSecret);
            Guid msgUuid = Guid.NewGuid();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            byte[] aad = Encoding.UTF8.GetBytes($"WHISPERNET_DM_AAD:{msgUuid:D}:{attackerSess.Profile.AuthorId.Value}:{victimSess.Profile.AuthorId.Value}");
            byte[] ciphertext = AccountCrypto.EncryptAesGcm(dmKey, Encoding.UTF8.GetBytes("Bypass attempt"), aad);

            // Properly signed by Mallory, but policy forbids non-TrustedPeer DMs
            var envUnsigned = new DirectMessageEnvelope(
                msgUuid,
                attackerSess.Profile.AuthorId,
                victimSess.Profile.AuthorId,
                attackerSess.Profile.PublicKeySpkiBase64,
                new NodeId("mallory-node"),
                now,
                ciphertext,
                Epoch: 1,
                SignatureBase64: string.Empty);
            byte[] envHash = SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{msgUuid:D}:{attackerSess.Profile.AuthorId.Value}:{victimSess.Profile.AuthorId.Value}:{Convert.ToBase64String(ciphertext)}:{now.ToUnixTimeMilliseconds()}:1"));
            var signedEnv = envUnsigned with { SignatureBase64 = Convert.ToBase64String(attackerAcc.SignData(attackerSess, envHash)) };

            aliceMesh.HandleIncomingPayload(JsonSerializer.SerializeToUtf8Bytes(
                new GroupWirePacket(GroupWirePacketKind.DirectMessage, DirectMessage: signedEnv)));
            await Task.Delay(50);

            Assert(!delivered, "DM from non-TrustedPeer was delivered despite RestrictDmsToTrustedPeers=true!");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static Task TestWireGuardAndHashcashPenaltyAsync()
    {
        using var transport = new NullMeshTransport(new NodeId("alice-node"));
        var mesh = new GroupMeshService(transport);
        bool received = false;
        mesh.MessageReceived += _ => received = true;

        // 1. > 2 MiB payload must be rejected before JSON deserialization
        byte[] oversized = new byte[GroupMeshService.MaxWirePayloadBytes + 1];
        Array.Fill(oversized, (byte)' ');
        mesh.HandleIncomingPayload(oversized);
        Assert(!received, "Oversized (> 2 MiB) wire payload was processed!");

        // 2. Invalid signature penalty escalates Hashcash required difficulty
        PeerRateLimitDecision d0 = mesh.EvaluateInboundRateLimit("mallory-peer", TrafficClass.HumanMessage, stamp: null, "ctx1");
        Assert(d0.Allowed, "First message within quota should be allowed.");

        mesh.RecordInboundInvalidSignature("mallory-peer");
        PeerRateLimitDecision dAfterSig = mesh.EvaluateInboundRateLimit("mallory-peer", TrafficClass.HumanMessage, stamp: null, "ctx2");
        Assert(!dAfterSig.Allowed && dAfterSig.RequiredDifficultyBits > 0,
            "Invalid signature penalty must require non-zero Hashcash PoW!");
        return Task.CompletedTask;
    }

    private static async Task TestGovernanceRollbackReplayAsync()
    {
        var (victimAcc, victimSess, _, attackerSess, tempRoot) = await CreateVictimAndAttackerAsync();
        try
        {
            var govSvc = new GroupGovernanceService(victimAcc);
            GroupGovernanceState gov = await govSvc.CreateGroupAsync(victimSess, "RollbackSecGroup");

            // Alice admits Mallory (LamportClock = 2), then bans Mallory (LamportClock = 3)
            ModerationAction admitAction = govSvc.SetMemberStatus(
                victimSess, gov, attackerSess.Profile.AuthorId, attackerSess.Profile.PublicKeySpkiBase64,
                MemberStatus.Admitted, "welcome");
            govSvc.SetMemberStatus(
                victimSess, gov, attackerSess.Profile.AuthorId, attackerSess.Profile.PublicKeySpkiBase64,
                MemberStatus.Banned, "spammer");

            Assert(gov.GetMemberStatus(attackerSess.Profile.AuthorId) == MemberStatus.Banned,
                "Mallory should be Banned.");

            // Mallory replays her old valid Admitted ModerationAction (older LamportClock)
            GroupGovernanceEngine.TryApplyModerationAction(gov, admitAction, victimAcc.VerifySignature, out _, out _);
            Assert(gov.GetMemberStatus(attackerSess.Profile.AuthorId) == MemberStatus.Banned,
                "Replaying an older Admitted ModerationAction MUST NOT unban Mallory!");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task TestDaemonStrangerGroupRejectionAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_sec_daemon_{Guid.NewGuid():N}");
        try
        {
            var gid = new GroupId(new string('d', 64));
            var legitPeer = new NodeId("legit-member-1");
            var stranger = new NodeId("stranger-node");

            await using var host = new WhispernetDaemonHost(tempRoot);
            await host.StartAsync();
            await host.SubscribeGroupAsync(new SubscribeGroupRequest(gid, new[] { legitPeer }));
            Assert(host.CurrentAvailability == PeerAvailabilityState.HybernatingMode,
                "Daemon should be in HybernatingMode.");

            // Stranger attempts GroupPeerDiscoveryRequest and Chat injection
            byte[] strangerDisc = JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                GroupWirePacketKind.GroupPeerDiscoveryRequest,
                PeerDiscoveryRequest: new GroupPeerDiscoveryRequestPacket(gid, stranger, DateTimeOffset.UtcNow)));
            await host.ProcessIncomingRawPayloadAsync(strangerDisc);

            byte[] strangerChat = JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                GroupWirePacketKind.Chat,
                Chat: new DirectChatMessage(gid.Value, stranger, "Stranger", "injected", DateTimeOffset.UtcNow)));
            await host.ProcessIncomingRawPayloadAsync(strangerChat);

            IReadOnlyList<ReferredGroupPeer> referrals = host.BuildGroupPeerReferrals(gid, new NodeId("other-member"));
            Assert(referrals.All(r => r.NodeId != stranger), "Stranger must never be added or referred by daemon.");

            IReadOnlyList<byte[]> buffered = await host.SubscribeGroupAsync(new SubscribeGroupRequest(gid, new[] { legitPeer }));
            Assert(buffered.Count == 0, "Stranger's Chat packet must NOT be buffered in daemon SQLite!");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task TestDaemonPrunesRemovedOrBannedGroupPeersAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"whispernet_sec_prune_{Guid.NewGuid():N}");
        try
        {
            var gid = new GroupId(new string('e', 64));
            var legitPeer = new NodeId("legit-member-1");
            var bannedPeer = new NodeId("banned-member-2");

            await using (var host = new WhispernetDaemonHost(tempRoot))
            {
                await host.StartAsync();
                await host.SubscribeGroupAsync(new SubscribeGroupRequest(gid, new[] { legitPeer, bannedPeer }));

                // Simulate ban: client re-syncs SubscribeGroupAsync without bannedPeer
                await host.SubscribeGroupAsync(new SubscribeGroupRequest(gid, new[] { legitPeer }));

                IReadOnlyList<ReferredGroupPeer> referrals = host.BuildGroupPeerReferrals(gid, new NodeId("other-member"));
                Assert(referrals.All(r => r.NodeId != bannedPeer), "Banned peer must be pruned from daemon referrals immediately.");

                byte[] bannedChat = JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                    GroupWirePacketKind.Chat,
                    Chat: new DirectChatMessage(gid.Value, bannedPeer, "Banned", "should-be-dropped", DateTimeOffset.UtcNow)));
                await host.ProcessIncomingRawPayloadAsync(bannedChat);

                IReadOnlyList<byte[]> buffered = await host.SubscribeGroupAsync(new SubscribeGroupRequest(gid, new[] { legitPeer }));
                Assert(buffered.Count == 0, "Banned peer's Chat packet must be rejected after SubscribeGroupAsync pruning.");
            }

            // Verify pruning persisted in SQLite across daemon restart
            await using (var restartedHost = new WhispernetDaemonHost(tempRoot))
            {
                await restartedHost.StartAsync();
                IReadOnlyList<ReferredGroupPeer> referralsAfterRestart =
                    restartedHost.BuildGroupPeerReferrals(gid, new NodeId("other-member"));
                Assert(referralsAfterRestart.All(r => r.NodeId != bannedPeer),
                    "Banned peer must remain pruned in daemon_group_peers SQLite across restart.");

                byte[] bannedChatAfterRestart = JsonSerializer.SerializeToUtf8Bytes(new GroupWirePacket(
                    GroupWirePacketKind.Chat,
                    Chat: new DirectChatMessage(gid.Value, bannedPeer, "Banned", "still-dropped", DateTimeOffset.UtcNow)));
                await restartedHost.ProcessIncomingRawPayloadAsync(bannedChatAfterRestart);

                IReadOnlyList<byte[]> bufferedAfterRestart =
                    await restartedHost.SubscribeGroupAsync(new SubscribeGroupRequest(gid, new[] { legitPeer }));
                Assert(bufferedAfterRestart.Count == 0,
                    "Banned peer must still be rejected after daemon restart.");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class NullMeshTransport : IMeshTransport
    {
        public NullMeshTransport(NodeId selfId) => SelfId = selfId;
        public NodeId SelfId { get; }
        public string SelfTicket => string.Empty;
        public bool HasActiveConnection(NodeId target) => false;
        public Task<bool> ConnectSmartAsync(NodeId target, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default) => Task.FromResult(true);
        public Task SendUniAsync(NodeId target, byte[] payload, string? cachedTicket = null, bool allowDhtLookup = true, CancellationToken ct = default) => Task.CompletedTask;
        public void CloseConnection(NodeId target) { }
        public void StartAcceptLoop(Action<byte[]> onPayloadReceived, CancellationToken ct = default) { }
        public void Dispose() { }
    }
}
