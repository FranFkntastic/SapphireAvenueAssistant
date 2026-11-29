using System.Diagnostics;
using System.Net.Http;
using Dalamud.Game.Chat;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using ECommons.Automation;
using Franthropy.Dalamud.AgentBridge;
using Franthropy.Dalamud.Persistence;
using Lumina.Text.ReadOnly;
using SapphireAvenue.BridgeProtocol;

namespace SapphireAvenueRelay;

internal sealed class CwlsRelayWorker : IDisposable
{
    private const int MaximumOutboxItems = 512;
    // Chat history the relay reads back on start, or after any stretch it couldn't capture live.
    // The coordinator never publishes lines older than this.
    private static readonly TimeSpan BackfillWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CoveragePersistInterval = TimeSpan.FromSeconds(30);
    // Backfill ranges come from this PC's clock while chat lines carry whole-second game
    // timestamps, so both ends are widened by this much. Re-reading a line is harmless: it derives
    // the same ID, which the outbox and the coordinator both treat as one report.
    private static readonly TimeSpan BackfillEdgePadding = TimeSpan.FromSeconds(60);
    // Bounds how long one cycle spends reporting a backlog, so game-bound sends aren't starved.
    private static readonly TimeSpan ObservationFlushBudget = TimeSpan.FromSeconds(3);
    private readonly object gate = new();
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly RelayConfiguration configuration;
    private readonly IChatGui chatGui;
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IPluginLog log;
    private readonly RelayCoordinatorClient coordinator;
    private readonly CancellationTokenSource cancellation = new();
    private readonly string runtimeInstanceId = Guid.NewGuid().ToString("N");
    private readonly string outboxPath;
    private readonly List<ObservationEnvelope> observations;
    private readonly Task loop;
    private TaskCompletionSource<bool>? pendingEcho;
    private string? pendingEchoText;
    private int? pendingEchoSlot;
    private string? pendingEchoCwlsName;
    private bool pendingEchoSuppressesObservation;
    private int? suppressedEchoSlot;
    private PendingSendSnapshot? pendingSend;
    private bool coordinatorReachable;
    private string role = "offline";
    private bool isPreferred;
    private long epoch;
    private DateTimeOffset? leaseExpiresAtUtc;
    private string? lastError;
    private bool identityConflictDetected;
    // The protected credential Windows refused to decrypt. Any new pairing stores a
    // different value, which re-arms the worker without extra bookkeeping.
    private string? unreadableProtectedToken;
    // Live-capture coverage. While capture is active every configured-CWLS line is captured as it
    // arrives, whatever this node's role; backfill reads only the stretches outside coverage.
    private DateTimeOffset? captureActiveSinceUtc;
    private DateTimeOffset? coveredUntilUtc;
    private string? coveredCwlsName;
    private DateTimeOffset lastCoveragePersistUtc;
    private BackfillRange? pendingBackfill;
    // Set when the configured slot is seen holding a different linkshell. The slot's older chat-log
    // history may then belong to that other linkshell, so once the configured one is back,
    // backfill never reaches before that moment (backfillFloor).
    private bool slotHeldOtherCwls;
    private (int Slot, string CwlsName, DateTimeOffset FromUtc)? backfillFloor;
    private readonly Dictionary<string, (int Count, long Timestamp)> liveOrdinals = new(StringComparer.Ordinal);

    public CwlsRelayWorker(
        IDalamudPluginInterface pluginInterface,
        RelayConfiguration configuration,
        IChatGui chatGui,
        IFramework framework,
        IClientState clientState,
        IObjectTable objectTable,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.configuration = configuration;
        this.chatGui = chatGui;
        this.framework = framework;
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.log = log;
        coordinator = new RelayCoordinatorClient(configuration);
        outboxPath = Path.Combine(pluginInterface.GetPluginConfigDirectory(), "observations.json");
        var outbox = LoadOutbox();
        observations = outbox.Items;
        coveredUntilUtc = outbox.CoveredUntilUtc;
        coveredCwlsName = outbox.CoveredCwlsName;
        if (coveredUntilUtc is null && File.Exists(outboxPath))
            AdoptPreCoverageOutboxUnsafe();
        chatGui.ChatMessage += OnChatMessage;
        loop = Task.Run(() => RunAsync(cancellation.Token));
    }

    public string RuntimeInstanceId => runtimeInstanceId;

    public void MarkDisabled()
    {
        lock (gate)
        {
            identityConflictDetected = false;
            SetDisabledUnsafe();
        }
    }

