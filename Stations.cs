using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using TLDRevamp.Multiplayer;
using UnityEngine;

namespace CustomRadio
{
    internal sealed class StationTrack
    {
        public string Id;
        public string Title;
        public double DurationSeconds;
    }

    internal sealed class StationDef
    {
        public string Name;
        public bool IsAM;
        public float Frequency;
        public float Tolerance;
        public string Url;
        public bool IsYouTube;
        public bool IsPlaylist;
        public bool IsLocal;

        // YouTube metadata
        public bool MetaResolved;
        public bool MetaResolving;
        public string MetaError;
        public double MetaRetryAt;
        public Task<List<StationTrack>> MetaTask;
        public List<StationTrack> Tracks = new List<StationTrack>();

        // Shared playback clock (track + offset into the track)
        public bool ClockReady;
        public int TrackIndex;
        public string TrackId = "";
        public double PositionSeconds;
        public double LastAdvanceRealtime;
        public bool Dirty;
        public bool HasPersistedState;

        // Sync bookkeeping
        public double LocalTunedUntil;
        public double ActiveUntil;
        public double LastBroadcastRealtime;
        public double LastTuneSendRealtime;
        public bool HasPendingHostState;
        public string PendingHostTrackId;
        public int PendingHostIndex;
        public double PendingHostPosition;
        public bool HasPendingAdoptFromClient;
        public string AdoptTrackId;
        public double AdoptPosition;
    }

    internal static class StationRegistry
    {
        public const string ModId = "com.tld.customradio";
        public const string ModName = "Custom Radio";
        public static Dictionary<string, StationDef> Stations = new Dictionary<string, StationDef>(StringComparer.OrdinalIgnoreCase);
        public static List<StationDef> Ordered = new List<StationDef>();
        private static readonly Dictionary<string, StationDef> localStations = new Dictionary<string, StationDef>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<StationDef> localOrdered = new List<StationDef>();
        private static bool hostStationOverlayActive;
        private static ConfigEntry<bool> SyncStationsFromHost;
        private static float defaultToleranceValue = 10f;

        private static ModInfo mpMod;
        private static double nextSaveRealtime;
        private static bool quittingHooked;

        // Host -> client station definition sync (once per join)
        private static bool stationSyncComplete;
        private static double nextStationRequestRealtime;
        private static int stationRequestRetries;
        private static uint stationSyncSeq;
        private static int stationSyncChunkCount;
        private static string[] stationSyncChunks;
        private static int stationSyncReceived;
        private static uint stationBroadcastSeq;
        private static double nextStationSnapshotRealtime = -1;
        private static double nextStationFollowupRealtime = -1;
        private static double nextStateSnapshotRealtime = -1;
        private static double nextStateFollowupRealtime = -1;

        private sealed class PendingRemoteState
        {
            public string TrackId;
            public int TrackIndex;
            public double Position;
            public double SentSessionTime;
        }
        private static readonly Dictionary<string, PendingRemoteState> pendingRemoteStates =
            new Dictionary<string, PendingRemoteState>(StringComparer.OrdinalIgnoreCase);

        private sealed class OutStationChunk
        {
            public uint Seq;
            public int Index;
            public int Total;
            public string Chunk;
        }
        private static readonly Queue<OutStationChunk> outStationChunks = new Queue<OutStationChunk>();
        private static double nextStationChunkRealtime;
        private static float nextStationRequestReplyRealtime;

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static bool IsValidEventStationName(string name)
        {
            return !string.IsNullOrEmpty(name) && name.Length <= 64 && !HasControlChars(name);
        }

        private static bool IsValidEventTrackId(string trackId)
        {
            return string.IsNullOrEmpty(trackId) || (trackId.Length <= 128 && !HasControlChars(trackId));
        }

        private sealed class StationWireDto
        {
            public string n { get; set; }
            public bool am { get; set; }
            public float f { get; set; }
            public float t { get; set; }
            public string u { get; set; }
        }

        private sealed class SavedTrackDto
        {
            public string id { get; set; }
            public string title { get; set; }
            public double duration { get; set; }
        }

        private sealed class SavedStationDto
        {
            public int trackIndex { get; set; }
            public string trackId { get; set; }
            public double position { get; set; }
            public List<SavedTrackDto> tracks { get; set; }
        }

        private static string StateFilePath
        {
            get { return Path.Combine(Paths.ConfigPath, "CustomRadioPlayback.json"); }
        }

