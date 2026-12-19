using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using Concentus.Structs;
using NLayer;
using SharpJaad.AAC;
using UnityEngine;

namespace CustomRadio
{
    /// <summary>
    /// Decodes live internet radio streams. Sniffs the codec from the first bytes and uses:
    /// Ogg Vorbis (NVorbis), Ogg Opus (Concentus), MP3 (NLayer), or ADTS AAC (SharpJaad).
    /// Reconnects transparently when an upstream server drops the connection, keeping
    /// already-buffered audio so short server-side cutoffs do not interrupt playback.
    /// </summary>
    internal sealed class LiveRadioStream : IRadioStreamSource
    {
        private readonly string url;
        private readonly bool isLocalFile;
        private readonly string localFilePath;
        private readonly double initialStartSeconds;
        private double localDurationSeconds;
        private double localStartOffsetSeconds;
        private long localFramesPlayed;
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
        private long framesWritten;

        private volatile bool stopRequested;
        private volatile bool ready;
        private volatile bool ended;
        private volatile string error;

        public string CodecName { get; private set; }
        public int Channels { get; private set; }
        public int SampleRate { get; private set; }
        public bool IsLocalFile { get { return isLocalFile; } }
        public double PositionSeconds
        {
            get
            {
                if (!isLocalFile) return 0;
                double played = (double)System.Threading.Interlocked.Read(ref localFramesPlayed) / Math.Max(1, SampleRate);
                return WrapLocalPosition(localStartOffsetSeconds + played);
            }
        }
        private double WrapLocalPosition(double pos)
        {
            if (localDurationSeconds > 0.1)
            {
                pos %= localDurationSeconds;
                if (pos < 0) pos += localDurationSeconds;
            }
            return Math.Max(0, pos);
        }
        public bool IsReady { get { return ready; } }
        public bool HasEnded { get { return ended; } }
        public bool IsDrained { get { return false; } }
        public string Error { get { return error; } }

        public LiveRadioStream(string url)
        {
            this.url = url;
            isLocalFile = false;
            CodecName = "unknown";
        }

        /// <summary>Streams a local audio file (e.g. a long .ogg) from disk, optionally resuming and looping it.</summary>
        public LiveRadioStream(string localFilePath, bool localFile, double startSeconds = 0)
        {
            this.localFilePath = localFilePath;
            isLocalFile = localFile;
            CodecName = "unknown";
            initialStartSeconds = Math.Max(0, startSeconds);
        }

        public void Start()
        {
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "CustomRadioLive";
            thread.Start();
        }

        /// <summary>
        /// Local Ogg Vorbis files use a seekable FileStream + NVorbis reader so playback can
        /// resume at a saved position, loop seamlessly, and start without loading the file.
        /// Returns false for other local codecs (they fall through to the streaming decoder).
        /// </summary>
        private bool TryRunLocalVorbis()
        {
            try
            {
                string detected;
                int startPos;
                using (FileStream probe = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan))
                {
                    byte[] prefix = new byte[4096];
                    int len = probe.Read(prefix, 0, prefix.Length);
                    if (!DetectCodec(prefix, len, out detected, out startPos) || detected != "Ogg Vorbis")
                    {
                        return false;
                    }
                }

                CodecName = "Ogg Vorbis";
                Stream fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
                var reader = new NVorbis.VorbisReader(fs, true);
                localDurationSeconds = Math.Max(0, reader.TotalTime.TotalSeconds);
                EnsureFormat(reader.Channels, reader.SampleRate);
                double start = WrapLocalPosition(initialStartSeconds);
                if (start > 0.05)
                {
                    try { reader.SeekTo(TimeSpan.FromSeconds(start)); }
                    catch { start = 0; }
                }
                localStartOffsetSeconds = start;
                int chunk = 4096 * Channels;
                float[] buffer = new float[chunk];
                while (!stopRequested)
                {
                    int n;
                    try { n = reader.ReadSamples(buffer, 0, chunk); }
                    catch { break; }
                    if (n <= 0)
                    {
                        // End of file: seek back to the start and keep streaming into the ring.
                        try { reader.SeekTo(TimeSpan.Zero); }
                        catch { break; }
                        try { n = reader.ReadSamples(buffer, 0, chunk); }
                        catch { break; }
                        if (n <= 0) break;
                    }
                    WritePcm(buffer, 0, n);
                }
                try { reader.Dispose(); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                if (!stopRequested) error = ex.GetType().Name + ": " + ex.Message;
                return true;
            }
        }

