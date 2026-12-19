using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Concentus.Structs;
using UnityEngine;
using YoutubeExplode;
using YoutubeExplode.Videos.Streams;

namespace CustomRadio
{
    internal interface IRadioStreamSource : IDisposable
    {
        bool IsReady { get; }
        string Error { get; }
        bool HasEnded { get; }
        bool IsDrained { get; }
        int Channels { get; }
        int SampleRate { get; }
        AudioClip CreateClip();
    }

    internal static class YouTubeSupport
    {
        internal sealed class Track
        {
            public string Id;
            public string Title;
            public double DurationSeconds;
        }

        internal sealed class TrackInfo
        {
            public string Id;
            public string Title;
            public string Author;
            public string StreamUrl;
            public double BitrateBps;
            public double DurationSeconds;
        }

        private sealed class CachedTrack
        {
            public TrackInfo Info;
            public DateTime FetchedUtc;
        }

        private static readonly Dictionary<string, CachedTrack> streamCache = new Dictionary<string, CachedTrack>();

        internal static bool IsYouTubeUrl(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return false;
            Uri uri;
            if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out uri)) return false;
            if (uri.Scheme != "http" && uri.Scheme != "https") return false;
            string host = uri.Host.ToLowerInvariant();
            return host == "youtu.be" || host == "youtube.com" || host.EndsWith(".youtube.com");
        }

        internal static bool IsPlaylistUrl(string raw)
        {
            Uri uri;
            if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out uri)) return false;
            if (uri.AbsolutePath.StartsWith("/playlist", StringComparison.OrdinalIgnoreCase)) return true;
            string query = uri.Query ?? "";
            return query.IndexOf("list=", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static Task<List<Track>> FetchPlaylistAsync(string url)
        {
            return Task.Run(async () =>
            {
                var yt = new YoutubeClient();
                var list = new List<Track>();
                await foreach (var v in yt.Playlists.GetVideosAsync(url))
                {
                    list.Add(new Track
                    {
                        Id = v.Id.Value,
                        Title = v.Title,
                        DurationSeconds = v.Duration.HasValue ? v.Duration.Value.TotalSeconds : 0
                    });
                    if (list.Count >= 100) break;
                }
                return list;
            });
        }

        internal static Task<List<StationTrack>> FetchStationTracksAsync(string url, bool isPlaylist)
        {
            return Task.Run(async () =>
            {
                var result = new List<StationTrack>();
                if (isPlaylist)
                {
                    var yt = new YoutubeClient();
                    await foreach (var v in yt.Playlists.GetVideosAsync(url))
                    {
                        result.Add(new StationTrack
                        {
                            Id = v.Id.Value,
                            Title = v.Title,
                            DurationSeconds = v.Duration.HasValue ? v.Duration.Value.TotalSeconds : 0
                        });
                        if (result.Count >= 100) break;
                    }
                }
                else
                {
                    var yt = new YoutubeClient();
                    var video = await yt.Videos.GetAsync(url);
                    result.Add(new StationTrack
                    {
                        Id = video.Id.Value,
                        Title = video.Title,
                        DurationSeconds = video.Duration.HasValue ? video.Duration.Value.TotalSeconds : 0
                    });
                }
                return result;
            });
        }

        internal static Task<TrackInfo> ResolveTrackAsync(string urlOrId)
        {
            lock (streamCache)
            {
                CachedTrack cached;
                if (streamCache.TryGetValue(urlOrId, out cached) &&
                    (DateTime.UtcNow - cached.FetchedUtc).TotalMinutes < 20)
                {
                    return Task.FromResult(cached.Info);
                }
            }
            return Task.Run(async () =>
            {
                var yt = new YoutubeClient();
                var video = await yt.Videos.GetAsync(urlOrId);
                var manifest = await yt.Videos.Streams.GetManifestAsync(video.Id);

                // Prefer a WebM/Opus audio stream around 70 kbit/s: low bandwidth keeps Mono's
                // TLS throughput comfortably ahead of real-time on the streaming thread.
                var opus = manifest.GetAudioOnlyStreams()
                    .OfType<AudioOnlyStreamInfo>()
                    .Where(s => string.Equals(s.AudioCodec, "opus", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => Math.Abs(s.Bitrate.BitsPerSecond - 70000.0))
                    .ToList();
                AudioOnlyStreamInfo pick = opus.FirstOrDefault();
                if (pick == null)
                {
                    pick = manifest.GetAudioOnlyStreams()
                        .OfType<AudioOnlyStreamInfo>()
                        .OrderBy(s => s.Bitrate.BitsPerSecond)
                        .FirstOrDefault();
                }
                if (pick == null)
                {
                    throw new InvalidOperationException("no audio-only stream available");
                }
                TrackInfo info = new TrackInfo
                {
                    Id = video.Id.Value,
                    Title = video.Title,
                    Author = video.Author.ChannelTitle,
                    StreamUrl = pick.Url,
                    BitrateBps = pick.Bitrate.BitsPerSecond,
                    DurationSeconds = video.Duration.HasValue ? video.Duration.Value.TotalSeconds : 0
                };
                lock (streamCache)
                {
                    streamCache[urlOrId] = new CachedTrack { Info = info, FetchedUtc = DateTime.UtcNow };
                    streamCache[info.Id] = new CachedTrack { Info = info, FetchedUtc = DateTime.UtcNow };
                }
                return info;
            });
        }

        internal static string Flatten(Exception ex)
        {
            if (ex == null) return "unknown error";
            var agg = ex as AggregateException;
            if (agg != null && agg.InnerException != null) ex = agg.InnerException;
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    /// <summary>
    /// Streams a finite YouTube WebM/Opus audio stream: reads EBML/WebM progressively from an
    /// HTTP response, decodes Opus packets with Concentus and feeds a Unity PCM streaming clip.
    /// </summary>
    internal sealed class YouTubeOpusStream : IRadioStreamSource
    {
        private readonly string url;
        private readonly object sync = new object();
        private readonly ManualResetEventSlim readyEvent = new ManualResetEventSlim(false);

        private Thread thread;
        private HttpWebRequest request;
        private HttpWebResponse response;
        private Stream netStream;

        private float[] ring;
        private int ringRead;
        private int ringWrite;
        private int ringCount;

        private volatile bool stopRequested;
        private volatile bool ready;
        private volatile bool ended;
        private volatile string error;

        private readonly double startSeconds;
        private readonly double targetMs;
        private double timeScaleMs = 1.0;
        private bool seekComplete;
        private double startedAtSec = -1;
        private long consumedFrames;
        private long skippedFrames;
        private long pendingSkipFrames;
        private long segmentDataStart;
        private bool rangeAttempted;

        private sealed class CuePoint
        {
            public double TimeMs;
            public long ClusterPos;
        }
        private readonly List<CuePoint> cues = new List<CuePoint>();

        public int Channels { get; private set; }
        public int SampleRate { get; private set; }
        public double PositionSeconds
        {
            get
            {
                double basePos = startedAtSec >= 0 ? startedAtSec : Math.Max(0, startSeconds);
                long total = System.Threading.Interlocked.Read(ref consumedFrames) + System.Threading.Interlocked.Read(ref skippedFrames);
                return basePos + total / (double)Math.Max(1, SampleRate);
            }
        }

        /// <summary>Drops upcoming decoded audio to catch up with the station broadcast clock.</summary>
        public void SkipAhead(double seconds)
        {
            if (seconds <= 0.05) return;
            long frames = (long)(seconds * 48000.0);
            long current = System.Threading.Interlocked.Read(ref pendingSkipFrames);
            if (current > 0) return;
            System.Threading.Interlocked.Exchange(ref pendingSkipFrames, frames);
        }
        public bool IsReady { get { return ready; } }
        public bool HasEnded { get { return ended; } }
        public bool IsDrained
        {
            get
            {
                lock (sync)
                {
                    return ended && ringCount == 0;
                }
            }
        }
        public string Error { get { return error; } }

        public YouTubeOpusStream(string url, double startSeconds = 0)
        {
            this.url = url;
            this.startSeconds = Math.Max(0, startSeconds);
            targetMs = this.startSeconds * 1000.0;
            seekComplete = this.startSeconds <= 0.5;
            Channels = 2;
            SampleRate = 48000;
        }

        public void Start()
        {
            thread = new Thread(() => Run());
            thread.IsBackground = true;
            thread.Name = "CustomRadioYouTube";
            thread.Start();
        }

        private void Run()
        {
            OpusDecoder decoder = null;
            int channels = 2;
            int preSkip = 0;
            int preSkipRemaining = 0;
            int trackNumber = 1;
            bool haveTrack = false;
            long totalFramesWritten = 0;
            try
            {
                EbmlStreamReader reader;
                if (!OpenRequest(-1, out reader)) return;

                long id, size;
                // EBML header
                if (!reader.ReadHeader(out id, out size)) { error = "empty WebM response"; return; }
                if (id != 0x1A45DFA3L)
                {
                    error = "not a WebM stream (missing EBML header)";
                    return;
                }
                if (size >= 0) reader.Skip(size);

                if (!reader.ReadHeader(out id, out size) || id != 0x18538067L)
                {
                    error = "not a WebM stream (missing Segment)";
                    return;
                }
                segmentDataStart = reader.Position;
                long segmentEnd = size >= 0 ? reader.Position + size : long.MaxValue;

                while (!stopRequested && reader.Position < segmentEnd)
                {
                    if (!reader.ReadHeader(out id, out size)) break;

                    if (id == 0x1F43B675L) // Cluster
                    {
                        // If seeking, use the WebM Cues index to jump via an HTTP Range request
                        // to the cluster at or before the target position.
                        if (!seekComplete && !rangeAttempted && targetMs > 750.0 &&
                            cues.Count > 0 && segmentDataStart > 0)
                        {
                            rangeAttempted = true;
                            CuePoint chosen = null;
                            for (int i = 0; i < cues.Count; i++)
                            {
                                if (cues[i].TimeMs <= targetMs && (chosen == null || cues[i].TimeMs > chosen.TimeMs))
                                    chosen = cues[i];
                            }
                            if (chosen == null) chosen = cues[0];
                            long fileOffset = segmentDataStart + chosen.ClusterPos;
                            EbmlStreamReader ranged;
                            if (OpenRequest(fileOffset, out ranged))
                            {
                                reader = ranged;
                                decoder = new OpusDecoder(48000, channels);
                                preSkipRemaining = 0;
                                startedAtSec = -1;
                                continue;
                            }
                        }
                        long clusterEnd = size >= 0 ? reader.Position + size : long.MaxValue;
                        double clusterTimeMs = 0;
                        ReadCluster(reader, clusterEnd, ref decoder, channels, trackNumber, ref preSkipRemaining,
                            ref totalFramesWritten, ref clusterTimeMs, ref reader);
                        continue;
                    }
                    if (id == 0x1654AE6BL) // Tracks
                    {
                        if (size < 0 || size > 4 * 1024 * 1024) { error = "invalid Tracks element"; return; }
                        byte[] tracks = reader.ReadBytes((int)size);
                        ParseTracks(tracks, ref channels, ref preSkip, ref trackNumber, ref haveTrack);
                        if (!haveTrack) { error = "no Opus audio track in WebM stream"; return; }
                        Channels = channels;
                        SampleRate = 48000;
                        preSkipRemaining = preSkip;
                        decoder = new OpusDecoder(48000, channels);
                        int capacity = SampleRate * Channels * 8; // 8 seconds of PCM headroom
                        lock (sync) { ring = new float[capacity]; ringRead = 0; ringWrite = 0; ringCount = 0; }
                        continue;
                    }
                    if (id == 0x1549A966L) // Info
                    {
                        if (size >= 0 && size <= 64 * 1024)
                        {
                            byte[] info = reader.ReadBytes((int)size);
                            ParseInfo(info);
                            continue;
                        }
                    }
                    if (id == 0x1C53BB6BL) // Cues
                    {
                        if (size >= 0 && size <= 1024 * 1024)
                        {
                            byte[] cueData = reader.ReadBytes((int)size);
                            ParseCues(cueData);
                            continue;
                        }
                    }
                    if (!reader.Skip(size)) break;
                }

                ended = true;
            }
            catch (Exception ex)
            {
                if (!stopRequested) error = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                CloseRequest();
                if (!ready && !stopRequested && error == null)
                {
                    // Very short stream: allow playing what was decoded.
                    lock (sync) { if (ring != null) { ready = true; } }
                }
                readyEvent.Set();
            }
        }

        private bool OpenRequest(long rangeStart, out EbmlStreamReader reader)
        {
            reader = null;
            CloseRequest();
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                request = req;
                req.Method = "GET";
                req.UserAgent = "Mozilla/5.0";
                req.Accept = "*/*";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 30000;
                req.KeepAlive = true;
                req.AllowReadStreamBuffering = false;
                if (rangeStart >= 0) req.AddRange(rangeStart);

                HttpWebResponse resp = (HttpWebResponse)req.GetResponse();
                response = resp;
                if ((int)resp.StatusCode >= 400)
                {
                    error = "HTTP " + (int)resp.StatusCode + " " + resp.StatusDescription;
                    return false;
                }
                if (rangeStart >= 0 && resp.StatusCode != HttpStatusCode.PartialContent)
                {
                    error = "server ignored Range seek request (HTTP " + (int)resp.StatusCode + ")";
                    return false;
                }
                netStream = resp.GetResponseStream();
                if (netStream == null)
                {
                    error = "empty audio response";
                    return false;
                }
                reader = new EbmlStreamReader(netStream);
                return true;
            }
            catch (Exception ex)
            {
                if (!stopRequested) error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        private void CloseRequest()
        {
            try { if (netStream != null) netStream.Close(); } catch { }
            try { if (response != null) response.Close(); } catch { }
            try { if (request != null) request.Abort(); } catch { }
            netStream = null;
            response = null;
            request = null;
        }

        private void ParseInfo(byte[] info)
        {
            int p = 0;
            while (p < info.Length)
            {
                long id, size;
                int hlen = ReadElementHeader(info, ref p, out id, out size);
                if (hlen <= 0 || size < 0 || p + (int)size > info.Length) break;
                if (id == 0x2AD7B1L)
                {
                    long ns = 0;
                    for (int i = 0; i < (int)size && i < 8; i++) ns = (ns << 8) | info[p + i];
                    if (ns > 0) timeScaleMs = ns / 1000000.0;
                }
                p += (int)size;
            }
        }

        private void ParseCues(byte[] data)
        {
            try
            {
                int p = 0;
                while (p < data.Length)
                {
                    long id, size;
                    int hlen = ReadElementHeader(data, ref p, out id, out size);
                    if (hlen <= 0 || size < 0 || p + (int)size > data.Length) break;
                    if (id == 0xBBL) // CuePoint
                    {
                        long timeCode = -1;
                        long clusterPos = -1;
                        int q = p, end = p + (int)size;
                        while (q < end)
                        {
                            long cid, csize;
                            int chlen = ReadElementHeader(data, ref q, out cid, out csize);
                            if (chlen <= 0 || csize < 0 || q + (int)csize > end) break;
                            if (cid == 0xB3L) timeCode = ReadUIntBE(data, q, (int)csize);
                            else if (cid == 0xB7L)
                            {
                                int r = q, rend = q + (int)csize;
                                while (r < rend)
                                {
                                    long xid, xsize;
                                    int xlen = ReadElementHeader(data, ref r, out xid, out xsize);
                                    if (xlen <= 0 || xsize < 0 || r + (int)xsize > rend) break;
                                    if (xid == 0xF1L) clusterPos = ReadUIntBE(data, r, (int)xsize);
                                    r += (int)xsize;
                                }
                            }
                            q += (int)csize;
                        }
                        if (timeCode >= 0 && clusterPos >= 0)
                        {
                            cues.Add(new CuePoint { TimeMs = timeCode * timeScaleMs, ClusterPos = clusterPos });
                        }
                    }
                    p += (int)size;
                }
            }
            catch { }
        }

        private void ReadCluster(EbmlStreamReader reader, long clusterEnd, ref OpusDecoder decoder, int channels,
            int trackNumber, ref int preSkipRemaining, ref long totalFramesWritten, ref double clusterTimeMs,
            ref EbmlStreamReader currentReader)
        {
            // For unknown-size clusters, stop at the next Segment-level element.
            while (!stopRequested)
            {
                if (clusterEnd != long.MaxValue && reader.Position >= clusterEnd) break;
                long id, size;
                if (clusterEnd == long.MaxValue)
                {
                    if (!reader.PeekHeader(out id, out _)) break;
                    if (IsSegmentChild(id)) break;
                }
                if (!reader.ReadHeader(out id, out size)) break;
                if (id == 0xE7L) // Cluster Timestamp
                {
                    if (size >= 0 && size <= 8)
                    {
                        byte[] ts = reader.ReadBytes((int)size);
                        clusterTimeMs = ReadUIntBE(ts, 0, (int)size) * timeScaleMs;
                    }
                    else if (!reader.Skip(size)) break;
                    continue;
                }
                if (id == 0xA3L) // SimpleBlock
                {
                    if (size < 0 || size > 16 * 1024 * 1024) { error = "invalid SimpleBlock size"; return; }
                    byte[] block = reader.ReadBytes((int)size);
                    if (decoder != null)
                    {
                        ParseBlockAndDecode(block, decoder, channels, trackNumber, clusterTimeMs,
                            ref preSkipRemaining, ref totalFramesWritten);
                    }
                }
                else if (id == 0xA0L) // BlockGroup
                {
                    if (size < 0 || size > 16 * 1024 * 1024) { error = "invalid BlockGroup size"; return; }
                    byte[] group = reader.ReadBytes((int)size);
                    if (decoder != null)
                    {
                        ParseBlockGroupAndDecode(group, decoder, channels, trackNumber, clusterTimeMs,
                            ref preSkipRemaining, ref totalFramesWritten);
                    }
                }
                else if (!reader.Skip(size))
                {
                    break;
                }
            }
        }

        private static bool IsSegmentChild(long id)
        {
            return id == 0x1F43B675L || id == 0x1C53BB6BL || id == 0x1654AE6BL || id == 0x1549A966L ||
                   id == 0x114D9B74L || id == 0x1254C367L;
        }

        private void ParseBlockGroupAndDecode(byte[] group, OpusDecoder decoder, int channels, int trackNumber,
            double clusterTimeMs, ref int preSkipRemaining, ref long totalFramesWritten)
        {
            int p = 0;
            while (p < group.Length)
            {
                long id, size;
                int headerLen = ReadElementHeader(group, ref p, out id, out size);
                if (headerLen <= 0) break;
                if (size < 0 || p + (int)size > group.Length) break;
                if (id == 0xA1L && decoder != null)
                {
                    byte[] block = new byte[(int)size];
                    Buffer.BlockCopy(group, p, block, 0, (int)size);
                    ParseBlockAndDecode(block, decoder, channels, trackNumber, clusterTimeMs,
                        ref preSkipRemaining, ref totalFramesWritten);
                }
                p += (int)size;
            }
        }

        private void ParseTracks(byte[] tracks, ref int channels, ref int preSkip, ref int trackNumber, ref bool haveTrack)
        {
            int p = 0;
            while (p < tracks.Length)
            {
                long id, size;
                int headerLen = ReadElementHeader(tracks, ref p, out id, out size);
                if (headerLen <= 0) break;
                if (size < 0 || p + (int)size > tracks.Length) break;
                if (id == 0xAEL) // TrackEntry
                {
                    int tnum = 0, ttype = 0, ch = 2, pskip = 0;
                    string codec = "";
                    int q = p, aEnd = p + (int)size;
                    while (q < aEnd)
                    {
                        long cid, csize;
                        int chlen = ReadElementHeader(tracks, ref q, out cid, out csize);
                        if (chlen <= 0 || csize < 0 || q + (int)csize > aEnd) break;
                        if (cid == 0xD7L) tnum = ReadIntBE(tracks, q, (int)csize);
                        else if (cid == 0x83L) ttype = ReadIntBE(tracks, q, (int)csize);
                        else if (cid == 0x86L) codec = Encoding.ASCII.GetString(tracks, q, (int)csize);
                        else if (cid == 0x63A2L) ParseOpusHead(tracks, q, (int)csize, ref ch, ref pskip);
                        else if (cid == 0xE1L) ParseAudioElement(tracks, q, q + (int)csize, ref ch);
                        q += (int)csize;
                    }
                    if (ttype == 2 && string.Equals(codec, "A_OPUS", StringComparison.OrdinalIgnoreCase) && !haveTrack)
                    {
                        trackNumber = tnum;
                        channels = Math.Max(1, Math.Min(2, ch));
                        preSkip = pskip;
                        haveTrack = true;
                    }
                }
                p += (int)size;
            }
        }

        private static void ParseAudioElement(byte[] data, int start, int end, ref int channels)
        {
            int q = start;
            while (q < end)
            {
                long id, size;
                int hlen = ReadElementHeader(data, ref q, out id, out size);
                if (hlen <= 0 || size < 0 || q + (int)size > end) break;
                if (id == 0x9FL) channels = ReadIntBE(data, q, (int)size);
                q += (int)size;
            }
        }

        private static void ParseOpusHead(byte[] data, int off, int len, ref int channels, ref int preSkip)
        {
            if (len >= 19 && data[off] == 'O' && data[off + 1] == 'p' && data[off + 2] == 'u' && data[off + 3] == 's')
            {
                channels = data[off + 9];
                preSkip = data[off + 10] | (data[off + 11] << 8);
            }
        }

        private static long ReadUIntBE(byte[] data, int off, int len)
        {
            long v = 0;
            for (int i = 0; i < len && i < 8; i++) v = (v << 8) | data[off + i];
            return v;
        }

        private static int ReadIntBE(byte[] data, int off, int len)
        {
            int v = 0;
            for (int i = 0; i < len && i < 4; i++) v = (v << 8) | data[off + i];
            return v;
        }

        private void ParseBlockAndDecode(byte[] block, OpusDecoder decoder, int channels, int trackNumber,
            double clusterTimeMs, ref int preSkipRemaining, ref long totalFramesWritten)
        {
            if (block == null || block.Length < 4) return;
            int p = 0;
            int track = ReadVintValue(block, ref p);
            if (p + 3 > block.Length) return;
            short relativeTimestamp = (short)((block[p] << 8) | block[p + 1]);
            p += 2;
            byte flags = block[p++];
            if (track != trackNumber) return;
            double blockTimeMs = clusterTimeMs + relativeTimestamp * timeScaleMs;
            int lacing = (flags >> 1) & 3;
            var packets = new List<ArraySegment<byte>>();
            if (lacing == 0)
            {
                packets.Add(new ArraySegment<byte>(block, p, block.Length - p));
            }
            else
            {
                int nf = block[p++] + 1;
                if (lacing == 1)
                {
                    int used = 0;
                    var sizes = new List<int>();
                    for (int i = 0; i < nf - 1 && p < block.Length; i++)
                    {
                        int sz = 0, b;
                        do { b = block[p++]; sz += b; } while (b == 255 && p < block.Length);
                        sizes.Add(sz); used += sz;
                    }
                    sizes.Add(block.Length - p - used);
                    int off = p;
                    foreach (int sz in sizes) { if (sz > 0) packets.Add(new ArraySegment<byte>(block, off, Math.Min(sz, block.Length - off))); off += sz; }
                }
                else if (lacing == 2)
                {
                    int total = block.Length - p;
                    int each = total / nf;
                    int off = p;
                    for (int i = 0; i < nf; i++) { packets.Add(new ArraySegment<byte>(block, off, each)); off += each; }
                }
                else
                {
                    packets.Add(new ArraySegment<byte>(block, p, block.Length - p));
                }
            }

            float[] pcm = new float[5760 * channels];
            foreach (var pk in packets)
            {
                if (stopRequested) return;
                if (pk.Count <= 0) continue;
                int frames = decoder.Decode(block, pk.Offset, pk.Count, pcm, 0, 5760);
                if (frames <= 0) continue;
                int startFrame = 0;
                if (preSkipRemaining > 0)
                {
                    int skip = Math.Min(frames, preSkipRemaining);
                    preSkipRemaining -= skip;
                    startFrame = skip;
                }
                if (!seekComplete)
                {
                    double deltaMs = targetMs - blockTimeMs;
                    if (deltaMs > 0)
                    {
                        int drop = (int)Math.Ceiling(deltaMs * 48.0);
                        if (drop >= frames - startFrame)
                        {
                            continue;
                        }
                        startFrame += drop;
                    }
                    seekComplete = true;
                    startedAtSec = (blockTimeMs + startFrame * 1000.0 / 48.0) / 1000.0;
                }
                if (startedAtSec < 0)
                {
                    startedAtSec = (blockTimeMs + startFrame * 1000.0 / 48.0) / 1000.0;
                }
                int outFrames = frames - startFrame;
                if (outFrames <= 0) continue;
                long pendingSkip = System.Threading.Interlocked.Read(ref pendingSkipFrames);
                if (pendingSkip > 0)
                {
                    int skip = (int)Math.Min(pendingSkip, outFrames);
                    System.Threading.Interlocked.Add(ref pendingSkipFrames, -skip);
                    System.Threading.Interlocked.Add(ref skippedFrames, skip);
                    startFrame += skip;
                    outFrames -= skip;
                    if (outFrames <= 0) continue;
                }
                WriteRing(pcm, startFrame * channels, outFrames * channels);
                totalFramesWritten += outFrames;
                if (!ready && !stopRequested && totalFramesWritten >= SampleRate * 2)
                {
                    ready = true;
                    readyEvent.Set();
                }
            }
        }

        private static int ReadVintValue(byte[] data, ref int pos)
        {
            if (pos >= data.Length) return 0;
            byte b = data[pos++];
            int mask = 0x80, len = 1;
            while (len <= 8 && (b & mask) == 0) { mask >>= 1; len++; }
            if (len > 8) return 0;
            int val = b & (mask - 1);
            for (int i = 1; i < len && pos < data.Length; i++) val = (val << 8) | data[pos++];
            return val;
        }

        private static int ReadElementHeader(byte[] data, ref int pos, out long id, out long size)
        {
            id = 0; size = 0;
            if (pos >= data.Length) return 0;
            int start = pos;
            byte b = data[pos++];
            int mask = 0x80, len = 1;
            while (len <= 4 && (b & mask) == 0) { mask >>= 1; len++; }
            if (len > 4) return 0;
            id = b;
            for (int i = 1; i < len; i++) { if (pos >= data.Length) return 0; id = (id << 8) | data[pos++]; }
            if (pos >= data.Length) return 0;
            byte sb = data[pos++];
            int smask = 0x80, slen = 1;
            while (slen <= 8 && (sb & smask) == 0) { smask >>= 1; slen++; }
            if (slen > 8) return 0;
            long val = sb & (smask - 1);
            bool allOnes = val == (smask - 1);
            for (int i = 1; i < slen; i++)
            {
                if (pos >= data.Length) return 0;
                byte x = data[pos++];
                val = (val << 8) | x;
                allOnes = allOnes && x == 0xFF;
            }
            size = allOnes ? -1 : val;
            return pos - start;
        }

        private void WriteRing(float[] data, int offset, int count)
        {
            int done = 0;
            while (done < count && !stopRequested)
            {
                int n = 0;
                lock (sync)
                {
                    if (ring != null)
                    {
                        int space = ring.Length - ringCount;
                        n = Math.Min(space, count - done);
                        for (int i = 0; i < n; i++)
                        {
                            ring[ringWrite] = data[offset + done + i];
                            ringWrite++;
                            if (ringWrite >= ring.Length) ringWrite = 0;
                        }
                        ringCount += n;
                    }
                }
                done += n;
                if (done < count && !stopRequested) Thread.Sleep(5);
            }
        }

        public bool WaitReady(int timeoutMs)
        {
            if (!readyEvent.Wait(timeoutMs)) return false;
            return ready && error == null;
        }

        public AudioClip CreateClip()
        {
            if (Channels <= 0 || SampleRate <= 0) return null;
            return AudioClip.Create("CustomRadioYouTube", SampleRate * 5, Channels, SampleRate, true, OnAudioRead);
        }

        private void OnAudioRead(float[] data)
        {
            lock (sync)
            {
                if (ring == null || stopRequested)
                {
                    Array.Clear(data, 0, data.Length);
                    return;
                }
                int n = Math.Min(data.Length, ringCount);
                for (int i = 0; i < n; i++)
                {
                    data[i] = ring[ringRead];
                    ringRead++;
                    if (ringRead >= ring.Length) ringRead = 0;
                }
                ringCount -= n;
                if (n < data.Length) Array.Clear(data, n, data.Length - n);
                System.Threading.Interlocked.Add(ref consumedFrames, data.Length / Math.Max(1, Channels));
            }
        }

        public void Dispose()
        {
            stopRequested = true;
            CloseRequest();
            readyEvent.Set();
        }
    }

    internal sealed class EbmlStreamReader
    {
        private readonly Stream stream;
        private long position;
        private bool hasPending;
        private long pendingId;
        private long pendingSize;
        private readonly byte[] scratch = new byte[64 * 1024];

        public long Position { get { return position; } set { position = value; } }

        public EbmlStreamReader(Stream stream)
        {
            this.stream = stream;
        }

        private int ReadByteOrEof()
        {
            int b = stream.ReadByte();
            if (b >= 0) position++;
            return b;
        }

        public bool ReadHeader(out long id, out long size)
        {
            if (hasPending)
            {
                hasPending = false;
                id = pendingId;
                size = pendingSize;
                return true;
            }
            return ReadHeaderFresh(out id, out size);
        }

        public bool PeekHeader(out long id, out long size)
        {
            if (hasPending)
            {
                id = pendingId;
                size = pendingSize;
                return true;
            }
            if (!ReadHeaderFresh(out id, out size)) return false;
            hasPending = true;
            pendingId = id;
            pendingSize = size;
            return true;
        }

        private bool ReadHeaderFresh(out long id, out long size)
        {
            id = 0; size = 0;
            int b = ReadByteOrEof();
            if (b < 0) return false;
            int mask = 0x80, len = 1;
            while (len <= 4 && (b & mask) == 0) { mask >>= 1; len++; }
            if (len > 4) return false;
            id = b;
            for (int i = 1; i < len; i++)
            {
                int x = ReadByteOrEof();
                if (x < 0) return false;
                id = (id << 8) | (uint)x;
            }
            int sb = ReadByteOrEof();
            if (sb < 0) return false;
            int smask = 0x80, slen = 1;
            while (slen <= 8 && (sb & smask) == 0) { smask >>= 1; slen++; }
            if (slen > 8) return false;
            long val = sb & (smask - 1);
            bool allOnes = val == (smask - 1);
            for (int i = 1; i < slen; i++)
            {
                int x = ReadByteOrEof();
                if (x < 0) return false;
                val = (val << 8) | (long)x;
                allOnes = allOnes && x == 0xFF;
            }
            size = allOnes ? -1 : val;
            return true;
        }

        public byte[] ReadBytes(int count)
        {
            byte[] buffer = new byte[count];
            int done = 0;
            while (done < count)
            {
                int n = stream.Read(buffer, done, count - done);
                if (n <= 0) throw new EndOfStreamException("unexpected end of stream");
                done += n;
                position += n;
            }
            return buffer;
        }

        public bool Skip(long count)
        {
            if (count < 0) return false;
            long remaining = count;
            while (remaining > 0)
            {
                int want = (int)Math.Min(remaining, scratch.Length);
                int n = stream.Read(scratch, 0, want);
                if (n <= 0) return false;
                remaining -= n;
                position += n;
            }
            return true;
        }
    }
}