    public RelaySnapshot CreateSnapshot()
    {
        var slots = CwlsStateReader.ReadSlots();
        var actualName = slots.FirstOrDefault(value => value.Slot == configuration.CwlsSlot)?.Name;
        var slotMatches = IsExactSlotMatch(actualName);
        var sendEligibility = EvaluateLocalSendEligibility(requireDirection: true, slots);
        var player = objectTable.LocalPlayer;
        var identity = ReadGameIdentity(player);
        lock (gate)
        {
            return new RelaySnapshot(
                "sapphire-avenue-relay.snapshot.v1",
                clientState.IsLoggedIn,
                identity.CharacterName,
                identity.HomeWorldName,
                slots,
                configuration.CwlsSlot,
                configuration.ExpectedCwlsName,
                actualName,
                slotMatches,
                configuration.ObserveToDiscordEnabled,
                configuration.DiscordToGameEnabled,
                sendEligibility.Allowed,
                RelayConfigurationPolicy.IsCoordinatorConfigured(configuration),
                coordinatorReachable,
                role,
                isPreferred,
                epoch,
                leaseExpiresAtUtc,
                observations.Count,
                pendingSend,
                lastError);
        }
    }

    public async Task<RelayPairingResult> PairAsync(
        string connectionString,
        CancellationToken cancellationToken)
    {
        var bootstrap = RelayConnectionBootstrap.Parse(connectionString);
        var pairing = await coordinator.PairAsync(
            bootstrap.CoordinatorBaseUri.AbsoluteUri,
            bootstrap.PairingCode,
            cancellationToken).ConfigureAwait(false);
        return new RelayPairingResult(
            bootstrap.CoordinatorBaseUri.AbsoluteUri,
            pairing.NodeId,
            pairing.AccessToken);
    }

    public void ApplyPairing(RelayPairingResult pairing)
    {
        var coordinatorUri = RelayConnectionBootstrap.ParseCoordinatorBaseUri(pairing.CoordinatorBaseUrl);
        if (!RelayConfigurationPolicy.IsNodeIdValid(pairing.NodeId) ||
            !RelayConfigurationPolicy.IsAccessTokenValid(pairing.AccessToken))
        {
            throw new InvalidOperationException("The coordinator returned an invalid node identity or credential.");
        }

        var protectedToken = AgentBridgeDataProtection.ProtectToken(
            pairing.AccessToken,
            configuration.PluginInstanceId + ":relay");
        lock (gate)
        {
            configuration.ObserveToDiscordEnabled = false;
            configuration.DiscordToGameEnabled = false;
            configuration.CoordinatorBaseUrl = coordinatorUri.AbsoluteUri;
            configuration.NodeId = pairing.NodeId;
            configuration.NodeLabel = string.Empty;
            configuration.RelayProtectedAccessToken = protectedToken;
            identityConflictDetected = false;
            SetDisabledUnsafe();
            configuration.Save(pluginInterface);
        }
    }

    public string? SelectCwls(CwlsSlotSnapshot selection)
    {
        var discovered = CwlsStateReader.ReadSlots();
        if (RelayConfigurationPolicy.ResolveSelection(discovered, selection.Slot, selection.Name) is null)
            return "That cross-world linkshell is no longer available. Open the list and select it again.";

        lock (gate)
        {
            configuration.CwlsSlot = selection.Slot;
            configuration.ExpectedCwlsName = selection.Name;
            slotHeldOtherCwls = false;
            lastError = null;
            configuration.Save(pluginInterface);
        }

        return null;
    }

    public string? SetDirections(bool observeToDiscord, bool discordToGame)
    {
        var snapshot = CreateSnapshot();
        if ((observeToDiscord || discordToGame) && (!snapshot.SlotMatches || !snapshot.CoordinatorConfigured))
            return "Pair this installation and select the exact current CWLS before enabling relay participation.";

        lock (gate)
        {
            configuration.ObserveToDiscordEnabled = observeToDiscord;
            configuration.DiscordToGameEnabled = discordToGame;
            if (!observeToDiscord && !discordToGame)
                SetDisabledUnsafe();
            configuration.Save(pluginInterface);
        }

        return null;
    }

    public void ClearConfiguration()
    {
        lock (gate)
        {
            configuration.ObserveToDiscordEnabled = false;
            configuration.DiscordToGameEnabled = false;
            configuration.CoordinatorBaseUrl = string.Empty;
            configuration.NodeId = string.Empty;
            configuration.NodeLabel = string.Empty;
            configuration.RelayProtectedAccessToken = string.Empty;
            configuration.CwlsSlot = 0;
            configuration.ExpectedCwlsName = string.Empty;
            identityConflictDetected = false;
            SetDisabledUnsafe();
            configuration.Save(pluginInterface);
        }
    }