        private void Run()
        {
            if (isLocalFile && TryRunLocalVorbis()) return;
            string codec = null;
            int failures = 0;
            Exception lastEx = null;
            try
            {
                while (!stopRequested)
                {
                    try
                    {
                        OpenCurrentRequest();
                    }
                    catch (Exception ex)
                    {
                        if (stopRequested) break;
                        lastEx = ex;
                        failures++;
                        if (codec == null || failures >= 5) throw lastEx;
                        Thread.Sleep(500);
                        continue;
                    }

                    byte[] prefix;
                    int prefixLen;
                    try
                    {
                        prefix = ReadPrefixBytes(out prefixLen);
                    }
                    catch (Exception ex)
                    {
                        if (stopRequested) break;
                        lastEx = ex;
                        CloseCurrent();
                        failures++;
                        if (codec == null || failures >= 5) throw lastEx;
                        Thread.Sleep(500);
                        continue;
                    }
                    if (prefixLen == 0)
                    {
                        lastEx = new IOException("stream closed before sending data");
                        CloseCurrent();
                        failures++;
                        if (codec == null || failures >= 5) throw lastEx;
                        Thread.Sleep(500);
                        continue;
                    }

                    string detected;
                    int startPos;
                    if (!DetectCodec(prefix, prefixLen, out detected, out startPos))
                    {
                        lastEx = new InvalidDataException("unsupported or unrecognized stream codec");
                        CloseCurrent();
                        failures++;
                        if (codec == null || failures >= 5) throw lastEx;
                        Thread.Sleep(500);
                        continue;
                    }

                    if (codec == null)
                    {
                        codec = detected;
                        CodecName = codec;
                    }
                    else if (detected != codec)
                    {
                        lastEx = new InvalidDataException("stream codec changed from " + codec + " to " + detected);
                        CloseCurrent();
                        failures++;
                        if (failures >= 5) throw lastEx;
                        Thread.Sleep(500);
                        continue;
                    }

                    long beforeFrames = framesWritten;
                    try
                    {
                        Stream ps = new PrefixStream(prefix, startPos, prefixLen, netStream);
                        if (codec == "Ogg Vorbis") DecodeVorbis(ps);
                        else if (codec == "Ogg Opus") DecodeOggOpus(ps);
                        else if (codec == "MP3") DecodeMp3(ps);
                        else if (codec == "AAC") DecodeAac(ps);
                    }
                    catch (Exception ex)
                    {
                        if (stopRequested) break;
                        lastEx = ex;
                    }
                    if (stopRequested) break;

                    CloseCurrent();

                    if (framesWritten > beforeFrames)
                    {
                        failures = 0;
                    }
                    else
                    {
                        failures++;
                        if (failures >= 5)
                        {
                            throw lastEx ?? new IOException("stream produced no audio");
                        }
                        if (ring == null)
                        {
                            Thread.Sleep(700);
                            continue;
                        }
                    }

                    // Keep playing what we already buffered and reconnect near the live edge
                    // once the buffer is nearly drained. This makes servers that drop each
                    // connection after a short burst (e.g. scenestream.io) play continuously.
                    WaitForBufferedBelow(0.9);
                    if (stopRequested) break;
                    Thread.Sleep(50);
                }
            }
            catch (Exception ex)
            {
                if (!stopRequested)
                {
                    Exception shown = lastEx ?? ex;
                    error = shown.GetType().Name + ": " + shown.Message;
                }
            }
            finally
            {
                CloseCurrent();
                readyEvent.Set();
            }
        }

        private void OpenCurrentRequest()
        {
            CloseCurrent();
            if (isLocalFile)
            {
                netStream = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.SequentialScan);
                return;
            }
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            request = req;
            req.Method = "GET";
            req.UserAgent = "CustomRadio/1.2";
            req.Accept = "*/*";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 30000;
            req.KeepAlive = true;
            req.AllowReadStreamBuffering = false;

