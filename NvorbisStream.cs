using System;
using System.IO;
using System.Net;
using System.Threading;
using NVorbis;
using UnityEngine;

namespace CustomRadio
{
    /// <summary>
    /// Decodes an endless Ogg Vorbis HTTP(S) stream with NVorbis on a background thread and
    /// feeds PCM to a Unity streaming AudioClip. Unity 2022's DownloadHandlerAudioClip
    /// streaming path cannot open this Icecast stream (FMOD HTTP timeout), so we decode it
    /// ourselves.
    /// </summary>
    internal sealed class NvorbisRadioStream : IRadioStreamSource
    {
        private readonly string url;
        private readonly object sync = new object();
        private readonly ManualResetEventSlim readyEvent = new ManualResetEventSlim(false);

        private Thread thread;
        private HttpWebRequest request;
        private HttpWebResponse response;
        private Stream netStream;
        private VorbisReader reader;

        private float[] ring;
        private int ringRead;
        private int ringWrite;
        private int ringCount;

        private volatile bool stopRequested;
        private volatile bool ready;
        private volatile bool ended;
        private volatile string error;

        public int Channels { get; private set; }
        public int SampleRate { get; private set; }
        public bool IsReady { get { return ready; } }
        public bool HasEnded { get { return ended; } }
        public bool IsDrained { get { return false; } }
        public string Error { get { return error; } }

        public NvorbisRadioStream(string url)
        {
            this.url = url;
        }

        public void Start()
        {
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "CustomRadioDecoder";
            thread.Start();
        }

        private void Run()
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                request = req;
                req.Method = "GET";
                req.UserAgent = "CustomRadio/1.0";
                req.Accept = "audio/ogg, application/ogg, */*";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 30000;
                req.KeepAlive = true;
                req.AllowReadStreamBuffering = false;

                HttpWebResponse resp = (HttpWebResponse)req.GetResponse();
                response = resp;
                if ((int)resp.StatusCode >= 400)
                {
                    error = "HTTP " + (int)resp.StatusCode + " " + resp.StatusDescription;
                    return;
                }

                netStream = resp.GetResponseStream();
                if (netStream == null)
                {
                    error = "empty response stream";
                    return;
                }

                reader = new VorbisReader(netStream, true);
                Channels = reader.Channels;
                SampleRate = reader.SampleRate;
                if (Channels <= 0 || SampleRate <= 0)
                {
                    error = "invalid audio format";
                    return;
                }

                // About 4 seconds of interleaved float samples.
                int capacity = SampleRate * Channels * 4;
                ring = new float[capacity];
                ringRead = 0;
                ringWrite = 0;
                ringCount = 0;

                ready = true;
                readyEvent.Set();

                int chunk = 4096 * Channels;
                float[] buffer = new float[chunk];
                while (!stopRequested)
                {
                    int read = reader.ReadSamples(buffer, 0, chunk);
                    if (read <= 0)
                    {
                        ended = true;
                        break;
                    }
                    WriteRing(buffer, read);
                }
            }
            catch (Exception ex)
            {
                if (!stopRequested)
                {
                    error = ex.GetType().Name + ": " + ex.Message;
                }
            }
            finally
            {
                readyEvent.Set();
            }
        }

        private void WriteRing(float[] data, int count)
        {
            int offset = 0;
            while (offset < count && !stopRequested)
            {
                int written = 0;
                lock (sync)
                {
                    if (ring != null)
                    {
                        int space = ring.Length - ringCount;
                        int n = Math.Min(space, count - offset);
                        for (int i = 0; i < n; i++)
                        {
                            ring[ringWrite] = data[offset + i];
                            ringWrite++;
                            if (ringWrite >= ring.Length) ringWrite = 0;
                        }
                        ringCount += n;
                        written = n;
                    }
                }
                offset += written;
                if (offset < count && !stopRequested) Thread.Sleep(5);
            }
        }

        /// <summary>Waits for the stream headers; returns false on timeout/error/stop.</summary>
        public bool WaitReady(int timeoutMs)
        {
            if (!readyEvent.Wait(timeoutMs)) return false;
            return ready && error == null && Channels > 0 && SampleRate > 0;
        }

        /// <summary>Must be called on the Unity main thread.</summary>
        public AudioClip CreateClip()
        {
            if (Channels <= 0 || SampleRate <= 0) return null;
            int lengthSamples = SampleRate * 5;
            return AudioClip.Create("CustomRadioStream", lengthSamples, Channels, SampleRate, true, OnAudioRead);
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
            }
        }

        public void Dispose()
        {
            stopRequested = true;
            try { if (netStream != null) netStream.Close(); } catch { }
            try { if (response != null) response.Close(); } catch { }
            try { if (request != null) request.Abort(); } catch { }
            try { if (reader != null) reader.Dispose(); } catch { }
            readyEvent.Set();
            // The thread is a background thread; closing the response stream unblocks it.
        }
    }
}
