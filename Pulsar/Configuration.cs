using Dalamud.Configuration;
using Pulsar.Broadcast;
using Pulsar.Broadcast.LiveCapture;
using Pulsar.Common.Api;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Pulsar.Broadcast.Beefweb;

namespace Pulsar;

// Saved in config by number: append new values, never renumber.
public enum ListeningBarMode
{
    WhileAnyonePlaying = 0, // a broadcaster is nearby, whether or not you're listening to them
    WhileListening = 1,
    Never = 2,
    Always = 3,
}

public enum BroadcastBarMode
{
    WhileBroadcasting, // on air, or the player has a track playing or paused
    Always,
    Never,
}

public enum UiThemePreset
{
    ObsidianJade = 0,
    NoirGold = 1,
    MidnightCyan = 2,
    VelvetSakura = 3,
    NebulaViolet = 4,
    StudioMono = 5,
    FollowDalamud = 6,
}

public enum ControlBarStyle
{
    SleekPill = 0,
    MiniPlayer = 1,
    UltraCompact = 2,
    AccentGlow = 3,
}

public enum OverheadLyricColorPreset
{
    WarmGold = 0,
    SkyCyan = 1,
    SakuraPink = 2,
    MintGreen = 3,
    VioletGlow = 4,
    PureWhite = 5,
    Custom = 6,
}

public enum OverheadLyricLayout
{
    Overhead = 0,
    SideBoth = 1,
    SideRight = 2,
    SideLeft = 3,
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    public UiLanguage Language { get; set; } = UiLanguage.Auto;
    public UiThemePreset UiTheme { get; set; } = UiThemePreset.ObsidianJade;
    public bool EnableSeasonalTheme { get; set; } = true;
    public int LastSeasonalGreetingYear { get; set; } = 0;
    public ControlBarStyle ControlBarStyle { get; set; } = ControlBarStyle.SleekPill;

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
    public bool HideControlBarsInGpose { get; set; } = true;

    public bool MuteGameBgmWhileListening { get; set; } = true;
    // Includes private playback through the broadcast tab's local monitor.
    public bool MuteGameBgmWhileBroadcasting { get; set; } = true;

    // Note: nearby-broadcaster only sends one notification, even if multiple conditions are met
    public bool ShowCornerNotifications { get; set; } = true;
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
    public string LiveRoomSalt { get; set; } = "";
    // Legacy fields kept for backwards-compatible config deserialization; rooms are auto-derived from LiveRoomSalt + local character hash.
    public string LiveRoomId { get; set; } = "";
    public string LiveRoomKey { get; set; } = "";
    public string LiveDirectPublicUrl { get; set; } = "";
    public int LiveDirectListenPort { get; set; } = 17890;
    public int LiveBitrateKbps { get; set; } = 256;
    public bool LiveAutoGainEnabled { get; set; } = false;

    // Outbound live WebSocket proxy (applies to both broadcaster publish and listener subscribe).
    public LiveProxyMode LiveProxyMode { get; set; } = LiveProxyMode.System;
    public string LiveProxyUrl { get; set; } = "";
    public string LiveProxyUsername { get; set; } = "";
    public string LiveProxyPassword { get; set; } = "";