            HttpWebResponse resp = (HttpWebResponse)req.GetResponse();
            response = resp;
            if ((int)resp.StatusCode >= 400)
            {
                throw new WebException("HTTP " + (int)resp.StatusCode + " " + resp.StatusDescription);
            }
            netStream = resp.GetResponseStream();
            if (netStream == null) throw new IOException("empty response");
        }

        private void CloseCurrent()
        {
            try { if (netStream != null) netStream.Close(); } catch { }
            try { if (response != null) response.Close(); } catch { }
            try { if (request != null) request.Abort(); } catch { }
            netStream = null;
            response = null;
            request = null;
        }

        private byte[] ReadPrefixBytes(out int prefixLen)
        {
            byte[] prefix = new byte[4096];
            int len = 0;
            while (len < prefix.Length && !stopRequested)
            {
                int n = netStream.Read(prefix, len, prefix.Length - len);
                if (n <= 0) break;
                len += n;
            }
            prefixLen = len;
            return prefix;
        }

        private static bool DetectCodec(byte[] prefix, int prefixLen, out string codec, out int startPos)
        {
            codec = null;
            startPos = 0;
            int oggPos = IndexOf(prefix, prefixLen, Encoding.ASCII.GetBytes("OggS"));
            if (oggPos >= 0)
            {
                int opusPos = IndexOf(prefix, prefixLen, Encoding.ASCII.GetBytes("OpusHead"));
                codec = opusPos >= 0 ? "Ogg Opus" : "Ogg Vorbis";
                startPos = oggPos;
                return true;
            }
            if (StartsWith(prefix, prefixLen, Encoding.ASCII.GetBytes("ID3")))
            {
                codec = "MP3";
                startPos = 0;
                return true;
            }
            int mp3Pos = FindMpegSync(prefix, prefixLen);
            int aacPos = FindAdtsSync(prefix, prefixLen);
            if (mp3Pos >= 0 && (aacPos < 0 || mp3Pos <= aacPos))
            {
                codec = "MP3";
                startPos = 0;
                return true;
            }
            if (aacPos >= 0)
            {
                codec = "AAC";
                startPos = aacPos;
                return true;
            }
            return false;
        }

        private void SetFormat(int channels, int sampleRate)
        {
            if (channels <= 0 || sampleRate <= 0) throw new InvalidDataException("invalid audio format");
            Channels = channels;
            SampleRate = sampleRate;
            int capacity = SampleRate * Channels * 8;
            lock (sync)
            {
                ring = new float[capacity];
                ringRead = 0;
                ringWrite = 0;
                ringCount = 0;
                framesWritten = 0;
            }
        }

        private void EnsureFormat(int channels, int sampleRate)
        {
            if (ring == null) SetFormat(channels, sampleRate);
            else if (channels > 0 && sampleRate > 0)
            {
                // Same stream on reconnect; keep the existing ring untouched.
                Channels = channels;
                SampleRate = sampleRate;
            }
        }

        private void WaitForBufferedBelow(double seconds)
        {
            if (Channels <= 0 || SampleRate <= 0 || ring == null) return;
            double threshold = seconds * Channels * SampleRate;
            while (!stopRequested)
            {
                int count = 0;
                lock (sync)
                {
                    if (ring == null) return;
                    count = ringCount;
                }
                if (count <= threshold) return;
                Thread.Sleep(50);
            }
        }

        private void WritePcm(float[] data, int offset, int count)
        {
            if (ring == null || count <= 0) return;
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
            framesWritten += count / Channels;
            if (!ready && !stopRequested && framesWritten >= SampleRate * 3 / 2)
            {
                ready = true;
                readyEvent.Set();
            }
        }

        private void DecodeVorbis(Stream stream)
        {
            var reader = new NVorbis.VorbisReader(stream, true);
            EnsureFormat(reader.Channels, reader.SampleRate);
            int chunk = 4096 * Channels;
            float[] buffer = new float[chunk];
            while (!stopRequested)
            {
                int n = reader.ReadSamples(buffer, 0, chunk);
                if (n <= 0) break;
                WritePcm(buffer, 0, n);
            }
            reader.Dispose();
        }

