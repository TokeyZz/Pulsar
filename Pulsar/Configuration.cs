using Dalamud.Configuration;
using Pulsar.Broadcast;
using Pulsar.Broadcast.LiveCapture;
using Pulsar.Common.Api;
using System;
using System.Collections.Generic;
using Pulsar.Broadcast.Beefweb;

namespace Pulsar;

public enum ListeningBarMode
{
    WhileAnyonePlaying, // a broadcaster is nearby, whether or not you're listening to them
    WhileListening,
    Never,
}

public enum BroadcastBarMode
{
    WhileBroadcasting, // on air, or the player has a track playing or paused
    Always,
    Never,
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    public UiLanguage Language { get; set; } = UiLanguage.Auto;

    public bool DebugMode { get; set; } = false;
    public bool DebugLoopbackEnabled { get; set; } = false;

    // Broadcast (DJ) side: the local monitor/player output volume.
    public float MonitorVolume { get; set; } = 0.5f;

    // Listening (receiver) side volumes.
    public float ListeningMasterVolume { get; set; } = 0.5f;

    // Map of character names -> volumes.
    public Dictionary<string, float> ListeningPairVolumes { get; set; } = [];

    // When nothing is explicitly pinned, auto-play whoever nearby is broadcasting.
    public bool ListeningAutoPlay { get; set; } = true;

    // Control bar visibility settings
    public ListeningBarMode ListeningBarVisibility { get; set; } = ListeningBarMode.WhileAnyonePlaying;
    public BroadcastBarMode BroadcastBarVisibility { get; set; } = BroadcastBarMode.WhileBroadcasting;
    public bool LockControlBars { get; set; } = false;
    public float ControlBarOpacity { get; set; } = 1f;
    public bool ControlBarOpaqueOnHover { get; set; } = false;

    public bool MuteGameBgmWhileListening { get; set; } = true;
    // Includes private playback through the broadcast tab's local monitor.
    public bool MuteGameBgmWhileBroadcasting { get; set; } = true;

    // Note: nearby-broadcaster only sends one notification, even if multiple conditions are met
    public bool NotifyNearbyBroadcaster { get; set; } = true;
    public bool NotifyNearbyBroadcasterAutoPlayOff { get; set; } = true;
    public bool NotifyNearbyBroadcasterWhileBroadcasting { get; set; } = false;
    public bool NotifyMutedPlayback { get; set; } = true;
    public bool NotifyListeningTrackChanged { get; set; } = false;
    public bool NotifyUnsyncableBroadcast { get; set; } = true;

    // Broadcast (DJ) side: the selected source. Default to LiveCapture for Pulsar(EXTRA).
    public BroadcastMode BroadcastMode { get; set; } = BroadcastMode.LiveCapture;

    // Broadcast (DJ) side: persisted folders to broadcast from.
    public List<string> BroadcastFolders { get; set; } = [];

    // Broadcast (DJ) side: the directory *name* of the last-selected Penumbra mod
    public string? BroadcastMod { get; set; } = null;

    // Broadcast (DJ) side: the selected inferred group for BroadcastMod. null means All Files.
    public string? BroadcastModGroup { get; set; } = null;

    // Broadcast (DJ) side: beefweb source. Host isn't configurable, since we need to sync files...
    public int BeefwebPort { get; set; } = 8880;
    public string? BeefwebUsername { get; set; } = null;
    public string? BeefwebPassword { get; set; } = null;
    public BeefwebTransport BeefwebTransport { get; set; } = BeefwebTransport.Sse;

    // Broadcast (DJ) side: Live app capture (QQ Music / NetEase Cloud Music / any Windows process).
    public LiveTargetMode LiveTargetMode { get; set; } = LiveTargetMode.AutoMusicPlayer;
    public string LiveTargetProcessName { get; set; } = "QQMusic";
    public LiveTransportMode LiveTransportMode { get; set; } = LiveTransportMode.Relay;
    public string LiveRelayBaseUrl { get; set; } = "";
    public string LiveRelayToken { get; set; } = "";
    public string LiveRoomId { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string LiveRoomKey { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string LiveDirectPublicUrl { get; set; } = "";
    public int LiveDirectListenPort { get; set; } = 17890;
    public int LiveBitrateKbps { get; set; } = 128;

    // Outbound live WebSocket proxy (applies to both broadcaster publish and listener subscribe).
    public LiveProxyMode LiveProxyMode { get; set; } = LiveProxyMode.System;
    public string LiveProxyUrl { get; set; } = "";
    public string LiveProxyUsername { get; set; } = "";
    public string LiveProxyPassword { get; set; } = "";

    public LiveProxyConfig BuildLiveProxyConfig() =>
        new(
            LiveProxyMode,
            string.IsNullOrWhiteSpace(LiveProxyUrl) ? null : LiveProxyUrl.Trim(),
            string.IsNullOrWhiteSpace(LiveProxyUsername) ? null : LiveProxyUsername.Trim(),
            string.IsNullOrEmpty(LiveProxyPassword) ? null : LiveProxyPassword);

    public LiveCaptureSettings BuildLiveCaptureSettings()
    {
        if (string.IsNullOrWhiteSpace(LiveRoomId)) LiveRoomId = Guid.NewGuid().ToString("N")[..8];
        if (string.IsNullOrWhiteSpace(LiveRoomKey)) LiveRoomKey = Guid.NewGuid().ToString("N")[..12];
        return new LiveCaptureSettings(
            LiveTargetMode,
            LiveTargetProcessName,
            LiveTransportMode,
            LiveRelayBaseUrl,
            string.IsNullOrWhiteSpace(LiveRelayToken) ? null : LiveRelayToken,
            LiveRoomId,
            LiveRoomKey,
            LiveDirectPublicUrl,
            LiveDirectListenPort,
            LiveBitrateKbps,
            BuildLiveProxyConfig());
    }

    // The below exists just to make saving less cumbersome
    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
