using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using Pulsar.Common.Api;
using Serilog;

namespace Pulsar.AudioHost.Capture;

/// <summary>
/// Discovers running audio-producing processes (via WASAPI audio sessions) and known desktop music players
/// (QQ Music, NetEase Cloud Music, etc.), resolving root process-tree PIDs so Electron/Chromium sub-processes
/// are captured reliably.
/// </summary>
internal static class AudioProcessEnumerator
{
    private static readonly Dictionary<string, string> KnownMusicPlayers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["QQMusic"] = "QQ 音乐 (QQMusic)",
        ["cloudmusic"] = "网易云音乐 (NetEase Cloud Music)",
        ["bodian_pc"] = "波点音乐 (Bodian Music)",
        ["Kugou"] = "酷狗音乐 (Kugou)",
        ["Kuwo"] = "酷我音乐 (Kuwo)",
        ["Spotify"] = "Spotify",
        ["AppleMusic"] = "Apple Music",
        ["lx-music-desktop"] = "洛雪音乐 (LX Music)",
        ["YesPlayMusic"] = "YesPlayMusic",
        ["foobar2000"] = "foobar2000",
        ["MusicBee"] = "MusicBee",
        ["PotPlayerMini64"] = "PotPlayer",
        ["PotPlayerMini"] = "PotPlayer",
        ["vlc"] = "VLC Media Player",
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["firefox"] = "Firefox",
    };

    private static readonly HashSet<string> ExcludedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ffxiv_dx11",
        "ffxiv",
        "Pulsar.AudioHost",
        "Pulsar.TranscodeHost",
        "System",
        "Idle",
        "audiodg",
    };

    public static IReadOnlyList<AudioProcessInfo> ListAudioProcesses()
    {
        var activeAudioPids = GetActiveAudioSessionPids();
        var parentMap = BuildParentProcessMap();
        var byName = new Dictionary<string, AudioProcessInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                var pid = proc.Id;
                var name = proc.ProcessName;
                if (pid <= 4 || ExcludedProcessNames.Contains(name)) continue;

                var hasAudio = activeAudioPids.Contains(pid);
                var isKnown = KnownMusicPlayers.TryGetValue(name, out var friendly);
                if (!hasAudio && !isKnown) continue;

                var rootPid = ResolveSameNameRootPid(pid, name, parentMap);
                var displayName = friendly ?? BuildDisplayName(proc, name);

                if (byName.TryGetValue(name, out var existing))
                {
                    // Merge active audio flag and keep the root-most PID for process-tree loopback.
                    byName[name] = existing with
                    {
                        ProcessId = rootPid,
                        HasActiveAudioSession = existing.HasActiveAudioSession || hasAudio,
                    };
                }
                else
                {
                    byName[name] = new AudioProcessInfo(rootPid, name, displayName, hasAudio, isKnown);
                }
            }
            catch
            {
                // Process may exit or deny access during enumeration.
            }
            finally
            {
                proc.Dispose();
            }
        }

        return byName.Values
                     .OrderByDescending(p => p.IsKnownMusicPlayer && p.HasActiveAudioSession)
                     .ThenByDescending(p => p.IsKnownMusicPlayer)
                     .ThenByDescending(p => p.HasActiveAudioSession)
                     .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                     .ToList();
    }

    public static int? ResolveProcessIdByName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        var clean = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? processName[..^4]
                        : processName;

        var parentMap = BuildParentProcessMap();
        var procs = Process.GetProcessesByName(clean);
        try
        {
            if (procs.Length == 0) return null;
            return ResolveSameNameRootPid(procs[0].Id, clean, parentMap);
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
    }

    private static string BuildDisplayName(Process proc, string name)
    {
        try
        {
            var title = proc.MainWindowTitle;
            if (!string.IsNullOrWhiteSpace(title))
            {
                if (title.Length > 40) title = title[..40] + "...";
                return $"{name} ({title})";
            }
        }
        catch
        {
            // ignore
        }

        return name;
    }

    private static HashSet<int> GetActiveAudioSessionPids()
    {
        var pids = new HashSet<int>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        try
                        {
                            var session = sessions[i];
                            if (session.State != AudioSessionState.AudioSessionStateActive) continue;
                            var pid = (int)session.GetProcessID;
                            if (pid > 0) pids.Add(pid);
                        }
                        catch
                        {
                            // ignore individual session errors
                        }
                    }
                }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to enumerate WASAPI audio sessions");
        }

        return pids;
    }

    /// <summary>
    /// Walks up the parent chain while the parent shares the same executable name, returning the root PID
    /// so PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE captures all child audio workers.
    /// </summary>
    private static int ResolveSameNameRootPid(
        int pid, string processName, Dictionary<int, (int ParentPid, string Name)> parentMap)
    {
        var current = pid;
        var visited = new HashSet<int> { current };
        while (parentMap.TryGetValue(current, out var info) &&
               info.ParentPid > 4 &&
               parentMap.TryGetValue(info.ParentPid, out var parentInfo) &&
               string.Equals(parentInfo.Name, processName, StringComparison.OrdinalIgnoreCase) &&
               visited.Add(info.ParentPid))
        {
            current = info.ParentPid;
        }

        return current;
    }

    private static Dictionary<int, (int ParentPid, string Name)> BuildParentProcessMap()
    {
        var map = new Dictionary<int, (int, string)>();
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return map;

        try
        {
            var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32First(snapshot, ref entry)) return map;
            do
            {
                var exeName = Path.GetFileNameWithoutExtension(entry.szExeFile);
                map[(int)entry.th32ProcessID] = ((int)entry.th32ParentProcessID, exeName);
            } while (Process32Next(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return map;
    }

    private const uint Th32csSnapProcess = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