        private void DecodeOggOpus(Stream stream)
        {
            OpusDecoder decoder = null;
            var packet = new List<byte>();
            var pcm = new float[5760 * 2];
            int preSkipRemaining = 0;
            byte[] header = new byte[27];
            while (!stopRequested)
            {
                if (!ReadFull(stream, header, 27)) break;
                if (header[0] != (byte)'O' || header[1] != (byte)'g' || header[2] != (byte)'g' || header[3] != (byte)'S') break;
                int segs = header[26];
                byte[] segTable = new byte[segs];
                if (!ReadFull(stream, segTable, segs)) break;
                int payloadLen = 0;
                for (int i = 0; i < segs; i++) payloadLen += segTable[i];
                byte[] payload = new byte[payloadLen];
                if (!ReadFull(stream, payload, payloadLen)) break;
                int p = 0;
                for (int i = 0; i < segs; i++)
                {
                    int sl = segTable[i];
                    for (int k = 0; k < sl; k++) packet.Add(payload[p + k]);
                    p += sl;
                    if (sl < 255)
                    {
                        if (packet.Count >= 8 && Encoding.ASCII.GetString(packet.ToArray(), 0, 8) == "OpusHead")
                        {
                            int ch = packet.Count > 9 ? packet[9] : 0;
                            int preSkip = packet.Count > 11 ? (packet[10] | (packet[11] << 8)) : 0;
                            EnsureFormat(Math.Max(1, Math.Min(2, ch)), 48000);
                            decoder = new OpusDecoder(48000, Channels);
                            preSkipRemaining = preSkip;
                        }
                        else if (packet.Count >= 8 && Encoding.ASCII.GetString(packet.ToArray(), 0, 8) == "OpusTags")
                        {
                            // metadata packet
                        }
                        else if (decoder != null && packet.Count > 0)
                        {
                            try
                            {
                                int frames = decoder.Decode(packet.ToArray(), 0, packet.Count, pcm, 0, 5760);
                                if (frames > 0)
                                {
                                    int startFrame = 0;
                                    if (preSkipRemaining > 0)
                                    {
                                        int skip = Math.Min(frames, preSkipRemaining);
                                        preSkipRemaining -= skip;
                                        startFrame = skip;
                                    }
                                    int outFrames = frames - startFrame;
                                    if (outFrames > 0) WritePcm(pcm, startFrame * Channels, outFrames * Channels);
                                }
                            }
                            catch { }
                        }
                        packet.Clear();
                    }
                }
            }
        }

        private void DecodeMp3(Stream stream)
        {
            MpegFile mpeg = new MpegFile(stream);
            float[] buffer = new float[8192 * 2];
            bool formatSet = false;
            while (!stopRequested)
            {
                int n = mpeg.ReadSamples(buffer, 0, buffer.Length);
                if (n <= 0) break;
                if (!formatSet)
                {
                    if (mpeg.SampleRate <= 0 || mpeg.Channels <= 0) throw new InvalidDataException("could not read MP3 format");
                    EnsureFormat(mpeg.Channels, mpeg.SampleRate);
                    formatSet = true;
                }
                WritePcm(buffer, 0, n);
            }
        }

