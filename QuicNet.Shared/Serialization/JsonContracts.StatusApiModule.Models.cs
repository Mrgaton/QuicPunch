// Named JSON messages preserve the existing property names and constructor order.
#nullable enable
namespace QuicNet.Serialization;

internal sealed record StatusApiModuleMessage1(string peerId, string peerName, string protocolId, string protocolName, string transportType, object? telemetry, string sampleTime);
internal sealed record AvailablePeerStatus(string id, string canonicalId, string name, string? savedName, string? peerName, global::System.Nullable<double> ping, bool hasPing, string? pingSource, bool isQuicConnected, global::System.Nullable<bool> vpnCanStart, string? lastConnectionError, global::System.Nullable<global::System.DateTime> lastConnectionAttemptUtc, string connectionState, string quicEndpoint, int unresponsiveSeconds, string endpoint, string[] addresses, ushort[] ports, string portMode, string networkType, bool isTor, string onionAddress, string certHash, string nostrPubKey, bool canSendOffline, bool isTrusted, bool isSaved, bool autoConnectOnStartup, string[] automaticPermissions, string profile, int lastSeenSecondsAgo, object? telemetry)
{
    public string? activeTransport { get; init; }
    public bool connectionPaused { get; init; }
    public bool identityVerified { get; init; }
    public bool reviewEligible { get; init; }
    public global::QuicNet.Networking.PeerLocation? location { get; init; }
    public global::System.DateTime? discoveryAvailableUntilUtc { get; init; }
    public global::System.DateTime? lastConnectedUtc { get; init; }
    public global::System.DateTime? lastUsedUtc { get; init; }
    public string? lastKnownIp { get; init; }
    public long usageCount { get; init; }
    public bool locationIsHistorical { get; init; }
}
internal sealed record SavedPeerStatus(string id, string canonicalId, string name, string certHash, string nostrPubKey, bool canSendOffline, bool autoConnect, string[] automaticPermissions, string profile, string onionAddress, string[] addresses, ushort[] ports, string portMode, string networkType) { public bool needsNewInvitation { get; init; } public bool connectionPaused { get; init; } public bool continuousWanSearch { get; init; } public bool lockEndpoints { get; init; } public bool isTrusted { get; init; } public global::QuicNet.Networking.PeerLocation? location { get; init; } public global::System.DateTime? discoveryAvailableUntilUtc { get; init; } public global::System.DateTime? lastConnectedUtc { get; init; } public global::System.DateTime? lastUsedUtc { get; init; } public string? lastKnownIp { get; init; } public long usageCount { get; init; } public bool locationIsHistorical { get; init; } }
internal sealed record StatusApiModuleMessage4(string peerId, string msgId, string sender, string message, string time, bool isMe, bool isConfirmed, global::System.Nullable<long> expiresAtUnixMs) { public long timestampMs { get; init; } public string deliveryState { get; init; } = "sent"; public bool isRead { get; init; } }
internal sealed record StatusApiModuleMessage5(string peerId, string peerName, string text, string time, bool isMe);
internal sealed record StatusApiModuleMessage6(string requestId, string peerId, string peerName, string protocolId, string protocolName, bool notify = true);
internal sealed record StatusApiModuleMessage7(string id, string sessionId, string canonicalId, string peerId, string certHash, string peerName, string[] addresses, ushort[] ports, string portMode, string startTime)
{
    public int probeRounds { get; init; }
}
internal sealed record VerifiedContact(string id, string certHash, string canonicalId, string name, bool isTor, bool isTrusted);
internal sealed record StatusApiModuleMessage8(bool enabled, bool desiredEnabled, bool running, int connectedRelays, int relayCount, global::QuicNet.Serialization.StatusApiModuleMessage9 wan, global::QuicNet.Serialization.StatusApiModuleMessage9 tor);
internal sealed record StatusApiModuleMessage9(bool enabled, bool desiredEnabled, bool running, int connectedRelays, int relayCount, bool serviceRunning, bool serviceDesiredEnabled) { public global::System.DateTime? lastAnnouncedUtc { get; init; } public global::System.DateTime? lastAcknowledgedUtc { get; init; } }
internal sealed record StatusApiModuleMessage10(bool desiredEnabled, bool isStarted, int port, string lastError);
internal sealed record StatusApiModuleMessage11(bool desiredEnabled, bool isStarted, string onionAddress, int bootstrapProgress, string bootstrapStatus, string activeTransport, string transportMode, int virtualPort, int socksPort, string lastError)
{
    public bool bridgesAvailable { get; init; } = true;
}
internal sealed record StatusApiModuleMessage12(bool desiredEnabled, bool active, string adapterName, string adapterStatus, string lastError, bool isAdmin, bool requiresAdmin, bool autoAssign, string addressMode, string localIp, string subnetMask, int mtu, global::System.Collections.Generic.List<object> activePeers, long totalRxPackets, long totalTxPackets, long totalRxBytes, long totalTxBytes);
internal sealed record StatusApiModuleMessage13(bool desiredEnabled, string vpnMode, long vpnRevision, string? vpnConfigurationError, object? orchestration, bool canStartWithoutElevation, bool active, string adapterName, string adapterStatus, string lastError, bool isAdmin, bool requiresAdmin, bool autoAssign, string addressMode, string localIp, string subnetMask, int mtu, global::System.Collections.Generic.List<object> activePeers, long totalRxPackets, long totalTxPackets, long totalRxBytes, long totalTxBytes);
internal sealed record StatusApiModuleMessage14(global::QuicNet.Serialization.StatusApiModuleMessage15 chat, global::QuicNet.Serialization.StatusApiModuleMessage15 voice, global::QuicNet.Serialization.StatusApiModuleMessage15 lan, global::QuicNet.Serialization.StatusApiModuleMessage15 clipboard);
internal sealed record StatusApiModuleMessage15(int active, string protocolId);
internal sealed record StatusApiModuleMessage16(string address, int port, string endpoint, int hits);
internal sealed record StatusApiModuleMessage17(string[] publicAddresses, object[] exactMappings, ushort[] ports, string portMode, string[] localAddresses, int serverCount, string networkType);
internal sealed record DiscoveredPeerStatus(string id, string canonicalId, string name, string discoveredName, string? savedName, bool isSaved, bool endpointChanged, bool autoConnect, string token, string certHash, string nostrPubKey, string[]? addresses, string onionAddress, ushort[] ports, string portMode, string networkType, bool isTor, string source, bool isCertVerified, string? certPublicKey, string discoveredAt, int lastSeenSecondsAgo) { public global::QuicNet.Networking.PeerLocation? location { get; init; } public global::System.DateTime? discoveryAvailableUntilUtc { get; init; } }
internal sealed record WebUiStatusSnapshot(
    global::QuicNet.Serialization.StatusApiModuleMessage20 node,
    global::QuicNet.Serialization.StatusApiModuleMessage17 stun,
    global::QuicNet.Settings.AppPreferences preferences,
    global::QuicNet.Serialization.StatusApiModuleMessage8 discovery,
    global::QuicNet.Serialization.StatusApiModuleMessage21 mailbox,
    global::QuicNet.Serialization.StatusApiModuleMessage10 wan,
    global::QuicNet.Serialization.StatusApiModuleMessage11 tor,
    object lan,
    global::QuicNet.Serialization.StatusApiModuleMessage14 apps,
    global::System.Collections.Generic.List<global::QuicNet.Serialization.AvailablePeerStatus> peers,
    [property: global::System.Text.Json.Serialization.JsonIgnore(Condition = global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    global::System.Collections.Generic.List<global::QuicNet.Serialization.AvailablePeerStatus>? connectedPeers,
    global::System.Collections.Generic.List<global::QuicNet.Serialization.DiscoveredPeerStatus> discoveredPeers,
    global::System.Collections.Generic.List<global::QuicNet.Serialization.SavedPeerStatus> savedPeers,
    object[] chatMessages,
    global::QuicNet.Serialization.StatusApiModuleMessage22 chatTransport,
    global::System.Collections.Generic.IReadOnlyDictionary<string, int> disappearingMessages,
    object[] clipboardItems,
    global::System.Collections.Generic.List<global::QuicNet.Serialization.StatusApiModuleMessage6> pendingPetitions,
    global::System.Collections.Generic.List<global::QuicNet.Serialization.StatusApiModuleMessage7> activeInterrogations,
    global::QuicNet.Serialization.StatusApiModuleMessage23[] notifications,
    global::System.Collections.Generic.List<string> logs,
    int trustedPeerCount,
    int untrustedPeerCount,
    global::System.Collections.Generic.List<global::QuicNet.Serialization.StatusApiModuleMessage1> quicTelemetry,
    [property: global::System.Text.Json.Serialization.JsonIgnore(Condition = global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    global::System.Collections.Generic.List<global::QuicNet.Serialization.StatusApiModuleMessage1>? quicSessions,
    string nodeName,
    string nodeId,
    string token,
    string wanToken,
    string torToken,
    string quickUri,
    int listenerPort,
    [property: global::System.Text.Json.Serialization.JsonIgnore(Condition = global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    global::System.Collections.Generic.List<global::QuicNet.Serialization.AvailablePeerStatus>? availablePeers,
    global::QuicNet.Serialization.StatusApiModuleMessage8 peerDiscovery,
    global::QuicNet.Serialization.StatusApiModuleMessage10 wanStatus,
    object lanStatus,
    global::QuicNet.Serialization.StatusApiModuleMessage11 torStatus,
    global::System.Collections.Generic.List<global::QuicNet.Serialization.StatusApiModuleMessage24> activeChats,
    global::System.Collections.Generic.List<global::QuicNet.Serialization.StatusApiModuleMessage24> activeVoiceCalls,
    global::System.Collections.Generic.List<global::QuicNet.Serialization.StatusApiModuleMessage25> registeredProtocols)
{
    public VerifiedContact[] verifiedContacts { get; init; } = [];
    public global::QuicPunch.MobilityStatus? mobility { get; init; }
    public global::QuicNet.Networking.ConnectionModeTransition? connectionMode { get; init; }
    public global::QuicNet.Notifications.LocalNetworkPermissionStatus? localNetworkPermission { get; init; }
    public global::QuicNet.Networking.DirectNetworkStatus? directNetwork { get; init; }
    public global::QuicNet.Presence.UserPresence? presence { get; init; }
    public global::System.Collections.Generic.Dictionary<string, global::QuicPunch.Multiplexer.QuicPeerMultiplexer.UserPresence> peerPresence { get; init; } = new();
    public global::QuicNet.Networking.GeolocationStatus? geolocation { get; init; }
    public global::System.Collections.Generic.Dictionary<string, string> avatars { get; init; } = new();
    public global::System.Collections.Generic.Dictionary<string, string> torAvatars { get; init; } = new();
    public global::System.Collections.Generic.IReadOnlyDictionary<string, long> chatActivity { get; init; } = new global::System.Collections.Generic.Dictionary<string, long>();
    public long chatRetentionRevision { get; init; }
}
internal sealed record StatusApiModuleMessage20(string name, string id, string canonicalId, string certHash, string torCertHash, string torName, int listenerPort, ushort[] ports, string portMode, string networkType, string wanToken, string torToken, string quickUri, string[] endpoints)
{
    public string torId { get; init; } = "";
    public string torProfileName { get; init; } = "";
}
internal sealed record StatusApiModuleMessage21(bool running, int connectedRelays, string publicKey);
internal sealed record StatusApiModuleMessage22(bool nostrEnabled);
internal sealed record StatusApiModuleMessage23(string id, string type, string message, string time, DateTime timestamp);
internal sealed record StatusApiModuleMessage24(string peerId, string peerName);
internal sealed record StatusApiModuleMessage25(string id, string name);
internal sealed record StatusApiModuleMessage26(double rttMs, double minRttMs, double maxRttMs, double rttVarianceMs, ushort pathMtu, ulong sendTotalPackets, ulong sendRetransmittablePackets, ulong sendSuspectedLostPackets, ulong sendSpuriousLostPackets, ulong sendTotalBytes, ulong sendTotalStreamBytes, uint sendCongestionCount, uint sendPersistentCongestionCount, uint sendEcnCongestionCount, uint sendCongestionWindow, ulong recvTotalPackets, ulong recvReorderedPackets, ulong recvDroppedPackets, ulong recvDuplicatePackets, ulong recvTotalBytes, ulong recvTotalStreamBytes, ulong recvDecryptionFailures, ulong recvValidAckFrames, uint keyUpdateCount, uint destCidUpdateCount, byte handshakeHopLimitTtl, double handshakeDurationMs, uint handshakeClientFlight1Bytes, uint handshakeServerFlight1Bytes, uint handshakeClientFlight2Bytes, string congestionAlgorithm, string nativeLocalEndpoint, string nativeRemoteEndpoint, string cipherSuite, uint negotiatedTlsGroup, string negotiatedTlsGroupName, bool isPostQuantum, string alpn, string sslProtocol, string targetHostName, double packetLossRatio, double packetLossPercentage, string timestamp)
{
    public bool? xdpRequested { get; init; }
    public bool? ecnEnabled { get; init; }
    public bool? ecnCapable { get; init; }
    public bool? pacingEnabled { get; init; }
    public bool? greaseBitNegotiated { get; init; }
    public bool? encryptionOffloaded { get; init; }
    public string? correlationId { get; init; }
}
internal sealed record StatusApiModuleMessage27(string peerId, string peerName, string endpoint, object? telemetry);
internal sealed record StatusApiModuleMessage28(bool success, string timestamp, int sessionCount, global::System.Collections.Generic.List<global::QuicNet.Serialization.StatusApiModuleMessage1> sessions, global::System.Collections.Generic.List<global::QuicNet.Serialization.StatusApiModuleMessage27> peers)
{
    public global::QuicPunch.MobilityStatus? mobility { get; init; }
}
internal sealed record StatusApiModuleMessage29(bool success, string error);
internal sealed record StatusApiModuleMessage30(bool success, string algorithm, string peerId, string protocolId);