    public async Task<RelayTestReceipt> SendTestAsync(string message, CancellationToken cancellationToken)
    {
        var normalized = CwlsChannels.Normalize(message, 300)
            ?? throw new InvalidOperationException("Test message is empty.");
        await sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var eligibility = await framework.RunOnTick(
                () => GetEligibility(requireDirection: false),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!eligibility.Allowed)
                return new RelayTestReceipt(false, "not-sent", eligibility.Reason, null, null);

            var echoText = $"[Discord · Relay Test] {normalized}";
            var startedAt = DateTimeOffset.UtcNow;
            DeliveryOutcome outcome;
            string detail;
            try
            {
                var attempt = await SendAndConfirmEchoAsync(
                    echoText,
                    "local-test",
                    "local-test",
                    requireDirection: false,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                outcome = attempt.Outcome;
                detail = outcome == DeliveryOutcome.Sent
                    ? "Matching CWLS echo observed."
                    : attempt.Detail;
            }
            catch (ArgumentException exception)
            {
                outcome = DeliveryOutcome.NotSent;
                detail = $"The game rejected the message before submission: {exception.Message}";
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                outcome = DeliveryOutcome.Ambiguous;
                detail = $"The send outcome is uncertain: {exception.Message}";
            }
            return new RelayTestReceipt(
                outcome == DeliveryOutcome.Sent,
                ToWireName(outcome),
                detail,
                echoText,
                startedAt);
        }
        finally
        {
            sendGate.Release();
        }
    }