        private void DecodeAac(Stream stream)
        {
            byte[] header = new byte[7];
            byte[] payload = new byte[16384];
            SharpJaad.AAC.Decoder decoder = null;
            SampleBuffer sample = new SampleBuffer();
            float[] pcm = new float[8192 * 2];
            while (!stopRequested)
            {
                if (!ReadFull(stream, header, 7)) break;
                if (!(header[0] == 0xFF && (header[1] & 0xF6) == 0xF0))
                {
                    // Resync on the next ADTS sync word.
                    bool synced = false;
                    byte prev = header[0];
                    while (!stopRequested)
                    {
                        byte cur;
                        if (!ReadFull(stream, header, 1)) goto done;
                        cur = header[0];
                        if (prev == 0xFF && (cur & 0xF6) == 0xF0)
                        {
                            header[0] = 0xFF;
                            header[1] = cur;
                            if (!ReadFull(stream, header, 5, 2)) goto done;
                            synced = true;
                            break;
                        }
                        prev = cur;
                    }
                    if (!synced) goto done;
                }
                int profile = (header[2] >> 6) & 3;
                int sfIndex = (header[2] >> 2) & 0xF;
                int chConfig = ((header[2] & 1) << 2) | ((header[3] >> 6) & 3);
                int frameLength = ((header[3] & 3) << 11) | (header[4] << 3) | ((header[5] >> 5) & 7);
                int headerLength = (header[1] & 1) != 0 ? 7 : 9;
                if (frameLength <= headerLength || frameLength > payload.Length) goto done;
                if (decoder == null)
                {
                    var cfg = new DecoderConfig();
                    cfg.SetProfile((Profile)(profile + 1));
                    cfg.SetSampleFrequency((SampleFrequency)sfIndex);
                    cfg.SetChannelConfiguration((ChannelConfiguration)chConfig);
                    cfg.SetSBRPresent(false);
                    decoder = new SharpJaad.AAC.Decoder(cfg);
                }
                int extra = headerLength - 7;
                if (extra > 0)
                {
                    byte[] crc = new byte[extra];
                    if (!ReadFull(stream, crc, extra)) goto done;
                }
                int dataLen = frameLength - headerLength;
                if (!ReadFull(stream, payload, dataLen)) goto done;
                try
                {
                    decoder.DecodeFrame(payload, 0, dataLen, sample);
                    if (sample.Data == null || sample.Data.Length == 0) continue;
                    int channels = sample.Channels > 0 ? sample.Channels : chConfig;
                    int rate = sample.SampleRate > 0 ? sample.SampleRate : 0;
                    if (ring == null)
                    {
                        if (channels <= 0 || rate <= 0) continue;
                        SetFormat(channels, rate);
                    }
                    int frames = sample.Data.Length / 2 / Channels;
                    int floats = frames * Channels;
                    if (floats > pcm.Length) pcm = new float[floats];
                    for (int i = 0; i < floats; i++)
                    {
                        short s = (short)((sample.Data[i * 2] << 8) | sample.Data[i * 2 + 1]);
                        pcm[i] = s / 32768f;
                    }
                    WritePcm(pcm, 0, floats);
                }
                catch { }
            }
        done:
            ;
        }

        private static bool ReadFull(Stream stream, byte[] buffer, int count)
        {
            return ReadFull(stream, buffer, count, 0);
        }

        private static bool ReadFull(Stream stream, byte[] buffer, int count, int offset)
        {
            int done = 0;
            while (done < count)
            {
                int n = stream.Read(buffer, offset + done, count - done);
                if (n <= 0) return false;
                done += n;
            }
            return true;
        }