        internal static void Initialize(ConfigFile config, string version)
        {
            localStations.Clear();
            localOrdered.Clear();
            Stations = localStations;
            Ordered = localOrdered;
            hostStationOverlayActive = false;
            ResetStationSyncState();

            const string stationDesc = "One station per line: <name> = AM/FM <frequency> | <url> [| tolerance]. URL can be an Ogg Vorbis/Opus/MP3/AAC stream, .m3u playlist, local .ogg file, YouTube video, or YouTube playlist.";
            const string kohinaDefault = "AM 1000 | https://kohina.duckdns.org/playlist_https.m3u";

            // BepInEx only knows about keys that have been bound, so scan the config file
            // itself for user-added [Stations] keys and bind them all.
            string configPath = config.ConfigFilePath;
            Dictionary<string, string> stationFileKeys = ReadSectionValues(configPath, "Stations");
            if (stationFileKeys.Count == 0)
            {
                string defaultLine = kohinaDefault;
                Dictionary<string, string> oldStream = ReadSectionValues(configPath, "Stream");
                Dictionary<string, string> oldStation = ReadSectionValues(configPath, "Station");
                string oldUrl;
                string oldBand;
                string oldFreq;
                string oldTol;
                oldStream.TryGetValue("SourceUrl", out oldUrl);
                oldStation.TryGetValue("IsAM", out oldBand);
                oldStation.TryGetValue("Frequency", out oldFreq);
                oldStation.TryGetValue("Tolerance", out oldTol);
                if (!string.IsNullOrEmpty(oldUrl) && oldUrl.Trim() != "https://kohina.duckdns.org/playlist_https.m3u")
                {
                    bool am = !string.Equals(oldBand, "false", StringComparison.OrdinalIgnoreCase);
                    string freq = string.IsNullOrEmpty(oldFreq) ? "1000" : oldFreq;
                    string line = (am ? "AM " : "FM ") + freq + " | " + oldUrl.Trim();
                    if (!string.IsNullOrEmpty(oldTol)) line += " | " + oldTol.Trim();
                    defaultLine = line;
                }
                config.Bind("Stations", "Kohina", defaultLine, stationDesc);
            }
            else
            {
                foreach (string key in stationFileKeys.Keys)
                {
                    string defaultForStation = string.Equals(key, "Kohina", StringComparison.OrdinalIgnoreCase) ? kohinaDefault : kohinaDefault;
                    config.Bind("Stations", key, defaultForStation, stationDesc);
                }
            }

            float defaultTolerance = config.Bind("Tuning", "DefaultTolerance", 10f,
                "Default tuning tolerance around a station's frequency, in kHz/MHz.").Value;
            if (defaultTolerance <= 0.01f) defaultTolerance = 10f;
            defaultToleranceValue = defaultTolerance;

            SyncStationsFromHost = config.Bind("Sync", "SyncStationsFromHost", true,
                "When true, clients ask the host for the host's station definitions once when joining a multiplayer session and use them in memory for that session. Local config files are never modified; local stations are restored when the session ends. Set false on the host to refuse sharing, or on a client to always use its own local stations.");

            foreach (ConfigDefinition def in config.Keys)
            {
                if (!string.Equals(def.Section, "Stations", StringComparison.OrdinalIgnoreCase)) continue;
                ConfigEntryBase raw = config[def];
                ConfigEntry<string> entry = raw as ConfigEntry<string>;
                if (entry == null) continue;
                string name = def.Key;
                StationDef st = ParseStation(name, entry.Value, defaultTolerance);
                if (st == null) continue;
                if (localStations.ContainsKey(name))
                {
                    CustomRadioPlugin.Log.LogWarning($"Station '{name}' is defined more than once; ignoring the duplicate.");
                    continue;
                }
                localStations[name] = st;
                localOrdered.Add(st);
            }

            foreach (StationDef s in localOrdered)
            {
                if (s.IsYouTube && !s.IsPlaylist)
                {
                    // Single video URL: metadata will be resolved lazily.
                }
            }

            LoadState();
            RegisterMultiplayer();
            if (!quittingHooked)
            {
                quittingHooked = true;
                Application.quitting += delegate
                {
                    ClearHostStationOverlay();
                    SaveState();
                };
            }
            CustomRadioPlugin.Log.LogInfo($"Stations loaded: {localOrdered.Count} ({string.Join(", ", localOrdered.ConvertAll(s => s.Name + " " + (s.IsAM ? "AM" : "FM") + " " + s.Frequency.ToString("0.###", CultureInfo.InvariantCulture)).ToArray())})");
        }

        private static Dictionary<string, string> ReadSectionValues(string path, string sectionName)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return result;
            try
            {
                string current = null;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    if (line.StartsWith("["))
                    {
                        int end = line.IndexOf(']');
                        if (end > 1) current = line.Substring(1, end - 1).Trim();
                        continue;
                    }
                    if (current == null || !string.Equals(current, sectionName, StringComparison.OrdinalIgnoreCase)) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    if (value.Length >= 2 && ((value[0] == '"' && value[value.Length - 1] == '"') || (value[0] == '\'' && value[value.Length - 1] == '\'')))
                    {
                        value = value.Substring(1, value.Length - 2);
                    }
                    result[key] = value;
                }
            }
            catch { }
            return result;
        }