    // Live Lyrics & Overhead 3D Projection
    public bool LiveLyricsEnabled { get; set; } = true;
    public int LiveLyricOffsetMs { get; set; } = 0;
    public bool ShowOverheadLyrics { get; set; } = true;
    public bool ShowOwnOverheadLyrics { get; set; } = true;
    public bool OverheadLyricsHideWhenPaused { get; set; } = true;
    public bool HideOverheadLyricsInGpose { get; set; } = true;
    public bool OverheadLyricsKaraokeEnabled { get; set; } = true;
    public OverheadLyricColorPreset OverheadLyricsColorPreset { get; set; } = OverheadLyricColorPreset.WarmGold;
    public System.Numerics.Vector3 OverheadLyricsHighlightColor { get; set; } = new(1.00f, 0.886f, 0.439f);
    public System.Numerics.Vector3 OverheadLyricsUnhighlightColor { get; set; } = new(0.847f, 0.863f, 0.902f);
    public System.Numerics.Vector3 OverheadLyricsTranslationColor { get; set; } = new(0.749f, 0.851f, 1.00f);
    public bool OverheadLyricsShowTranslation { get; set; } = true;
    public bool OverheadLyricsShowTrackWhenIdle { get; set; } = true;
    public bool OverheadLyricsShowBackground { get; set; } = true;
    public OverheadLyricLayout OverheadLyricsLayout { get; set; } = OverheadLyricLayout.Overhead;
    public float OverheadLyricsScreenOffsetY { get; set; } = 56f;
    public float OverheadLyricsSideOffsetX { get; set; } = 90f;
    public float OverheadLyricsSideOffsetY { get; set; } = 0f;
    public float OverheadLyricsHeightOffset { get; set; } = 2.35f;
    public float OverheadLyricsFontScale { get; set; } = 1.15f;
    public float OverheadLyricsMaxDistance { get; set; } = 35f;
    public float OverheadLyricsOpacity { get; set; } = 0.95f;

    public LiveProxyConfig BuildLiveProxyConfig() =>
        new(
            LiveProxyMode,
            string.IsNullOrWhiteSpace(LiveProxyUrl) ? null : LiveProxyUrl.Trim(),
            string.IsNullOrWhiteSpace(LiveProxyUsername) ? null : LiveProxyUsername.Trim(),
            string.IsNullOrEmpty(LiveProxyPassword) ? null : LiveProxyPassword);

    public string EnsureLiveRoomSalt()
    {
        if (!string.IsNullOrWhiteSpace(LiveRoomSalt))
            return LiveRoomSalt;

        LiveRoomSalt = Guid.NewGuid().ToString("N")[..16];
        if (Plugin.PluginInterface is not null)
            Save();
        return LiveRoomSalt;
    }

    /// <summary>
    /// Deterministically derives an opaque relay room ID and publish key from a local random salt
    /// and an optional character identity via SHA-256. No plaintext identity ever leaves the client.
    /// </summary>
    public static (string RoomId, string RoomKey) DeriveAutoRoomCredentials(
        string salt, string? characterIdentity, int conflictNonce = 0)
    {
        var effectiveSalt = string.IsNullOrWhiteSpace(salt) ? "fallback" : salt.Trim();
        var scope = string.IsNullOrWhiteSpace(characterIdentity)
                        ? $"machine:{Environment.MachineName}"
                        : characterIdentity.Trim();
        var roomHash = SHA256.HashData(Encoding.UTF8.GetBytes($"pulsar-room-v1:{effectiveSalt}:{scope}:{conflictNonce}"));
        var keyHash = SHA256.HashData(Encoding.UTF8.GetBytes($"pulsar-key-v1:{effectiveSalt}:{scope}:{conflictNonce}"));
        return (
            Convert.ToHexString(roomHash)[..10].ToLowerInvariant(),
            Convert.ToHexString(keyHash)[..16].ToLowerInvariant()
        );
    }

    public LiveCaptureSettings BuildLiveCaptureSettings()
    {
        var salt = EnsureLiveRoomSalt();
        var (roomId, roomKey) = DeriveAutoRoomCredentials(salt, null, 0);
        return new LiveCaptureSettings(
            LiveTargetMode,
            LiveTargetProcessName,
            LiveTransportMode,
            LiveRelayBaseUrl,
            string.IsNullOrWhiteSpace(LiveRelayToken) ? null : LiveRelayToken,
            roomId,
            roomKey,
            LiveDirectPublicUrl,
            LiveDirectListenPort,
            LiveBitrateKbps,
            BuildLiveProxyConfig(),
            LiveLyricsEnabled,
            LiveLyricOffsetMs,
            RoomSalt: salt,
            EnableAutoGain: LiveAutoGainEnabled);
    }

    // The below exists just to make saving less cumbersome
    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