        private static int IndexOf(byte[] data, int len, byte[] pattern)
        {
            for (int i = 0; i <= len - pattern.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < pattern.Length; j++)
                {
                    if (data[i + j] != pattern[j]) { match = false; break; }
                }
                if (match) return i;
            }
            return -1;
        }

        private static bool StartsWith(byte[] data, int len, byte[] pattern)
        {
            if (len < pattern.Length) return false;
            for (int i = 0; i < pattern.Length; i++) if (data[i] != pattern[i]) return false;
            return true;
        }

        private static readonly int[] Rate441 = { 44100, 48000, 32000 };
        private static readonly int[] BitRateMpeg1Layer1 = { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448 };
        private static readonly int[] BitRateMpeg1Layer2 = { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384 };
        private static readonly int[] BitRateMpeg1Layer3 = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 };
        private static readonly int[] BitRateMpeg2Layer1 = { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256 };
        private static readonly int[] BitRateMpeg2Layer23 = { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 };

        private static bool TryReadMpegHeader(byte[] data, int len, int i, out int frameSize)
        {
            frameSize = 0;
            if (i < 0 || i + 3 >= len) return false;
            if (data[i] != 0xFF || (data[i + 1] & 0xE0) != 0xE0) return false;
            int version = (data[i + 1] >> 3) & 3; // 0=2.5, 2=2, 3=1
            int layer = (data[i + 1] >> 1) & 3; // 3=L1, 2=L2, 1=L3
            if (version == 1 || layer == 0) return false;
            int bitrateIndex = (data[i + 2] >> 4) & 0xF;
            int sampleIndex = (data[i + 2] >> 2) & 3;
            if (bitrateIndex == 0 || bitrateIndex == 15 || sampleIndex == 3) return false;
            int sampleRate = Rate441[sampleIndex];
            if (version == 2) sampleRate /= 2;
            else if (version == 0) sampleRate /= 4;
            int[] table;
            if (version == 3) table = layer == 3 ? BitRateMpeg1Layer1 : (layer == 2 ? BitRateMpeg1Layer2 : BitRateMpeg1Layer3);
            else table = layer == 3 ? BitRateMpeg2Layer1 : BitRateMpeg2Layer23;
            int bitrate = table[bitrateIndex] * 1000;
            int padding = (data[i + 2] >> 1) & 1;
            if (layer == 3)
            {
                frameSize = (12 * bitrate / sampleRate + padding) * 4;
            }
            else
            {
                int samples = layer == 2 ? 1152 : (version == 3 ? 1152 : 576);
                frameSize = samples / 8 * bitrate / sampleRate + padding;
            }
            return frameSize >= 24 && frameSize <= 8192;
        }

        private static int FindMpegSync(byte[] data, int len)
        {
            for (int i = 0; i + 3 < len; i++)
            {
                int frameSize;
                if (!TryReadMpegHeader(data, len, i, out frameSize)) continue;
                int next = i + frameSize;
                if (next + 3 < len)
                {
                    int next2;
                    if (!TryReadMpegHeader(data, len, next, out next2)) continue;
                }
                return i;
            }
            return -1;
        }

        private static int ReadAdtsFrameLength(byte[] data, int len, int i, out int sampleFrequencyIndex)
        {
            sampleFrequencyIndex = 15;
            if (i < 0 || i + 6 >= len) return -1;
            if (data[i] != 0xFF || (data[i + 1] & 0xF6) != 0xF0) return -1;
            int sfIndex = (data[i + 2] >> 2) & 0xF;
            if (sfIndex > 12) return -1;
            int frameLen = ((data[i + 3] & 3) << 11) | (data[i + 4] << 3) | ((data[i + 5] >> 5) & 7);
            if (frameLen < 7 || frameLen > 8191) return -1;
            sampleFrequencyIndex = sfIndex;
            return frameLen;
        }

        private static int FindAdtsSync(byte[] data, int len)
        {
            for (int i = 0; i + 6 < len; i++)
            {
                int sf;
                int frameLen = ReadAdtsFrameLength(data, len, i, out sf);
                if (frameLen < 0) continue;
                int next = i + frameLen;
                if (next + 6 < len)
                {
                    int sf2;
                    int len2 = ReadAdtsFrameLength(data, len, next, out sf2);
                    if (len2 < 0 || sf2 != sf) continue;
                }
                return i;
            }
            return -1;
        }

        public AudioClip CreateClip()
        {
            if (Channels <= 0 || SampleRate <= 0) return null;
            return AudioClip.Create("CustomRadioLive", SampleRate * 5, Channels, SampleRate, true, OnAudioRead);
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
                if (isLocalFile) System.Threading.Interlocked.Add(ref localFramesPlayed, n / Math.Max(1, Channels));
            }
        }

        public void Dispose()
        {
            stopRequested = true;
            CloseCurrent();
            readyEvent.Set();
        }
    }

    internal sealed class PrefixStream : Stream
    {
        private readonly byte[] prefix;
        private int prefixPos;
        private readonly int prefixEnd;
        private readonly Stream inner;
        private long position;

        public PrefixStream(byte[] prefix, int start, int end, Stream inner)
        {
            this.prefix = prefix;
            prefixPos = start;
            prefixEnd = end;
            this.inner = inner;
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position
        {
            get { return position; }
            set { throw new NotSupportedException(); }
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (prefixPos < prefixEnd)
            {
                int n = Math.Min(count, prefixEnd - prefixPos);
                Buffer.BlockCopy(prefix, prefixPos, buffer, offset, n);
                prefixPos += n;
                position += n;
                return n;
            }
            int read = inner.Read(buffer, offset, count);
            if (read > 0) position += read;
            return read;
        }

        public override int ReadByte()
        {
            if (prefixPos < prefixEnd)
            {
                position++;
                return prefix[prefixPos++];
            }
            int b = inner.ReadByte();
            if (b >= 0) position++;
            return b;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { inner.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