        private static string GetStringIfPresent(ConfigFile config, string section, string key)
        {
            foreach (ConfigDefinition def in config.Keys)
            {
                if (string.Equals(def.Section, section, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(def.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    ConfigEntryBase b = config[def];
                    try { return Convert.ToString(b.BoxedValue, CultureInfo.InvariantCulture); } catch { return null; }
                }
            }
            return null;
        }

        private static StationDef ParseStation(string name, string value, float defaultTolerance)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string[] parts = value.Split('|');
            if (parts.Length < 2)
            {
                CustomRadioPlugin.Log.LogWarning($"Station '{name}' has an invalid value (expected: AM/FM freq | url). Skipping.");
                return null;
            }
            string bandFreq = parts[0].Trim();
            string url = parts[1].Trim();
            float tolerance = defaultTolerance;
            if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2]))
            {
                float.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tolerance);
                if (tolerance <= 0.01f) tolerance = defaultTolerance;
            }
            if (bandFreq.Length < 3 || url.Length == 0)
            {
                CustomRadioPlugin.Log.LogWarning($"Station '{name}' has an invalid band or URL. Skipping.");
                return null;
            }
            string band = bandFreq.Substring(0, 2).ToUpperInvariant();
            bool isAm;
            if (band == "AM") isAm = true;
            else if (band == "FM") isAm = false;
            else
            {
                CustomRadioPlugin.Log.LogWarning($"Station '{name}': band must start with AM or FM. Skipping.");
                return null;
            }
            float freq;
            if (!float.TryParse(bandFreq.Substring(2).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out freq))
            {
                CustomRadioPlugin.Log.LogWarning($"Station '{name}': could not parse frequency '{bandFreq}'. Skipping.");
                return null;
            }

            StationDef st = CreateStationDef(name, isAm, freq, tolerance, url);
            return st;
        }

        private static StationDef CreateStationDef(string name, bool isAm, float freq, float tolerance, string url)
        {
            float tol = tolerance > 0.01f ? tolerance : defaultToleranceValue;
            StationDef st = new StationDef
            {
                Name = name,
                IsAM = isAm,
                Frequency = freq,
                Tolerance = tol,
                Url = url,
                IsYouTube = YouTubeSupport.IsYouTubeUrl(url),
                IsPlaylist = YouTubeSupport.IsPlaylistUrl(url),
                IsLocal = !IsHttpUrl(url) && !url.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            };
            if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) st.IsLocal = true;
            return st;
        }

        private static bool IsHttpUrl(string url)
        {
            return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        internal static StationDef Match(bool amfm, float frequency)
        {
            StationDef best = null;
            float bestDiff = float.MaxValue;
            for (int i = 0; i < Ordered.Count; i++)
            {
                StationDef s = Ordered[i];
                if (s.IsAM != amfm) continue;
                float diff = Mathf.Abs(s.Frequency - frequency);
                if (diff <= s.Tolerance + 0.001f && diff < bestDiff)
                {
                    best = s;
                    bestDiff = diff;
                }
            }
            return best;
        }

        private static int ClampIndex(int index, int count)
        {
            if (count <= 0) return 0;
            index %= count;
            if (index < 0) index += count;
            return index;
        }

        internal static void EnsureMeta(StationDef s)
        {
            if (s == null || !s.IsYouTube || s.MetaResolved || s.MetaResolving) return;
            float now = Time.unscaledTime;
            if (s.MetaRetryAt > 0 && now < s.MetaRetryAt) return;
            s.MetaResolving = true;
            s.MetaError = null;
            try
            {
                s.MetaTask = YouTubeSupport.FetchStationTracksAsync(s.Url, s.IsPlaylist);
            }
            catch (Exception ex)
            {
                s.MetaResolving = false;
                s.MetaError = YouTubeSupport.Flatten(ex);
                s.MetaRetryAt = now + 10f;
            }
        }

        public static void Tick(float deltaTime)
        {
            float now = Time.unscaledTime;
            UpdateMeta();
            AdvanceClocks(deltaTime, now);
            SyncTick(now);
            if (now >= nextSaveRealtime)
            {
                nextSaveRealtime = now + 5f;
                SaveState();
            }
        }

        private static void UpdateMeta()
        {
            for (int i = 0; i < Ordered.Count; i++)
            {
                StationDef s = Ordered[i];
                if (!s.IsYouTube) continue;
                if (s.MetaResolving && s.MetaTask != null && s.MetaTask.IsCompleted)
                {
                    List<StationTrack> tracks = null;
                    string error = null;
                    try { tracks = s.MetaTask.GetAwaiter().GetResult(); }
                    catch (Exception ex) { error = YouTubeSupport.Flatten(ex); }
                    s.MetaResolving = false;
                    s.MetaTask = null;
                    if (tracks != null && tracks.Count > 0)
                    {
                        s.Tracks = tracks;
                        s.MetaResolved = true;
                        s.MetaError = null;
                        s.ClockReady = true;
                        int idx = ClampIndex(s.TrackIndex, s.Tracks.Count);
                        if (!string.IsNullOrEmpty(s.TrackId))
                        {
                            int found = s.Tracks.FindIndex(t => t.Id == s.TrackId);
                            if (found >= 0) idx = found;
                        }
                        s.TrackIndex = idx;
                        s.TrackId = s.Tracks[idx].Id;
                        double dur = s.Tracks[idx].DurationSeconds;
                        if (dur > 0.1 && s.PositionSeconds >= dur) s.PositionSeconds %= dur;
                        s.LastAdvanceRealtime = Time.unscaledTime;
                        s.Dirty = true;
                        if (s.HasPendingHostState) ApplyHostPending(s);
                        if (s.HasPendingAdoptFromClient) ApplyAdopt(s);
                        CustomRadioPlugin.Log.LogInfo($"Station '{s.Name}' metadata resolved: {s.Tracks.Count} track(s)");
                    }
                    else
                    {
                        s.MetaError = error ?? "no playable tracks";
                        s.MetaRetryAt = Time.unscaledTime + 10f;
                        CustomRadioPlugin.Log.LogWarning($"Station '{s.Name}' metadata failed: {s.MetaError}");
                    }
                }
                if (s.MetaRetryAt > 0 && Time.unscaledTime >= s.MetaRetryAt && !s.MetaResolved && !s.MetaResolving)
                {
                    s.MetaRetryAt = 0;
                    EnsureMeta(s);
                }
            }
        }

        private static void AdvanceClocks(float deltaTime, float now)
        {
            if (deltaTime < 0) deltaTime = 0;
            if (deltaTime > 5f) deltaTime = 5f;
            for (int i = 0; i < Ordered.Count; i++)
            {
                StationDef s = Ordered[i];
                if (!s.IsYouTube) continue;
                EnsureMeta(s);
                if (!s.ClockReady || s.Tracks.Count == 0) continue;
                if (s.HasPendingHostState) ApplyHostPending(s);
                if (s.HasPendingAdoptFromClient) ApplyAdopt(s);

                double pos = s.PositionSeconds + deltaTime;
                int idx = ClampIndex(s.TrackIndex, s.Tracks.Count);
                int guard = 0;
                while (guard++ < 128)
                {
                    double dur = s.Tracks[idx].DurationSeconds;
                    if (dur <= 0.1) dur = 300.0;
                    if (pos < dur) break;
                    pos -= dur;
                    idx = (idx + 1) % s.Tracks.Count;
                }
                if (idx != s.TrackIndex)
                {
                    s.TrackIndex = idx;
                    s.TrackId = s.Tracks[idx].Id;
                    s.Dirty = true;
                }
                s.PositionSeconds = pos;
                s.LastAdvanceRealtime = now;
            }
        }

        internal static void OnTrackEnded(StationDef s, int endedIndex, string endedId)
        {
            if (s == null || !s.ClockReady || s.Tracks.Count == 0) return;
            if (s.TrackIndex != endedIndex) return;
            if (!string.IsNullOrEmpty(endedId) && !string.IsNullOrEmpty(s.TrackId) && s.TrackId != endedId) return;
            int next = (endedIndex + 1) % s.Tracks.Count;
            s.TrackIndex = next;
            s.TrackId = s.Tracks[next].Id;
            s.PositionSeconds = 0;
            s.Dirty = true;
        }

        // ---- persistence ----

        private static void LoadState()
        {
            string path = StateFilePath;
            if (!File.Exists(path)) return;
            try
            {
                string json = File.ReadAllText(path);
                Dictionary<string, SavedStationDto> data = JsonSerializer.Deserialize<Dictionary<string, SavedStationDto>>(json);
                if (data == null) return;
                foreach (KeyValuePair<string, SavedStationDto> kv in data)
                {
                    StationDef s;
                    if (!Stations.TryGetValue(kv.Key, out s) || !s.IsYouTube || kv.Value == null) continue;
                    SavedStationDto dto = kv.Value;
                    if (dto.tracks != null && dto.tracks.Count > 0)
                    {
                        s.Tracks = new List<StationTrack>();
                        foreach (SavedTrackDto t in dto.tracks)
                        {
                            if (t == null || string.IsNullOrEmpty(t.id)) continue;
                            s.Tracks.Add(new StationTrack { Id = t.id, Title = t.title ?? "", DurationSeconds = t.duration });
                        }
                        if (s.Tracks.Count > 0)
                        {
                            s.MetaResolved = true;
                            s.ClockReady = true;
                        }
                    }
                    s.TrackIndex = ClampIndex(dto.trackIndex, Math.Max(1, s.Tracks.Count));
                    s.TrackId = dto.trackId ?? "";
                    if (s.Tracks.Count > 0)
                    {
                        if (!string.IsNullOrEmpty(s.TrackId))
                        {
                            int found = s.Tracks.FindIndex(t => t.Id == s.TrackId);
                            if (found >= 0) s.TrackIndex = found;
                        }
                        s.TrackId = s.Tracks[s.TrackIndex].Id;
                    }
                    s.PositionSeconds = Math.Max(0, dto.position);
                    s.HasPersistedState = true;
                    s.LastAdvanceRealtime = Time.unscaledTime;
                }
                CustomRadioPlugin.Log.LogInfo($"Restored YouTube playback state from {path}");
            }
            catch (Exception ex)
            {
                CustomRadioPlugin.Log.LogWarning($"Could not read playback state: {YouTubeSupport.Flatten(ex)}");
            }
        }

        internal static void SaveState()
        {
            if (hostStationOverlayActive) return;
            try
            {
                Dictionary<string, SavedStationDto> data = new Dictionary<string, SavedStationDto>();
                foreach (StationDef s in localOrdered)
                {
                    if (!s.IsYouTube) continue;
                    if (!s.MetaResolved && s.Tracks.Count == 0 && !s.HasPersistedState) continue;
                    SavedStationDto dto = new SavedStationDto
                    {
                        trackIndex = s.TrackIndex,
                        trackId = s.TrackId ?? "",
                        position = s.PositionSeconds,
                        tracks = new List<SavedTrackDto>()
                    };
                    foreach (StationTrack t in s.Tracks)
                    {
                        dto.tracks.Add(new SavedTrackDto { id = t.Id, title = t.Title, duration = t.DurationSeconds });
                    }
                    data[s.Name] = dto;
                }
                if (data.Count == 0) return;
                string path = StateFilePath;
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
            }
            catch (Exception ex)
            {
                CustomRadioPlugin.Log.LogWarning($"Could not save playback state: {YouTubeSupport.Flatten(ex)}");
            }
        }

        // ---- multiplayer sync (TLD Revamp API if available) ----

        private static void RegisterMultiplayer()
        {
            try
            {
                mpMod = MpApi.RegisterMod(ModId, ModName, CustomRadioPlugin.PluginVersion, Assembly.GetExecutingAssembly());
                if (mpMod == null) return;
                MpApi.OnEvent(mpMod, "state", OnNetState);
                MpApi.OnEvent(mpMod, "tune", OnNetTune);
                MpApi.OnEvent(mpMod, "stations-req", OnNetStationsRequest);
                MpApi.OnEvent(mpMod, "stations", OnNetStations);
                MpApi.SessionStarted += OnSessionStarted;
                MpApi.SessionEnded += OnSessionEnded;
                MpApi.PlayerJoined += OnPlayerJoined;
                CustomRadioPlugin.Log.LogInfo("Multiplayer sync registered with TLD Revamp.");
            }
            catch (Exception ex)
            {
                mpMod = null;
                CustomRadioPlugin.Log.LogWarning($"Multiplayer sync unavailable: {YouTubeSupport.Flatten(ex)}");
            }
        }

        private static StationDef GetYouTubeStation(string name)
        {
            StationDef s;
            if (string.IsNullOrEmpty(name) || !Stations.TryGetValue(name, out s)) return null;
            return s.IsYouTube ? s : null;
        }

        private static void OnNetTune(ModEvent evt)
        {
            try
            {
                if (!MpApi.InSession || !MpApi.IsHost || evt.From == MpApi.MyPlayerId) return;
                RecordReader r = evt.Data;
                string name = r.String();
                string trackId = r.Remaining > 0 ? r.String() : "";
                double pos = r.Remaining >= 4 ? r.Double() : 0;
                if (!r.IsValid || !IsValidEventStationName(name) || !IsValidEventTrackId(trackId) || !IsFinite(pos) || pos < 0) return;
                if (pos > 100000000.0) pos = 100000000.0;
                StationDef s = GetYouTubeStation(name);
                if (s == null) return;
                s.ActiveUntil = Time.unscaledTime + 4.0;
                EnsureMeta(s);
                if (!s.HasPersistedState && !s.ClockReady && !string.IsNullOrEmpty(trackId))
                {
                    s.HasPendingAdoptFromClient = true;
                    s.AdoptTrackId = trackId;
                    s.AdoptPosition = pos;
                    if (s.MetaResolved) ApplyAdopt(s);
                }
                if (s.MetaResolved && s.ClockReady && Time.unscaledTime - s.LastBroadcastRealtime >= 0.5f) SendStationState(s);
            }
            catch (Exception ex)
            {
                if (CustomRadioPlugin.Log != null) CustomRadioPlugin.Log.LogWarning("Sync tune handler failed: " + YouTubeSupport.Flatten(ex));
            }
        }

        private static void OnNetState(ModEvent evt)
        {
            try
            {
                if (!MpApi.InSession || MpApi.IsHost || evt.From == MpApi.MyPlayerId) return;
                if (evt.From != 0) return; // host is player 0 in TLD Revamp
                RecordReader r = evt.Data;
                string name = r.String();
                uint rawIndex = r.VarUInt();
                string trackId = r.String();
                double pos = r.Double();
                double sentSessionTime = r.Double();
                if (!r.IsValid || !IsValidEventStationName(name) || !IsValidEventTrackId(trackId) ||
                    !IsFinite(pos) || !IsFinite(sentSessionTime) || rawIndex > 4096) return;
                if (pos < 0) pos = 0;
                if (pos > 100000000.0) pos = 100000000.0;
                int index = (int)rawIndex;
                StationDef s = GetYouTubeStation(name);
                if (s == null)
                {
                    // State can arrive before the host station list is applied on a late join.
                    pendingRemoteStates[name] = new PendingRemoteState
                    {
                        TrackId = trackId ?? "",
                        TrackIndex = Math.Max(0, index),
                        Position = Math.Max(0, pos),
                        SentSessionTime = sentSessionTime
                    };
                    return;
                }
                pendingRemoteStates.Remove(name);
                double syncedPos = ComputeSyncedStationPosition(pos, sentSessionTime, MpApi.SessionTime);
                s.HasPendingHostState = true;
                s.PendingHostTrackId = trackId;
                s.PendingHostIndex = Math.Max(0, index);
                s.PendingHostPosition = syncedPos;
                if (s.MetaResolved) ApplyHostPending(s);
                else EnsureMeta(s);
            }
            catch (Exception ex)
            {
                if (CustomRadioPlugin.Log != null) CustomRadioPlugin.Log.LogWarning("Sync state handler failed: " + YouTubeSupport.Flatten(ex));
            }
        }

        // Extrapolates a playback position from an authority snapshot using the shared session
        // clock. Stale snapshots are clamped so a late/lost packet cannot cause a large jump.
        private static double ComputeSyncedStationPosition(double sentPosition, double sentSessionTime, double nowSessionTime)
        {
            if (double.IsNaN(sentPosition) || double.IsInfinity(sentPosition) || sentPosition < 0) sentPosition = 0;
            double elapsed = nowSessionTime - sentSessionTime;
            if (double.IsNaN(elapsed) || double.IsInfinity(elapsed) || elapsed < 0) elapsed = 0;
            if (elapsed > 15.0) elapsed = 15.0;
            return Math.Max(0, sentPosition + elapsed);
        }

        // ---- host -> client station definitions (once per join, in-memory only) ----

        private static void OnSessionStarted()
        {
            ClearHostStationOverlay();
            ResetStationSyncState();
            nextStationRequestRealtime = Time.unscaledTime;
            if (MpApi.IsHost)
            {
                // Proactively send the snapshot at session start; clients also request it as fallback.
                ScheduleHostSnapshot(0.0, 2.0);
            }
        }

        private static void OnPlayerJoined(PlayerInfo player)
        {
            if (!MpApi.IsHost || !MpApi.InSession) return;
            // Late joiner: send station list and active playback states now, then repeat once
            // after a short delay in case the joining client's handlers were still initializing.
            ScheduleHostSnapshot(0.0, 2.0);
            CustomRadioPlugin.Log.LogInfo($"Station sync: player {(player.Name ?? "?")} joined; scheduling snapshot.");
        }

        private static void ScheduleHostSnapshot(double nowDelay, double followupDelay)
        {
            float now = Time.unscaledTime;
            nextStationSnapshotRealtime = now + nowDelay;
            nextStationFollowupRealtime = now + followupDelay;
            nextStateSnapshotRealtime = now + nowDelay;
            nextStateFollowupRealtime = now + followupDelay;
        }

        private static void OnSessionEnded()
        {
            ClearHostStationOverlay();
            ResetStationSyncState();
        }

        private static void ResetStationSyncState()
        {
            stationSyncComplete = false;
            nextStationRequestRealtime = 0;
            stationRequestRetries = 0;
            stationSyncSeq = 0;
            stationSyncChunkCount = 0;
            stationSyncChunks = null;
            stationSyncReceived = 0;
            nextStationSnapshotRealtime = -1;
            nextStationFollowupRealtime = -1;
            nextStateSnapshotRealtime = -1;
            nextStateFollowupRealtime = -1;
            pendingRemoteStates.Clear();
            outStationChunks.Clear();
            nextStationChunkRealtime = 0;
            nextStationRequestReplyRealtime = 0;
        }

        private static void ClearStationTransfer()
        {
            stationSyncChunks = null;
            stationSyncChunkCount = 0;
            stationSyncReceived = 0;
        }

        private static string EncodeLocalStations()
        {
            List<StationWireDto> wire = new List<StationWireDto>();
            foreach (StationDef s in localOrdered)
            {
                wire.Add(new StationWireDto
                {
                    n = s.Name,
                    am = s.IsAM,
                    f = s.Frequency,
                    t = s.Tolerance,
                    u = s.Url
                });
            }
            string json = JsonSerializer.Serialize(wire);
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        }

        private static void SendStationsToClients(bool denied)
        {
            if (mpMod == null || !MpApi.InSession || !MpApi.IsHost) return;
            outStationChunks.Clear();
            uint seq = ++stationBroadcastSeq;
            if (denied)
            {
                MpApi.SendEvent(mpMod, "stations", delegate (RecordWriter w)
                {
                    w.UInt(seq);
                    w.VarUInt(0);
                    w.VarUInt(0);
                    w.String("");
                }, EventTarget.Others);
                return;
            }
            string b64 = EncodeLocalStations();
            const int chunkSize = 600;
            int count = b64.Length == 0 ? 1 : (b64.Length + chunkSize - 1) / chunkSize;
            for (int i = 0; i < count; i++)
            {
                outStationChunks.Enqueue(new OutStationChunk
                {
                    Seq = seq,
                    Index = i,
                    Total = count,
                    Chunk = b64.Length == 0 ? "" : b64.Substring(i * chunkSize, Math.Min(chunkSize, b64.Length - i * chunkSize))
                });
            }
            nextStationChunkRealtime = Time.unscaledTime;
            CustomRadioPlugin.Log.LogInfo($"Station sync: queued {localOrdered.Count} station(s) for clients ({count} chunk(s)).");
        }

        private static void SendNextStationChunk(double now)
        {
            if (outStationChunks.Count == 0 || now < nextStationChunkRealtime) return;
            // Pace station chunks well below the event rate limit (about 30/s).
            nextStationChunkRealtime = now + 0.035;
            OutStationChunk c = outStationChunks.Dequeue();
            uint seq = c.Seq;
            int index = c.Index;
            int total = c.Total;
            string chunk = c.Chunk;
            MpApi.SendEvent(mpMod, "stations", delegate (RecordWriter w)
            {
                w.UInt(seq);
                w.VarUInt((uint)index);
                w.VarUInt((uint)total);
                w.String(chunk);
            }, EventTarget.Others);
        }

        private static void OnNetStationsRequest(ModEvent evt)
        {
            try
            {
                if (!MpApi.InSession || !MpApi.IsHost || evt.From == MpApi.MyPlayerId) return;
                RecordReader r = evt.Data;
                if (r.Remaining > 0)
                {
                    string requestedVersion = r.String();
                    if (!r.IsValid || requestedVersion == null || requestedVersion.Length > 64 || HasControlChars(requestedVersion)) return;
                }
                if (Time.unscaledTime < nextStationRequestReplyRealtime) return;
                nextStationRequestReplyRealtime = Time.unscaledTime + 1.0f;
                if (!SyncStationsFromHost.Value)
                {
                    SendStationsToClients(true);
                    return;
                }
                SendStationsToClients(false);
            }
            catch (Exception ex)
            {
                if (CustomRadioPlugin.Log != null) CustomRadioPlugin.Log.LogWarning("Station sync request failed: " + YouTubeSupport.Flatten(ex));
            }
        }

        private static void OnNetStations(ModEvent evt)
        {
            try
            {
                if (!MpApi.InSession || MpApi.IsHost || evt.From == MpApi.MyPlayerId) return;
                if (evt.From != 0) return; // host is player 0 in TLD Revamp
                if (!SyncStationsFromHost.Value || stationSyncComplete) return;
                RecordReader r = evt.Data;
                uint seq = r.UInt();
                uint idx = r.VarUInt();
                uint count = r.VarUInt();
                string chunk = r.Remaining > 0 ? r.String() : "";
                if (!r.IsValid || chunk == null || chunk.Length > 1024) return;

                if (count == 0)
                {
                    stationSyncComplete = true;
                    ClearStationTransfer();
                    CustomRadioPlugin.Log.LogInfo("Station sync: host sharing is disabled; keeping local stations.");
                    return;
                }
                if (count > 128)
                {
                    CustomRadioPlugin.Log.LogWarning("Station sync: host list is too large; keeping local stations.");
                    return;
                }
                if (seq != stationSyncSeq || stationSyncChunkCount != (int)count)
                {
                    stationSyncSeq = seq;
                    stationSyncChunkCount = (int)count;
                    stationSyncChunks = new string[count];
                    stationSyncReceived = 0;
                }
                if (idx >= count) return;
                if (stationSyncChunks[idx] == null)
                {
                    stationSyncChunks[idx] = chunk;
                    stationSyncReceived++;
                }
                if (stationSyncReceived < count) return;

                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < count; i++)
                {
                    if (stationSyncChunks[i] == null) return;
                    sb.Append(stationSyncChunks[i]);
                }
                byte[] raw = Convert.FromBase64String(sb.ToString());
                string json = Encoding.UTF8.GetString(raw);
                List<StationWireDto> wire = JsonSerializer.Deserialize<List<StationWireDto>>(json);
                List<StationDef> defs = new List<StationDef>();
                if (wire != null)
                {
                    foreach (StationWireDto w in wire)
                    {
                        if (w == null || string.IsNullOrWhiteSpace(w.n) || string.IsNullOrWhiteSpace(w.u)) continue;
                        if (float.IsNaN(w.f) || float.IsInfinity(w.f) || w.f <= 0f || w.f > 100000f) continue;
                        string name = w.n.Trim();
                        if (name.Length == 0 || name.Length > 64 || HasControlChars(name)) continue;
                        string url = w.u.Trim();
                        if (!IsSafeSyncedStationUrl(url))
                        {
                            CustomRadioPlugin.Log.LogWarning($"Station sync: rejected unsafe URL for station '{name}'.");
                            continue;
                        }
                        float tol = w.t;
                        if (float.IsNaN(tol) || float.IsInfinity(tol) || tol <= 0f) tol = defaultToleranceValue;
                        if (tol > 10000f) tol = 10000f;
                        defs.Add(CreateStationDef(name, w.am, w.f, tol, url));
                        if (defs.Count >= 256) break;
                    }
                }
                stationSyncComplete = true;
                ClearStationTransfer();
                if (defs.Count == 0)
                {
                    CustomRadioPlugin.Log.LogWarning("Station sync: host sent no usable stations; keeping local stations.");
                    return;
                }
                ApplyHostStationOverlay(defs);
                CustomRadioPlugin.Log.LogInfo($"Station sync: applied {defs.Count} station(s) from host for this session ({string.Join(", ", defs.ConvertAll(s => s.Name + " " + (s.IsAM ? "AM" : "FM") + " " + s.Frequency.ToString("0.###", CultureInfo.InvariantCulture)).ToArray())}). Local config unchanged.");
            }
            catch (Exception ex)
            {
                if (CustomRadioPlugin.Log != null) CustomRadioPlugin.Log.LogWarning("Station sync failed: " + YouTubeSupport.Flatten(ex));
            }
        }

        private static bool IsSafeSyncedStationUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) return false;
            for (int i = 0; i < url.Length; i++)
            {
                if (char.IsControl(url[i])) return false;
            }
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                Uri uri;
                if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return false;
                if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return false;
                if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
                return true;
            }
            // Host-synced local files must be relative paths inside the mod's plugin folder.
            if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return false;
            if (Path.IsPathRooted(url) || (url.Length >= 2 && url[1] == ':')) return false;
            try
            {
                string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (string.IsNullOrEmpty(pluginDir)) return false;
                string root = Path.GetFullPath(pluginDir);
                string full = Path.GetFullPath(Path.Combine(root, url));
                string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar.ToString()) ? root : root + Path.DirectorySeparatorChar;
                return full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool HasControlChars(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (char.IsControl(s[i])) return true;
            }
            return false;
        }

        private static void ApplyHostStationOverlay(List<StationDef> hostDefs)
        {
            Dictionary<string, StationDef> overStations = new Dictionary<string, StationDef>(StringComparer.OrdinalIgnoreCase);
            List<StationDef> overOrdered = new List<StationDef>();
            foreach (StationDef st in hostDefs)
            {
                if (st == null || string.IsNullOrEmpty(st.Name)) continue;
                if (overStations.ContainsKey(st.Name)) continue;
                overStations[st.Name] = st;
                overOrdered.Add(st);
            }
            if (overOrdered.Count == 0) return;
            Stations = overStations;
            Ordered = overOrdered;
            hostStationOverlayActive = true;

            // Apply any playback state that arrived before the station list.
            if (pendingRemoteStates.Count > 0)
            {
                List<string> names = new List<string>(pendingRemoteStates.Keys);
                foreach (string name in names)
                {
                    PendingRemoteState p = pendingRemoteStates[name];
                    if (p == null) continue;
                    StationDef s = GetYouTubeStation(name);
                    if (s == null) continue;
                    pendingRemoteStates.Remove(name);
                    double synced = ComputeSyncedStationPosition(p.Position, p.SentSessionTime, MpApi.SessionTime);
                    s.HasPendingHostState = true;
                    s.PendingHostTrackId = p.TrackId;
                    s.PendingHostIndex = Math.Max(0, p.TrackIndex);
                    s.PendingHostPosition = synced;
                    if (s.MetaResolved) ApplyHostPending(s);
                    else EnsureMeta(s);
                }
            }
        }

        private static void ClearHostStationOverlay()
        {
            if (!hostStationOverlayActive) return;
            Stations = localStations;
            Ordered = localOrdered;
            hostStationOverlayActive = false;
            CustomRadioPlugin.Log.LogInfo("Station sync: restored local station definitions (session overlay cleared).");
        }

        private static void ApplyHostPending(StationDef s)
        {
            if (!s.HasPendingHostState || !s.MetaResolved || s.Tracks.Count == 0) return;
            int idx = ClampIndex(s.PendingHostIndex, s.Tracks.Count);
            if (!string.IsNullOrEmpty(s.PendingHostTrackId))
            {
                int found = s.Tracks.FindIndex(t => t.Id == s.PendingHostTrackId);
                if (found >= 0) idx = found;
            }
            double dur = s.Tracks[idx].DurationSeconds;
            double p = Math.Max(0, s.PendingHostPosition);
            int guard = 0;
            while (guard++ < 128)
            {
                if (dur <= 0.1) dur = 300.0;
                if (p < dur) break;
                p -= dur;
                idx = (idx + 1) % s.Tracks.Count;
                dur = s.Tracks[idx].DurationSeconds;
            }
            s.TrackIndex = idx;
            s.TrackId = s.Tracks[idx].Id;
            s.PositionSeconds = p;
            s.ClockReady = true;
            s.HasPendingHostState = false;
            s.HasPersistedState = true;
            s.Dirty = true;
        }

        private static void ApplyAdopt(StationDef s)
        {
            if (!s.HasPendingAdoptFromClient || !s.MetaResolved || s.Tracks.Count == 0) return;
            s.HasPendingAdoptFromClient = false;
            int idx = 0;
            int found = s.Tracks.FindIndex(t => t.Id == s.AdoptTrackId);
            if (found >= 0) idx = found;
            s.TrackIndex = idx;
            s.TrackId = s.Tracks[idx].Id;
            s.PositionSeconds = Math.Max(0, s.AdoptPosition);
            s.ClockReady = true;
            s.HasPersistedState = true;
            s.Dirty = true;
            CustomRadioPlugin.Log.LogInfo($"Station '{s.Name}': adopted client position {s.PositionSeconds:0.0}s ({s.TrackId})");
        }

        private static void SendStationState(StationDef s)
        {
            if (mpMod == null || !MpApi.InSession || !MpApi.IsHost) return;
            if (!s.MetaResolved || !s.ClockReady || string.IsNullOrEmpty(s.TrackId)) return;
            s.LastBroadcastRealtime = Time.unscaledTime;
            double hostTime = MpApi.SessionTime;
            string name = s.Name;
            int index = s.TrackIndex;
            string trackId = s.TrackId;
            double pos = s.PositionSeconds;
            MpApi.SendEvent(mpMod, "state", delegate (RecordWriter w)
            {
                w.String(name);
                w.VarUInt((uint)index);
                w.String(trackId);
                w.Double(pos);
                w.Double(hostTime);
            }, EventTarget.Others);
        }

        private static void BroadcastActiveStatesSnapshot(float now)
        {
            if (mpMod == null || !MpApi.InSession || !MpApi.IsHost) return;
            for (int i = 0; i < Ordered.Count; i++)
            {
                StationDef s = Ordered[i];
                if (!s.IsYouTube) continue;
                if (now >= s.ActiveUntil && now >= s.LocalTunedUntil) continue;
                EnsureMeta(s);
                if (s.MetaResolved && s.ClockReady)
                {
                    SendStationState(s);
                }
            }
        }

        private static void SyncTick(float now)
        {
            if (mpMod == null || !MpApi.Available || !MpApi.InSession) return;

            // Clients ask the host for its station definitions once per join. Retry only
            // until a complete list (or a denial) arrives, then stop.
            if (!MpApi.IsHost && SyncStationsFromHost.Value && !stationSyncComplete)
            {
                if (stationRequestRetries < 5 && now >= nextStationRequestRealtime)
                {
                    stationRequestRetries++;
                    nextStationRequestRealtime = now + 2.0;
                    MpApi.SendEvent(mpMod, "stations-req", delegate (RecordWriter w)
                    {
                        w.String(CustomRadioPlugin.PluginVersion);
                    }, EventTarget.Host);
                }
                else if (stationRequestRetries >= 5 && now >= nextStationRequestRealtime)
                {
                    nextStationRequestRealtime = now + 60.0;
                    stationRequestRetries = 0;
                    CustomRadioPlugin.Log.LogWarning("Station sync: no response from host yet; will retry later.");
                }
            }

            if (MpApi.IsHost)
            {
                SendNextStationChunk(now);
                if (nextStationSnapshotRealtime >= 0 && now >= nextStationSnapshotRealtime)
                {
                    nextStationSnapshotRealtime = -1;
                    SendStationsToClients(!SyncStationsFromHost.Value);
                }
                if (nextStationFollowupRealtime >= 0 && now >= nextStationFollowupRealtime)
                {
                    nextStationFollowupRealtime = -1;
                    SendStationsToClients(!SyncStationsFromHost.Value);
                }
                if (nextStateSnapshotRealtime >= 0 && now >= nextStateSnapshotRealtime)
                {
                    nextStateSnapshotRealtime = -1;
                    BroadcastActiveStatesSnapshot(now);
                }
                if (nextStateFollowupRealtime >= 0 && now >= nextStateFollowupRealtime)
                {
                    nextStateFollowupRealtime = -1;
                    BroadcastActiveStatesSnapshot(now);
                }
            }

            if (MpApi.IsHost)
            {
                for (int i = 0; i < Ordered.Count; i++)
                {
                    StationDef s = Ordered[i];
                    if (!s.IsYouTube) continue;
                    bool active = now < s.ActiveUntil || now < s.LocalTunedUntil;
                    if (!active) continue;
                    EnsureMeta(s);
                    if (s.MetaResolved && s.ClockReady && now - s.LastBroadcastRealtime >= 1.0)
                    {
                        SendStationState(s);
                    }
                }
            }
            else
            {
                for (int i = 0; i < Ordered.Count; i++)
                {
                    StationDef s = Ordered[i];
                    if (!s.IsYouTube) continue;
                    if (now >= s.LocalTunedUntil) continue;
                    if (now - s.LastTuneSendRealtime < 2.0) continue;
                    s.LastTuneSendRealtime = now;
                    string name = s.Name;
                    string trackId = s.TrackId ?? "";
                    double pos = s.PositionSeconds;
                    MpApi.SendEvent(mpMod, "tune", delegate (RecordWriter w)
                    {
                        w.String(name);
                        w.String(trackId);
                        w.Double(pos);
                    }, EventTarget.Host);
                }
            }
        }
    }
}
