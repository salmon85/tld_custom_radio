using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using TLDRevamp.Multiplayer;
using UnityEngine;
using UnityEngine.Networking;

namespace CustomRadio
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class CustomRadioPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.tld.customradio";
        public const string PluginName = "Custom Radio";
        public const string PluginVersion = "1.0.0";

        internal static ManualLogSource Log;
        internal static ConfigEntry<bool> DebugAutoTune;

        private static RadioRunner runner;

        private sealed class StreamState
        {
            public radioscript radio;
            public StationDef station;
            public AudioSource source;
            public UnityWebRequest request;
            public AudioClip clip;
            public bool active;
            public bool starting;
            public bool localClip;
            public int generation;
            public float retryAt;
            public IRadioStreamSource streamSource;
            public bool ytRunning;
        }

        private static readonly Dictionary<radioscript, StreamState> states = new Dictionary<radioscript, StreamState>();
        private static readonly Dictionary<string, double> localResumePositions = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        private const string NumberStationsAssetRelativePath = "stations/number_stations_combined.ogg";
        private const string NumberStationsAssetUrl = "https://github.com/salmon85/tld_custom_radio/releases/download/v1.0.0/number_stations_combined.ogg";
        private static bool numberStationsDownloadActive;
        private static double nextNumberStationsCheck;

        private static void EnsureNumberStationsAsset()
        {
            if (numberStationsDownloadActive) return;
            double now = Time.unscaledTime;
            if (now < nextNumberStationsCheck) return;
            try
            {
                string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (string.IsNullOrEmpty(pluginDir)) return;
                string target = Path.GetFullPath(Path.Combine(pluginDir, NumberStationsAssetRelativePath));
                if (File.Exists(target)) return;
                nextNumberStationsCheck = now + 60.0;
                numberStationsDownloadActive = true;
                Log.LogInfo("Bundled number stations audio not found; downloading from " + NumberStationsAssetUrl);
                Task.Run(delegate
                {
                    string part = target + ".part";
                    try
                    {
                        string dir = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        HttpWebRequest request = (HttpWebRequest)WebRequest.Create(NumberStationsAssetUrl);
                        request.UserAgent = "CustomRadio/" + PluginVersion;
                        request.Timeout = 30000;
                        request.ReadWriteTimeout = 30000;
                        long total = 0;
                        long expected = 0;
                        using (WebResponse response = request.GetResponse())
                        using (Stream input = response.GetResponseStream())
                        using (FileStream output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            expected = response.ContentLength;
                            byte[] buffer = new byte[81920];
                            int n;
                            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                output.Write(buffer, 0, n);
                                total += n;
                            }
                        }
                        if (total <= 0 || (expected > 0 && total != expected))
                        {
                            throw new IOException($"download incomplete ({total}/{expected} bytes)");
                        }
                        if (File.Exists(target))
                        {
                            try { File.Delete(part); } catch { }
                        }
                        else
                        {
                            File.Move(part, target);
                        }
                        if (Log != null) Log.LogInfo("Downloaded bundled number stations audio (" + total + " bytes): " + target);
                    }
                    catch (Exception ex)
                    {
                        if (Log != null) Log.LogWarning("Bundled number stations audio download failed: " + ex.Message);
                        try { if (File.Exists(part)) File.Delete(part); } catch { }
                    }
                    finally
                    {
                        numberStationsDownloadActive = false;
                    }
                });
            }
            catch (Exception ex)
            {
                numberStationsDownloadActive = false;
                if (Log != null) Log.LogWarning("Could not start number stations audio download: " + ex.Message);
            }
        }

        private static void RememberLocalPosition(StreamState st)
        {
            if (st == null || st.station == null) return;
            LiveRadioStream local = st.streamSource as LiveRadioStream;
            if (local != null && local.IsLocalFile && local.IsReady)
            {
                localResumePositions[st.station.Name] = local.PositionSeconds;
            }
        }

        private void Awake()
        {
            Log = Logger;

            GameObject runnerObject = new GameObject("CustomRadioRunner");
            runnerObject.hideFlags = (HideFlags)61;
            UnityEngine.Object.DontDestroyOnLoad(runnerObject);
            runner = runnerObject.AddComponent<RadioRunner>();
            runner.TickOwner = Tick;

            GenerateDefaultConfigIfMissing();

            DebugAutoTune = Config.Bind("Debug", "AutoTune", false,
                "Testing aid only: force in-game radios onto the first configured station. Leave false for normal play.");

            try
            {
                StationRegistry.Initialize(Config, PluginVersion);
            }
            catch (Exception ex)
            {
                Log.LogError("Failed to load station config: " + ex);
            }

            var harmony = new Harmony(PluginGuid);
            harmony.PatchAll();

            Log.LogInfo($"{PluginName} {PluginVersion} loaded: {StationRegistry.Ordered.Count} station(s).");
        }

        private void GenerateDefaultConfigIfMissing()
        {
            try
            {
                string configPath = Config.ConfigFilePath;
                if (File.Exists(configPath)) return;
                string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string template = string.IsNullOrEmpty(pluginDir) ? null : Path.Combine(pluginDir, "default_config.cfg");
                string content = null;
                if (!string.IsNullOrEmpty(template) && File.Exists(template))
                {
                    content = File.ReadAllText(template);
                }
                else
                {
                    using (Stream embedded = typeof(CustomRadioPlugin).Assembly.GetManifestResourceStream("CustomRadio.default_config.cfg"))
                    {
                        if (embedded != null)
                        {
                            using (StreamReader reader = new StreamReader(embedded))
                            {
                                content = reader.ReadToEnd();
                            }
                        }
                    }
                }
                if (content == null)
                {
                    Log.LogWarning("No default_config.cfg template found; using built-in defaults.");
                    return;
                }
                string dir = Path.GetDirectoryName(configPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(configPath, content);
                Config.Reload();
                Log.LogInfo("Generated default config from template: " + configPath);
            }
            catch (Exception ex)
            {
                if (Log != null) Log.LogWarning("Could not generate default config: " + ex.Message);
            }
        }

        // ---- radio tuning ----

        private static StationDef FindStation(radioscript r)
        {
            if (r == null || !r.ON) return null;
            if (r.electronics == null || r.electronics.output <= mainscript.lightTurnOffValue) return null;
            return StationRegistry.Match(r.amfm, r.FR);
        }

        private static bool IsAudible(radioscript r)
        {
            if (r == null || mainscript.s == null || mainscript.s.player == null) return false;
            float max = 55f;
            if (r.SC != null && r.SC.maxDistance > 1f)
            {
                max = Mathf.Clamp(r.SC.maxDistance + 15f, 40f, 120f);
            }
            return r.DistFromPlayer() <= max;
        }

        internal static void HandleRadio(radioscript radio)
        {
            if (radio == null) return;

            StationDef station = FindStation(radio);
            if (station == null || !IsAudible(radio))
            {
                StreamState old;
                if (states.TryGetValue(radio, out old)) StopState(old);
                return;
            }

            StreamState st;
            if (states.TryGetValue(radio, out st))
            {
                if (st.station != station)
                {
                    StopState(st);
                    states.Remove(radio);
                    st = null;
                }
            }
            if (st == null)
            {
                st = new StreamState { radio = radio, station = station };
                states[radio] = st;
            }
            st.active = true;
            station.LocalTunedUntil = Time.unscaledTime + 2.5f;
            if (station.IsYouTube)
            {
                if (!MpApi.InSession || MpApi.IsHost) station.HasPersistedState = true;
                StationRegistry.EnsureMeta(station);
            }

            // Silence the vanilla radio audio while our source takes over.
            if (radio.SS != null) radio.SS.volume = 0f;
            if (radio.SC != null) radio.SC.volume = 0f;
            if (radio.SC2 != null) radio.SC2.volume = 0f;

            EnsureSource(radio, st);
            ApplyVolume(radio, st);
            EnsureStream(st);
        }

        private static void EnsureSource(radioscript radio, StreamState st)
        {
            if (st.source != null) return;
            AudioSource sc = radio.SC;
            AudioSource src = radio.gameObject.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.loop = true;
            src.mute = false;
            src.volume = 0f;
            src.pitch = 1f;
            if (sc != null)
            {
                src.outputAudioMixerGroup = sc.outputAudioMixerGroup;
                src.spatialBlend = sc.spatialBlend;
                src.rolloffMode = sc.rolloffMode;
                src.minDistance = sc.minDistance;
                src.maxDistance = sc.maxDistance;
                src.spread = sc.spread;
                src.dopplerLevel = sc.dopplerLevel;
                src.priority = sc.priority > 0 ? sc.priority : mainscript.AudioPriorities[5];
                src.spatialize = sc.spatialize;
                src.spatializePostEffects = sc.spatializePostEffects;
                src.reverbZoneMix = sc.reverbZoneMix;
                src.bypassEffects = sc.bypassEffects;
                src.bypassListenerEffects = sc.bypassListenerEffects;
                src.bypassReverbZones = sc.bypassReverbZones;
                src.panStereo = sc.panStereo;
            }
            else
            {
                src.priority = mainscript.AudioPriorities[5];
            }
            st.source = src;
        }

        private static void ApplyVolume(radioscript radio, StreamState st)
        {
            if (st.source == null || st.station == null) return;
            float tol = Mathf.Max(0.01f, st.station.Tolerance);
            float diff = Mathf.Abs(radio.FR - st.station.Frequency);
            float gain = Mathf.Clamp01(1f - 0.5f * (diff / tol));
            float knob = radio.Bvolume != null ? Mathf.Clamp01(radio.Bvolume.tunedLerp) : 1f;
            float power = radio.electronics != null ? Mathf.Clamp01(radio.electronics.output) : 0f;
            st.source.volume = Mathf.Clamp01(knob * power * gain);

            if (st.clip != null)
            {
                if (st.source.clip != st.clip) st.source.clip = st.clip;
                if (!st.source.isPlaying) st.source.Play();
            }
        }

        private static void EnsureStream(StreamState st)
        {
            if (!st.active || st.station == null) return;

            if (st.station.IsYouTube)
            {
                StationRegistry.EnsureMeta(st.station);
                if (!st.ytRunning && Time.unscaledTime >= st.retryAt)
                {
                    st.ytRunning = true;
                    st.generation++;
                    runner.StartCoroutine(YouTubeRoutine(st, st.generation));
                }
                return;
            }

            if (st.streamSource != null && (st.streamSource.Error != null || st.streamSource.HasEnded))
            {
                string why = st.streamSource.Error != null ? st.streamSource.Error : "stream ended";
                Log.LogWarning($"Station '{st.station.Name}' stream lost ({why}); retrying in 3s.");
                CleanupRequest(st);
                st.retryAt = Time.unscaledTime + 3f;
                return;
            }

            if (st.request != null && st.request.result != UnityWebRequest.Result.InProgress)
            {
                if (st.localClip && st.clip != null) return;
                if (st.request.result != UnityWebRequest.Result.Success || st.clip != null)
                {
                    string detail = st.request.result + ": " + st.request.error + " (HTTP " + st.request.responseCode + ")";
                    Log.LogWarning($"Station '{st.station.Name}' local file stopped ({detail}); retrying in 3s.");
                    CleanupRequest(st);
                    st.retryAt = Time.unscaledTime + 3f;
                }
            }

            if (st.clip == null && !st.starting && Time.unscaledTime >= st.retryAt)
            {
                st.starting = true;
                st.generation++;
                runner.StartCoroutine(LiveRoutine(st, st.generation));
            }
        }

        private static void CleanupRequest(StreamState st)
        {
            IRadioStreamSource src = st.streamSource;
            st.streamSource = null;
            if (src != null)
            {
                try { src.Dispose(); } catch { }
            }
            UnityWebRequest req = st.request;
            st.request = null;
            if (req != null)
            {
                try { if (req.result == UnityWebRequest.Result.InProgress) req.Abort(); } catch { }
                try { req.Dispose(); } catch { }
            }
            if (st.source != null)
            {
                st.source.Stop();
                st.source.clip = null;
            }
            if (st.clip != null)
            {
                try { Destroy(st.clip); } catch { }
                st.clip = null;
            }
            st.localClip = false;
        }

        private static void StopState(StreamState st)
        {
            if (st == null) return;
            RememberLocalPosition(st);
            st.active = false;
            st.starting = false;
            st.ytRunning = false;
            st.generation++;
            CleanupRequest(st);
        }

        // ---- m3u and live radio streams ----

        private static bool LooksLikeM3u(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            string path = url;
            int q = path.IndexOf('?');
            if (q >= 0) path = path.Substring(0, q);
            return path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase);
        }

        private static List<string> ParseM3uList(string text, string baseUrl)
        {
            List<string> urls = new List<string>();
            if (string.IsNullOrEmpty(text)) return urls;
            string[] lines = text.Replace("\r", "").Split('\n');
            Uri baseUri = null;
            Uri.TryCreate(baseUrl, UriKind.Absolute, out baseUri);
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                Uri resolved;
                if (Uri.TryCreate(baseUri, line, out resolved) &&
                    (resolved.Scheme == "http" || resolved.Scheme == "https"))
                {
                    urls.Add(resolved.AbsoluteUri);
                    continue;
                }
                if (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    urls.Add(line);
                }
            }
            return urls;
        }

        private static bool IsLocalUrl(string url)
        {
            return !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                   !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        private static string ResolveLocalFileUrl(string pathOrUrl, out string fullPath)
        {
            fullPath = null;
            if (pathOrUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                Uri fileUri;
                if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out fileUri))
                {
                    fullPath = fileUri.LocalPath;
                }
                return pathOrUrl;
            }
            string raw = pathOrUrl.Trim();
            string baseDir = null;
            try
            {
                baseDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            }
            catch { }
            if (Path.IsPathRooted(raw) || (raw.Length >= 2 && raw[1] == ':'))
            {
                fullPath = Path.GetFullPath(raw);
            }
            else if (!string.IsNullOrEmpty(baseDir))
            {
                // Relative paths (e.g. "stations/number_stations_combined.ogg") are
                // resolved next to the plugin DLL so the mod folder is self-contained.
                fullPath = Path.GetFullPath(Path.Combine(baseDir, raw));
            }
            else
            {
                fullPath = Path.GetFullPath(raw);
            }
            try
            {
                return new Uri(fullPath).AbsoluteUri;
            }
            catch
            {
                return fullPath;
            }
        }

        private static IEnumerator LiveRoutine(StreamState st, int gen)
        {
            StationDef station = st.station;
            string raw = (station.Url ?? string.Empty).Trim();
            if (raw.Length == 0)
            {
                Fail(st, gen, "station URL is empty", 5f);
                yield break;
            }

            List<string> urls = new List<string>();
            if (LooksLikeM3u(raw) && !IsLocalUrl(raw))
            {
                using (UnityWebRequest listReq = UnityWebRequest.Get(raw))
                {
                    listReq.timeout = 12;
                    yield return listReq.SendWebRequest();
                    if (gen != st.generation || !st.active) yield break;
                    if (listReq.result != UnityWebRequest.Result.Success)
                    {
                        Fail(st, gen, $"playlist fetch failed: {listReq.error}", 5f);
                        yield break;
                    }
                    urls = ParseM3uList(listReq.downloadHandler.text, raw);
                    if (urls.Count == 0)
                    {
                        Fail(st, gen, "playlist contained no URL", 5f);
                        yield break;
                    }
                    Log.LogInfo($"Station '{station.Name}': playlist resolved to {urls.Count} URL(s)");
                }
            }
            else
            {
                urls.Add(raw);
            }

            string lastError = null;
            for (int i = 0; i < urls.Count && gen == st.generation && st.active; i++)
            {
                string candidate = urls[i];
                if (IsLocalUrl(candidate))
                {
                    string localPath;
                    ResolveLocalFileUrl(candidate, out localPath);
                    if (string.IsNullOrEmpty(localPath) || !File.Exists(localPath))
                    {
                        lastError = "local file not found: " + (localPath ?? candidate);
                        Log.LogWarning($"Station '{station.Name}': {lastError}");
                        continue;
                    }
                    // Stream/decode local files on a background thread instead of loading the
                    // whole clip through UnityWebRequest, so large files start instantly.
                    double resumePos = 0;
                    localResumePositions.TryGetValue(station.Name, out resumePos);
                    LiveRadioStream localSource = new LiveRadioStream(localPath, true, resumePos);
                    st.streamSource = localSource;
                    st.localClip = true;
                    localSource.Start();
                    float lt0 = Time.unscaledTime;
                    while (gen == st.generation && st.active && st.streamSource == localSource &&
                           !localSource.IsReady && localSource.Error == null && Time.unscaledTime - lt0 < 25f)
                    {
                        yield return null;
                    }
                    if (gen != st.generation || !st.active) yield break;
                    if (st.streamSource != localSource) yield break;
                    if (localSource.IsReady)
                    {
                        AudioClip localClip = localSource.CreateClip();
                        if (localClip != null)
                        {
                            AttachClip(st, null, localClip, true);
                            Log.LogInfo($"Station '{station.Name}': playing local file {localPath} from {localSource.PositionSeconds:0.0}s ({localSource.CodecName}, {localClip.channels}ch, {localClip.frequency}Hz, looping)");
                            yield break;
                        }
                        lastError = "local file could not create audio clip";
                    }
                    else
                    {
                        lastError = localSource.Error ?? "local file timed out";
                    }
                    Log.LogWarning($"Station '{station.Name}': local file failed ({lastError}): {localPath}");
                    st.streamSource = null;
                    try { localSource.Dispose(); } catch { }
                    if (st.source != null) { st.source.Stop(); st.source.clip = null; }
                    if (st.clip != null) { try { Destroy(st.clip); } catch { } st.clip = null; }
                    continue;
                }

                LiveRadioStream source = new LiveRadioStream(candidate);
                st.streamSource = source;
                st.localClip = false;
                source.Start();
                float t0 = Time.unscaledTime;
                while (gen == st.generation && st.active && st.streamSource == source &&
                       !source.IsReady && source.Error == null && Time.unscaledTime - t0 < 25f)
                {
                    yield return null;
                }
                if (gen != st.generation || !st.active) yield break;
                if (st.streamSource != source) yield break;

                if (source.IsReady)
                {
                    AudioClip clip = source.CreateClip();
                    if (clip != null)
                    {
                        AttachClip(st, null, clip, false);
                        Log.LogInfo($"Station '{station.Name}': streaming {candidate} ({source.CodecName}, {clip.channels}ch, {clip.frequency}Hz)");
                        yield break;
                    }
                    lastError = "could not create audio clip";
                }
                else
                {
                    lastError = source.Error ?? "timed out waiting for audio";
                }
                Log.LogWarning($"Station '{station.Name}': source failed ({lastError}): {candidate}");
                st.streamSource = null;
                try { source.Dispose(); } catch { }
                if (st.source != null) { st.source.Stop(); st.source.clip = null; }
                if (st.clip != null) { try { Destroy(st.clip); } catch { } st.clip = null; }
            }

            if (gen == st.generation && st.active)
            {
                Fail(st, gen, $"station '{station.Name}' failed: {lastError ?? "no stream"}", 5f);
            }
        }

        private static void AttachClip(StreamState st, UnityWebRequest req, AudioClip clip, bool local)
        {
            st.starting = false;
            st.localClip = local;
            st.clip = clip;
            if (st.source != null && st.active)
            {
                st.source.clip = clip;
                st.source.loop = true;
                if (!st.source.isPlaying) st.source.Play();
            }
        }

        private static void Fail(StreamState st, int gen, string message, float delay)
        {
            if (gen != st.generation) return;
            st.starting = false;
            st.clip = null;
            CleanupRequest(st);
            st.retryAt = Time.unscaledTime + delay;
            Log.LogWarning($"Custom radio error: {message}. Retrying in {delay:0}s while tuned in.");
        }

        // ---- YouTube station playback (station clock driven) ----

        private static bool IsYouTubeAlive(StreamState st, int gen)
        {
            return gen == st.generation && st.active && st.station != null && st.station.IsYouTube;
        }

        private static IEnumerator WaitSession(StreamState st, int gen, float seconds)
        {
            float t0 = Time.unscaledTime;
            while (Time.unscaledTime - t0 < seconds && IsYouTubeAlive(st, gen)) yield return null;
        }

        private static T GetTaskResult<T>(Task<T> task, out string error)
        {
            error = null;
            try { return task.GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                error = YouTubeSupport.Flatten(ex);
                return default(T);
            }
        }

        private static void YouTubeTrackCleanup(StreamState st)
        {
            IRadioStreamSource src = st.streamSource;
            st.streamSource = null;
            if (src != null) { try { src.Dispose(); } catch { } }
            if (st.source != null) { st.source.Stop(); st.source.clip = null; }
            if (st.clip != null) { try { Destroy(st.clip); } catch { } st.clip = null; }
            st.request = null;
            st.localClip = false;
        }

        private static void YouTubeFail(StreamState st, int gen, string message, float delay)
        {
            if (gen != st.generation) return;
            if (st.station != null) Log.LogWarning($"Station '{st.station.Name}' YouTube error: {message}. Retrying in {delay:0}s.");
            YouTubeTrackCleanup(st);
            st.ytRunning = false;
            st.retryAt = Time.unscaledTime + delay;
        }

        private static IEnumerator YouTubeRoutine(StreamState st, int gen)
        {
            StationDef station = st.station;
            int failures = 0;
            while (IsYouTubeAlive(st, gen))
            {
                StationRegistry.EnsureMeta(station);
                if (!station.MetaResolved)
                {
                    if (station.MetaError != null)
                    {
                        yield return WaitSession(st, gen, 1f);
                        if (!IsYouTubeAlive(st, gen)) yield break;
                        continue;
                    }
                    yield return null;
                    continue;
                }
                if (!station.ClockReady || station.Tracks.Count == 0)
                {
                    yield return null;
                    continue;
                }

                if (station.HasPendingHostState)
                {
                    yield return null;
                    continue;
                }

                int count = station.Tracks.Count;
                int idx = station.TrackIndex % count;
                if (idx < 0) idx += count;
                StationTrack track = station.Tracks[idx];
                double startPos = station.PositionSeconds;

                Task<YouTubeSupport.TrackInfo> resolveTask = YouTubeSupport.ResolveTrackAsync(track.Id);
                float r0 = Time.unscaledTime;
                while (!resolveTask.IsCompleted && IsYouTubeAlive(st, gen) && Time.unscaledTime - r0 < 45f)
                {
                    yield return null;
                }
                if (!IsYouTubeAlive(st, gen)) yield break;

                YouTubeSupport.TrackInfo info = null;
                string resolveError = null;
                if (!resolveTask.IsCompleted) resolveError = "video lookup timed out";
                else info = GetTaskResult(resolveTask, out resolveError);

                if (info == null)
                {
                    failures++;
                    Log.LogWarning($"Station '{station.Name}': YouTube track lookup failed ({resolveError ?? "unknown error"}).");
                    if (failures >= 3)
                    {
                        YouTubeFail(st, gen, resolveError ?? "could not resolve YouTube video", 10f);
                        yield break;
                    }
                    yield return WaitSession(st, gen, 2f);
                    continue;
                }

                if (station.TrackIndex % count != idx || (station.TrackId ?? "") != track.Id)
                {
                    continue;
                }
                startPos = station.PositionSeconds;

                Log.LogInfo($"Station '{station.Name}': loading \"{info.Title}\" at {startPos:0.0}s");
                YouTubeOpusStream stream = new YouTubeOpusStream(info.StreamUrl, startPos);
                st.streamSource = stream;
                st.localClip = false;
                stream.Start();

                float s0 = Time.unscaledTime;
                while (IsYouTubeAlive(st, gen) && st.streamSource == stream && !stream.IsReady &&
                       stream.Error == null && Time.unscaledTime - s0 < 45f)
                {
                    yield return null;
                }
                if (!IsYouTubeAlive(st, gen)) yield break;
                if (st.streamSource != stream) yield break;

                if (stream.Error != null || !stream.IsReady)
                {
                    string why = stream.Error ?? "audio stream timed out";
                    failures++;
                    Log.LogWarning($"Station '{station.Name}': YouTube audio failed ({why}).");
                    YouTubeTrackCleanup(st);
                    if (failures >= 3)
                    {
                        YouTubeFail(st, gen, why, 10f);
                        yield break;
                    }
                    yield return WaitSession(st, gen, 1.5f);
                    continue;
                }

                AudioClip clip = null;
                string clipError = null;
                try { clip = stream.CreateClip(); }
                catch (Exception ex) { clipError = YouTubeSupport.Flatten(ex); }
                if (clip == null)
                {
                    failures++;
                    Log.LogWarning($"Station '{station.Name}': clip creation failed ({clipError ?? "null clip"}).");
                    YouTubeTrackCleanup(st);
                    if (failures >= 3) { YouTubeFail(st, gen, clipError ?? "could not create clip", 10f); yield break; }
                    yield return WaitSession(st, gen, 1.5f);
                    continue;
                }

                failures = 0;
                AttachClip(st, null, clip, false);
                Log.LogInfo($"Station '{station.Name}': now playing \"{info.Title}\" ({info.Id}) at {stream.PositionSeconds:0.0}s");

                bool naturalEnd = false;
                while (IsYouTubeAlive(st, gen) && st.streamSource == stream)
                {
                    if (stream.Error != null)
                    {
                        Log.LogWarning($"Station '{station.Name}': YouTube stream error: {stream.Error}");
                        break;
                    }
                    if (station.MetaResolved && station.ClockReady)
                    {
                        int cur = station.TrackIndex % count;
                        if (cur < 0) cur += count;
                        if (cur != idx || (!string.IsNullOrEmpty(station.TrackId) && station.TrackId != track.Id))
                        {
                            break;
                        }
                        double desired = station.PositionSeconds;
                        double actual = stream.PositionSeconds;
                        double diff = desired - actual;
                        if (diff > 1.2)
                        {
                            stream.SkipAhead(diff);
                        }
                        else if (diff < -2.5)
                        {
                            Log.LogInfo($"Station '{station.Name}': resyncing YouTube audio to broadcast position");
                            break;
                        }
                    }
                    if (stream.HasEnded && stream.IsDrained)
                    {
                        naturalEnd = true;
                        break;
                    }
                    yield return null;
                }
                if (!IsYouTubeAlive(st, gen)) yield break;

                YouTubeTrackCleanup(st);
                if (naturalEnd)
                {
                    StationRegistry.OnTrackEnded(station, idx, track.Id);
                }
                yield return WaitSession(st, gen, 0.15f);
            }
        }

        // ---- per-frame update ----

        internal static void Tick()
        {
            float dt = Time.unscaledDeltaTime;
            try
            {
                StationRegistry.Tick(dt);
            }
            catch (Exception ex)
            {
                if (Log != null) Log.LogError("Station tick failed: " + ex);
            }
            EnsureNumberStationsAsset();

            if (states.Count == 0) return;
            List<radioscript> keys = new List<radioscript>(states.Keys);
            foreach (radioscript radio in keys)
            {
                StreamState st;
                if (!states.TryGetValue(radio, out st)) continue;

                if (radio == null)
                {
                    StopState(st);
                    states.Remove(radio);
                    continue;
                }

                StationDef station = FindStation(radio);
                if (station == null || station != st.station || !IsAudible(radio))
                {
                    if (st.active) StopState(st);
                    continue;
                }

                if (st.active)
                {
                    station.LocalTunedUntil = Time.unscaledTime + 2.5f;
                    if (station.IsYouTube && (!MpApi.InSession || MpApi.IsHost)) station.HasPersistedState = true;
                    RememberLocalPosition(st);
                    if (st.source != null)
                    {
                        if (radio.SS != null) radio.SS.volume = 0f;
                        if (radio.SC != null) radio.SC.volume = 0f;
                        if (radio.SC2 != null) radio.SC2.volume = 0f;
                        ApplyVolume(radio, st);
                    }
                    EnsureStream(st);
                }
            }
        }
    }

    public class RadioRunner : MonoBehaviour
    {
        public Action TickOwner;

        private void Update()
        {
            try
            {
                if (TickOwner != null) TickOwner();
            }
            catch (Exception ex)
            {
                if (CustomRadioPlugin.Log != null) CustomRadioPlugin.Log.LogError("Runner update failed: " + ex);
            }
        }
    }

    // Debug-only testing aid (default off): forces radios onto the first station.
    [HarmonyPatch(typeof(radioscript), "Update")]
    internal static class AutoTuneUpdatePatch
    {
        private static void Prefix(radioscript __instance)
        {
            if (!CustomRadioPlugin.DebugAutoTune.Value || __instance == null) return;
            if (StationRegistry.Ordered.Count == 0) return;
            StationDef s = StationRegistry.Ordered[0];
            __instance.amfm = s.IsAM;
            __instance.FR = s.Frequency;
            if (__instance.Bvolume != null && __instance.Bvolume.tunedLerp <= 0.01f) __instance.Bvolume.tunedLerp = 0.8f;
        }
    }

    [HarmonyPatch(typeof(radioscript), "SetRadio")]
    internal static class RadioSetPatch
    {
        private static void Postfix(radioscript __instance)
        {
            CustomRadioPlugin.HandleRadio(__instance);
        }
    }
}