    public void Dispose()
    {
        chatGui.ChatMessage -= OnChatMessage;
        cancellation.Cancel();
        lock (gate)
        {
            pendingEcho?.TrySetCanceled();
            TryPersistOutbox();
        }
        _ = loop.ContinueWith(
            completed =>
            {
                _ = completed.Exception;
                coordinator.Dispose();
                sendGate.Dispose();
                cancellation.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var moreObservations = false;
            try
            {
                if (!RelayConfigurationPolicy.IsCoordinatorConfigured(configuration))
                {
                    MarkCaptureInactive();
                    SetDisconnected("Relay coordinator is not configured.");
                }
                else if (HasIdentityConflict())
                {
                    // The coordinator revoked this credential. A new pairing is required;
                    // retrying would only hammer a permanently fenced identity.
                    MarkCaptureInactive();
                }
                else if (HasUnreadableCredential())
                {
                    // Windows cannot decrypt the saved credential. Like a revoked pairing,
                    // only a new pairing can fix it, so stay idle instead of failing every cycle.
                    MarkCaptureInactive();
                }
                else
                {
                    var cycle = await framework.RunOnTick(
                        () =>
                        {
                            var slots = CwlsStateReader.ReadSlots();
                            return new RelayCycleContext(
                                EvaluateLocalSendEligibility(requireDirection: true, slots),
                                ReadGameIdentity(objectTable.LocalPlayer),
                                ReadCaptureCwlsName(slots),
                                configuration.CwlsSlot,
                                slots.FirstOrDefault(value => value.Slot == configuration.CwlsSlot)?.Name);
                        },
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    // Capture and backfill don't depend on the coordinator: lines wait in the
                    // persistent outbox through any outage.
                    UpdateCaptureCoverage(cycle.CaptureCwlsName, cycle.ConfiguredSlot, cycle.ConfiguredSlotName, DateTimeOffset.UtcNow);
                    await BackfillIfPendingAsync(cancellationToken).ConfigureAwait(false);
                    var heartbeat = await coordinator.HeartbeatAsync(
                        runtimeInstanceId,
                        cycle.SendEligibility.Allowed,
                        cycle.Identity,
                        cycle.CaptureCwlsName,
                        cancellationToken).ConfigureAwait(false);
                    lock (gate)
                    {
                        coordinatorReachable = true;
                        role = heartbeat.Role;
                        isPreferred = heartbeat.IsPreferred;
                        epoch = heartbeat.Epoch;
                        leaseExpiresAtUtc = heartbeat.ExpiresAtUtc;
                        lastError = null;
                        if (configuration.DiscordToGameEnabled && !cycle.SendEligibility.Allowed)
                            lastError = cycle.SendEligibility.Reason;
                    }

                    moreObservations = await FlushObservationsAsync(cancellationToken).ConfigureAwait(false);
                    if (configuration.DiscordToGameEnabled &&
                        cycle.SendEligibility.Allowed &&
                        string.Equals(heartbeat.Role, "leader", StringComparison.OrdinalIgnoreCase))
                    {
                        await ClaimAndSendAsync(heartbeat.Epoch, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (NodeIdentityConflictException exception)
            {
                lock (gate)
                {
                    identityConflictDetected = true;
                    coordinatorReachable = true;
                    role = "identity-conflict";
                    isPreferred = false;
                    leaseExpiresAtUtc = null;
                    lastError = exception.Message;
                }
                log.Error(exception, "Relay pairing was revoked because its character and home world are already claimed.");
            }
            catch (RelayCredentialUnreadableException exception)
            {
                lock (gate)
                {
                    unreadableProtectedToken = configuration.RelayProtectedAccessToken;
                    coordinatorReachable = false;
                    role = "pairing-unreadable";
                    isPreferred = false;
                    leaseExpiresAtUtc = null;
                    lastError = exception.Message;
                }
                log.Error(exception, "Relay paused: the saved pairing cannot be decrypted for this Windows account (node {NodeId}). It will stay paused until this installation is paired again.", configuration.NodeId);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException or InvalidDataException)
            {
                SetDisconnected(exception.Message);
                log.Warning(exception, "Sapphire relay cycle failed closed.");
            }

            var delay = moreObservations ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(3);
            try { await Task.Delay(delay, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    // Reports every queued line, whatever this node's role or epoch: being leader governs only
    // game-bound sends. A line leaves the outbox only once the coordinator accepts it (or calls
    // it a duplicate or too old) or permanently refuses it. Returns true when a backlog remains.
    private async Task<bool> FlushObservationsAsync(CancellationToken cancellationToken)
    {
        var budget = Stopwatch.StartNew();
        var refused = 0;
        try
        {
            while (configuration.ObserveToDiscordEnabled)
            {
                if (budget.Elapsed >= ObservationFlushBudget)
                    return true;

                ObservationEnvelope? observation;
                lock (gate)
                    observation = observations.FirstOrDefault();
                if (observation is null)
                    return false;

                var submission = await coordinator.PostObservationAsync(
                    observation,
                    runtimeInstanceId,
                    cancellationToken).ConfigureAwait(false);
                if (submission == ObservationSubmission.Retry)
                {
                    lock (gate)
                        lastError = "The coordinator isn't accepting this relay's CWLS lines yet; they're kept and retried.";
                    return false;
                }

                if (submission == ObservationSubmission.Refused)
                    refused++;

                lock (gate)
                {
                    var index = observations.FindIndex(item => item.ObservationId == observation.ObservationId);
                    if (index >= 0)
                    {
                        observations.RemoveAt(index);
                        TryPersistOutbox();
                    }
                }
            }

            return false;
        }
        finally
        {
            if (refused > 0)
            {
                log.Warning(
                    "The coordinator permanently refused {Count} CWLS line(s) from this relay (for example because it is watching a different CWLS than the community's).",
                    refused);
            }
        }
    }

    private async Task ClaimAndSendAsync(long leaseEpoch, CancellationToken cancellationToken)
    {
        await sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var eligibility = await framework.RunOnTick(
                () => GetEligibility(requireDirection: true),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!eligibility.Allowed)
            {
                lock (gate) lastError = eligibility.Reason;
                return;
            }

            var message = await coordinator.ClaimAsync(runtimeInstanceId, leaseEpoch, cancellationToken).ConfigureAwait(false);
            if (message is null)
                return;

            DeliveryOutcome outcome;
            int? echoSlot = null;
            try
            {
                var echoText = CwlsChannels.FormatDiscordLine(message.DiscordDisplayName, message.Content);
                var attempt = await SendAndConfirmEchoAsync(
                    echoText,
                    message.MessageId,
                    message.ClaimId,
                    requireDirection: true,
                    suppressEchoObservation: true,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                outcome = attempt.Outcome;
                echoSlot = attempt.SuppressedEchoSlot;
                if (outcome != DeliveryOutcome.Sent)
                {
                    lock (gate) lastError = attempt.Detail;
                }
            }
            catch (ArgumentException exception)
            {
                lock (gate) lastError = exception.Message;
                outcome = DeliveryOutcome.NotSent;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                lock (gate) lastError = exception.Message;
                outcome = DeliveryOutcome.Ambiguous;
            }

            using var completionTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await coordinator.CompleteAsync(
                    runtimeInstanceId,
                    leaseEpoch,
                    message,
                    outcome,
                    echoSlot,
                    completionTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                lock (gate) lastError = $"Game outcome is {ToWireName(outcome)}, but coordinator completion failed: {exception.Message}";
            }
        }
        finally
        {
            sendGate.Release();
        }
    }

    private async Task<SendAttemptResult> SendAndConfirmEchoAsync(
        string echoText,
        string messageId,
        string claimId,
        bool requireDirection,
        CancellationToken cancellationToken,
        bool suppressEchoObservation = false)
    {
        var echo = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            pendingEcho = echo;
            pendingEchoText = echoText;
            pendingEchoSuppressesObservation = suppressEchoObservation;
            suppressedEchoSlot = null;
            pendingSend = new PendingSendSnapshot(messageId, claimId, echoText, DateTimeOffset.UtcNow);
        }

        try
        {
            var submission = await framework.RunOnTick(
                () => SubmitIfEligible(echoText, requireDirection),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!submission.Submitted)
                return new SendAttemptResult(DeliveryOutcome.NotSent, submission.Detail);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await echo.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                int? echoSlot;
                lock (gate) echoSlot = suppressedEchoSlot;
                return new SendAttemptResult(DeliveryOutcome.Sent, "Matching CWLS echo observed.", echoSlot);
            }
            catch (OperationCanceledException)
            {
                return new SendAttemptResult(
                    DeliveryOutcome.Ambiguous,
                    "The message was submitted, but no authoritative CWLS echo was observed.");
            }
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(pendingEcho, echo))
                {
                    pendingEcho = null;
                    pendingEchoText = null;
                    pendingEchoSlot = null;
                    pendingEchoCwlsName = null;
                    pendingEchoSuppressesObservation = false;
                    suppressedEchoSlot = null;
                    pendingSend = null;
                }
            }
        }
    }

    private SendSubmission SubmitIfEligible(string echoText, bool requireDirection)
    {
        var eligibility = GetEligibility(requireDirection);
        if (!eligibility.Allowed ||
            eligibility.VerifiedSlot is not { } verifiedSlot ||
            eligibility.VerifiedName is not { } verifiedName)
            return new SendSubmission(false, eligibility.Reason);

        // The game state, exact slot/name check, captured slot, and submit all occur in this
        // one framework callback. Mutable configuration is never read after verification.
        lock (gate)
        {
            pendingEchoSlot = verifiedSlot;
            pendingEchoCwlsName = verifiedName;
        }
        Chat.SendMessage($"/cwl{verifiedSlot} {echoText}");
        return new SendSubmission(true, "Message submitted; waiting for the authoritative CWLS echo.");
    }

    private void OnChatMessage(IHandleableChatMessage chatMessage)
    {
        var slot = CwlsChannels.ToSlot(chatMessage.LogKind);
        if (slot is null)
            return;

        var actualName = CwlsStateReader.ReadSlots().FirstOrDefault(value => value.Slot == slot.Value)?.Name;
        var line = ParseChatLine(chatMessage.OriginalSender, chatMessage.OriginalMessage);
        if (line is null)
            return;

        TaskCompletionSource<bool>? echo = null;
        lock (gate)
        {
            if (pendingEcho is not null &&
                pendingEchoSlot == slot.Value &&
                string.Equals(pendingEchoCwlsName, actualName, StringComparison.Ordinal) &&
                string.Equals(pendingEchoText, line.Content, StringComparison.Ordinal) &&
                IsLocalPlayer(line.SenderName))
            {
                echo = pendingEcho;
            }

            // Every relay watching the configured CWLS captures every line, whatever its role or
            // epoch; the coordinator decides which reports are the same line.
            var isConfiguredSlot = configuration.ObserveToDiscordEnabled &&
                slot.Value == configuration.CwlsSlot &&
                MayCaptureUnsafe();
            var mayCapture = isConfiguredSlot && IsExactSlotMatch(actualName);
            if (isConfiguredSlot && !mayCapture)
            {
                // The configured slot's name didn't read as the expected CWLS for this line (a
                // transient read, or a reshuffled slot). Capture is no longer known complete, so
                // the gap is read back from the chat log once the slot matches again.
                captureActiveSinceUtc = null;
                NoteConfiguredSlotNameUnsafe(slot.Value, actualName);
            }

            if (mayCapture && echo is not null && pendingEchoSuppressesObservation)
            {
                // The confirmed echo of a coordinator send is not an ordinary observation: the
                // coordinator renders the confirmation itself (or only reacts, for channel
                // messages), so reporting it would post every relayed line twice. The slot tells
                // the coordinator this echo would otherwise have been published.
                suppressedEchoSlot = slot.Value;
            }
            else if (mayCapture)
            {
                var now = DateTimeOffset.UtcNow;
                if (captureActiveSinceUtc is null)
                    BeginCaptureUnsafe(actualName!, now);

                long timestamp = chatMessage.Timestamp > 0 ? chatMessage.Timestamp : now.ToUnixTimeSeconds();
                var ordinal = NextLiveOrdinalUnsafe(timestamp, line.SenderName, line.Content);
                var observation = new ObservationEnvelope(
                    CwlsChannels.ObservationId(timestamp, line.SenderName, line.Content, ordinal),
                    slot.Value,
                    line.SenderName,
                    line.SenderWorld,
                    line.Content,
                    DateTimeOffset.FromUnixTimeSeconds(timestamp),
                    runtimeInstanceId,
                    epoch,
                    actualName);
                if (observations.All(item => item.ObservationId != observation.ObservationId))
                {
                    if (observations.Count >= MaximumOutboxItems)
                    {
                        // Capture stops being complete here; once the outbox drains, the gap is
                        // backfilled from the chat log instead of being lost.
                        captureActiveSinceUtc = null;
                        lastError = "Observation outbox is full; relay capture is paused rather than discarding older lines.";
                    }
                    else
                    {
                        InsertObservationUnsafe(observation);
                        TryPersistOutbox();
                    }
                }
            }
        }

        echo?.TrySetResult(true);
    }

    private static ParsedChatLine? ParseChatLine(ReadOnlySeString sender, ReadOnlySeString message)
    {
        var senderString = sender.ToDalamudString();
        var player = senderString.Payloads.OfType<PlayerPayload>().FirstOrDefault();
        var senderName = CwlsChannels.Normalize(player?.PlayerName ?? senderString.TextValue, 128) ?? "Unknown";
        var senderWorld = CwlsChannels.Normalize(player?.World.ValueNullable?.Name.ToString(), 64);
        var content = CwlsChannels.Normalize(message.ExtractText(), 500);
        return content is null ? null : new ParsedChatLine(senderName, senderWorld, content);
    }

    // Framework thread. The exact CWLS this installation is capturing, or null when it isn't.
    private string? ReadCaptureCwlsName(IReadOnlyList<CwlsSlotSnapshot> slots)
    {
        if (!configuration.ObserveToDiscordEnabled || !clientState.IsLoggedIn)
            return null;
        var actualName = slots.FirstOrDefault(value => value.Slot == configuration.CwlsSlot)?.Name;
        return IsExactSlotMatch(actualName) ? actualName : null;
    }

    // An unreadable slot name says nothing; a readable different one means the slot was reshuffled.
    private void NoteConfiguredSlotNameUnsafe(int slot, string? actualName)
    {
        if (slot == configuration.CwlsSlot && !string.IsNullOrWhiteSpace(actualName) && !IsExactSlotMatch(actualName))
            slotHeldOtherCwls = true;
    }

    private bool MayCaptureUnsafe() =>
        !identityConflictDetected &&
        !(unreadableProtectedToken is not null &&
          string.Equals(unreadableProtectedToken, configuration.RelayProtectedAccessToken, StringComparison.Ordinal)) &&
        RelayConfigurationPolicy.IsCoordinatorConfigured(configuration);

    private void UpdateCaptureCoverage(
        string? captureCwlsName,
        int configuredSlot,
        string? configuredSlotName,
        DateTimeOffset now)
    {
        lock (gate)
        {
            if (configuration.ObserveToDiscordEnabled)
                NoteConfiguredSlotNameUnsafe(configuredSlot, configuredSlotName);
            if (captureCwlsName is null || observations.Count >= MaximumOutboxItems)
            {
                captureActiveSinceUtc = null;
                return;
            }

            // A different CWLS selection starts a new capture: the old coverage says nothing
            // about the new linkshell's history.
            if (captureActiveSinceUtc is null ||
                !string.Equals(coveredCwlsName, captureCwlsName, StringComparison.Ordinal))
            {
                BeginCaptureUnsafe(captureCwlsName, now);
            }

            coveredUntilUtc = now;
            coveredCwlsName = captureCwlsName;
            if (now - lastCoveragePersistUtc >= CoveragePersistInterval)
                TryPersistOutbox();
        }
    }

    private void MarkCaptureInactive()
    {
        lock (gate)
            captureActiveSinceUtc = null;
    }

    // Capture just became complete again (plugin start, login, CWLS slot readable again, outbox
    // drained). Everything since the last moment capture was known complete for this CWLS, at
    // most the backfill window, is read back from the game's chat log. Both ends are padded:
    // overlap only re-derives IDs this relay already reported, which is idempotent.
    private void BeginCaptureUnsafe(string cwlsName, DateTimeOffset at)
    {
        captureActiveSinceUtc = at;
        if (slotHeldOtherCwls)
        {
            // The slot held another linkshell since capture last ran; its older log lines can't be
            // attributed to this one, so history before now is off limits.
            backfillFloor = (configuration.CwlsSlot, cwlsName, at);
            slotHeldOtherCwls = false;
        }

        var windowStart = at - BackfillWindow;
        var from = coveredUntilUtc is { } covered &&
                   string.Equals(coveredCwlsName, cwlsName, StringComparison.Ordinal) &&
                   covered > windowStart
            ? covered - BackfillEdgePadding
            : windowStart;
        if (pendingBackfill is { } previous &&
            string.Equals(previous.CwlsName, cwlsName, StringComparison.Ordinal) &&
            previous.FromUtc < from)
        {
            from = previous.FromUtc;
        }

        if (from < windowStart)
            from = windowStart;
        if (backfillFloor is { } floor &&
            floor.Slot == configuration.CwlsSlot &&
            string.Equals(floor.CwlsName, cwlsName, StringComparison.Ordinal) &&
            from < floor.FromUtc)
        {
            from = floor.FromUtc;
        }

        var to = at + BackfillEdgePadding;
        pendingBackfill = from < to
            ? new BackfillRange(cwlsName, configuration.CwlsSlot, from, to)
            : null;
    }

    private async Task BackfillIfPendingAsync(CancellationToken cancellationToken)
    {
        BackfillRange? range;
        lock (gate)
            range = pendingBackfill;
        if (range is null)
            return;

        // The chat log is game memory: read and parse it on the framework thread.
        var lines = await framework.RunOnTick(
            () => ReadBackfillLines(range),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (lines is null)
            return; // The chat log isn't available yet; try again next cycle.

        var added = 0;
        lock (gate)
        {
            if (!ReferenceEquals(pendingBackfill, range))
                return; // Superseded by a wider range; the next cycle reads that instead.

            BackfillRange? remaining = null;
            foreach (var observation in lines)
            {
                if (observations.Any(item => item.ObservationId == observation.ObservationId))
                    continue;
                if (observations.Count >= MaximumOutboxItems)
                {
                    remaining = range with { FromUtc = observation.ObservedAtUtc };
                    captureActiveSinceUtc = null;
                    lastError = "Observation outbox is full; relay capture is paused rather than discarding older lines.";
                    break;
                }

                InsertObservationUnsafe(observation);
                added++;
            }

            pendingBackfill = remaining;
            if (added > 0)
                TryPersistOutbox();
        }

        if (added > 0)
        {
            log.Information(
                "Backfilled {Count} CWLS line(s) from the game's chat log ({From:u} to {To:u}).",
                added,
                range.FromUtc,
                range.ToUtc);
        }
    }

    // Framework thread. Returns null when the chat log can't be read yet.
    private List<ObservationEnvelope>? ReadBackfillLines(BackfillRange range)
    {
        var actualName = CwlsStateReader.ReadSlots().FirstOrDefault(value => value.Slot == range.Slot)?.Name;
        if (string.IsNullOrWhiteSpace(actualName))
            return null; // The slot list isn't readable right now; try again next cycle.
        if (!string.Equals(actualName, range.CwlsName, StringComparison.Ordinal))
            return []; // The slot no longer holds that CWLS, so its history can't be attributed to it.

        var raw = CwlsChatLog.ReadRecent(
            (ushort)CwlsChannels.ForSlot(range.Slot),
            (int)range.FromUtc.ToUnixTimeSeconds(),
            (int)range.ToUtc.ToUnixTimeSeconds());
        if (raw is null)
            return null;

        var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new List<ObservationEnvelope>(raw.Count);
        foreach (var entry in raw)
        {
            var line = ParseChatLine(new ReadOnlySeString(entry.Sender), new ReadOnlySeString(entry.Message));
            if (line is null)
                continue;
            // This relay's own game-bound sends; the coordinator already confirms those.
            if (IsLocalPlayer(line.SenderName) && CwlsChannels.IsRelayedDiscordLine(line.Content))
                continue;

            var key = OrdinalKey(entry.Timestamp, line.SenderName, line.Content);
            var ordinal = ordinals.TryGetValue(key, out var seen) ? seen : 0;
            ordinals[key] = ordinal + 1;
            result.Add(new ObservationEnvelope(
                CwlsChannels.ObservationId(entry.Timestamp, line.SenderName, line.Content, ordinal),
                range.Slot,
                line.SenderName,
                line.SenderWorld,
                line.Content,
                DateTimeOffset.FromUnixTimeSeconds(entry.Timestamp),
                runtimeInstanceId,
                epoch,
                range.CwlsName));
        }

        return result;
    }

    // Identical lines said within one second get distinct, repeatable IDs: the n-th occurrence
    // seen live and the n-th occurrence read back from the log derive the same value.
    private int NextLiveOrdinalUnsafe(long timestamp, string senderName, string content)
    {
        if (liveOrdinals.Count > 1024)
        {
            foreach (var stale in liveOrdinals.Where(item => item.Value.Timestamp < timestamp - 60).Select(item => item.Key).ToList())
                liveOrdinals.Remove(stale);
        }

        var key = OrdinalKey(timestamp, senderName, content);
        var ordinal = liveOrdinals.TryGetValue(key, out var seen) ? seen.Count : 0;
        liveOrdinals[key] = (ordinal + 1, timestamp);
        return ordinal;
    }

    private static string OrdinalKey(long timestamp, string senderName, string content) =>
        string.Join('\u001f', timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture), senderName, content);

    // The outbox stays in observed order so backfilled history reaches Discord in sequence.
    private void InsertObservationUnsafe(ObservationEnvelope observation)
    {
        var index = observations.Count;
        while (index > 0 && observations[index - 1].ObservedAtUtc > observation.ObservedAtUtc)
            index--;
        observations.Insert(index, observation);
    }

    private RelaySendEligibility GetEligibility(bool requireDirection) =>
        EvaluateLocalSendEligibility(requireDirection, CwlsStateReader.ReadSlots());

    private RelaySendEligibility EvaluateLocalSendEligibility(
        bool requireDirection,
        IReadOnlyList<CwlsSlotSnapshot> discoveredSlots) =>
        RelayConfigurationPolicy.EvaluateSendEligibility(
            requireDirection,
            configuration.DiscordToGameEnabled,
            clientState.IsLoggedIn,
            objectTable.LocalPlayer is not null,
            configuration.CwlsSlot,
            configuration.ExpectedCwlsName,
            discoveredSlots);

    private bool IsExactSlotMatch(string? actualName) =>
        !string.IsNullOrWhiteSpace(actualName) &&
        string.Equals(actualName, configuration.ExpectedCwlsName, StringComparison.Ordinal);

    private bool IsLocalPlayer(string senderName) =>
        string.Equals(objectTable.LocalPlayer?.Name.TextValue, senderName, StringComparison.Ordinal);

    private bool HasIdentityConflict()
    {
        lock (gate)
            return identityConflictDetected;
    }

    private bool HasUnreadableCredential()
    {
        lock (gate)
            return unreadableProtectedToken is not null &&
                string.Equals(unreadableProtectedToken, configuration.RelayProtectedAccessToken, StringComparison.Ordinal);
    }

    private static RelayGameIdentity ReadGameIdentity(Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter? player)
    {
        if (player is null)
            return new RelayGameIdentity(null, null, null);

        var characterName = CwlsChannels.Normalize(player.Name.TextValue, 64);
        var homeWorldName = CwlsChannels.Normalize(player.HomeWorld.ValueNullable?.Name.ToString(), 64);
        return characterName is null || homeWorldName is null || player.HomeWorld.RowId == 0
            ? new RelayGameIdentity(null, null, null)
            : new RelayGameIdentity(characterName, player.HomeWorld.RowId, homeWorldName);
    }

    // An outbox written before 0.5 has no coverage. That relay was already running and reporting
    // under the old ID scheme, so re-reading the full window would report every recent line again
    // under new IDs. Treat it as covered up to its last write (it is saved on every capture and on
    // unload) or its newest queued line, whichever is later. Only a first install with no outbox
    // file reads the full window.
    private void AdoptPreCoverageOutboxUnsafe()
    {
        if (string.IsNullOrWhiteSpace(configuration.ExpectedCwlsName))
            return;

        DateTimeOffset? covered = null;
        try
        {
            // 0.5 and later always write the coverage property (null until capture first runs),
            // and such an outbox has no old-scheme history to protect.
            if (File.ReadAllText(outboxPath).Contains("\"coveredUntilUtc\"", StringComparison.OrdinalIgnoreCase))
                return;
            covered = new DateTimeOffset(File.GetLastWriteTimeUtc(outboxPath), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.Warning(exception, "Could not read the observation outbox's last write time; using its newest line.");
        }

        foreach (var item in observations)
        {
            if (covered is null || item.ObservedAtUtc > covered)
                covered = item.ObservedAtUtc;
        }

        if (covered is null)
            return;
        coveredUntilUtc = covered;
        coveredCwlsName = configuration.ExpectedCwlsName;
        log.Information(
            "Observation outbox predates capture coverage; treating {CwlsName} as covered until {CoveredUntil:u}.",
            coveredCwlsName,
            covered.Value);
    }

    private ObservationOutbox LoadOutbox()
    {
        if (!File.Exists(outboxPath))
            return new ObservationOutbox([]);
        try
        {
            var outbox = AtomicJsonFile.Read<ObservationOutbox>(outboxPath, RelayJsonContext.Default.Options);
            return outbox is null ? new ObservationOutbox([]) : outbox with { Items = outbox.Items ?? [] };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            var quarantine = $"{outboxPath}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
            File.Move(outboxPath, quarantine, overwrite: false);
            lastError = $"A corrupt observation outbox was quarantined as {Path.GetFileName(quarantine)}.";
            log.Error(exception, "Sapphire relay observation outbox was corrupt and has been quarantined.");
            return new ObservationOutbox([]);
        }
    }

    private void TryPersistOutbox()
    {
        try
        {
            lastCoveragePersistUtc = DateTimeOffset.UtcNow;
            AtomicJsonFile.Write(
                outboxPath,
                new ObservationOutbox([.. observations], coveredUntilUtc, coveredCwlsName),
                RelayJsonContext.Default.Options);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            lastError = $"Observation outbox could not be persisted: {exception.Message}";
            log.Error(exception, "Sapphire relay observation outbox persistence failed.");
        }
    }

    private void SetDisconnected(string error)
    {
        lock (gate)
        {
            coordinatorReachable = false;
            role = "offline";
            isPreferred = false;
            leaseExpiresAtUtc = null;
            lastError = error;
        }
    }

    private void SetDisabledUnsafe()
    {
        coordinatorReachable = false;
        role = "disabled";
        isPreferred = false;
        epoch = 0;
        leaseExpiresAtUtc = null;
        lastError = null;
    }

    private static string ToWireName(DeliveryOutcome outcome) => outcome switch
    {
        DeliveryOutcome.Sent => "sent",
        DeliveryOutcome.NotSent => "not-sent",
        _ => "ambiguous",
    };

    private sealed record SendSubmission(bool Submitted, string Detail);
    private sealed record SendAttemptResult(DeliveryOutcome Outcome, string Detail, int? SuppressedEchoSlot = null);
    private sealed record RelayCycleContext(
        RelaySendEligibility SendEligibility,
        RelayGameIdentity Identity,
        string? CaptureCwlsName,
        int ConfiguredSlot,
        string? ConfiguredSlotName);
    private sealed record ParsedChatLine(string SenderName, string? SenderWorld, string Content);
    private sealed record BackfillRange(string CwlsName, int Slot, DateTimeOffset FromUtc, DateTimeOffset ToUtc);
}

internal sealed record RelayTestReceipt(
    bool Success,
    string Outcome,
    string Message,
    string? EchoText,
    DateTimeOffset? StartedAtUtc);
