using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

namespace MaterialHotReload.EditorTools
{
    public sealed class HotReloadHttpServer : IDisposable
    {
        private readonly int port;
        private readonly string root;
        private readonly string versionsRoot;
        private readonly Action<string> log;
        private readonly object manifestGate = new object();
        private TcpListener listener;
        private Thread acceptThread;
        private volatile bool running;
        private HotReloadSceneManifest currentManifest;
        private string currentManifestJson;

        public HotReloadHttpServer(string publishedRoot, int port, Action<string> log)
        {
            root = Path.GetFullPath(publishedRoot);
            versionsRoot = Path.Combine(Path.Combine(root, "scene"), "versions");
            this.port = port;
            this.log = log;
            LoadPersistedManifest();
        }

        public int Port
        {
            get { return port; }
        }

        public bool IsRunning
        {
            get { return running; }
        }

        public HotReloadSceneManifest CurrentManifest
        {
            get
            {
                lock (manifestGate)
                {
                    return currentManifest;
                }
            }
        }

        public void Start()
        {
            if (running)
            {
                return;
            }

            TcpListener candidate = new TcpListener(IPAddress.Loopback, port);
            candidate.Start();
            listener = candidate;
            running = true;
            acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Name = "HotReloadSceneHttp";
            acceptThread.Start();
        }

        public void Stop()
        {
            if (!running)
            {
                return;
            }

            running = false;
            try
            {
                listener.Stop();
            }
            catch (SocketException)
            {
            }

            if (acceptThread != null && acceptThread.IsAlive)
            {
                acceptThread.Join(1500);
            }

            acceptThread = null;
            listener = null;
        }

        public void SetManifest(HotReloadSceneManifest manifest)
        {
            string json = JsonUtility.ToJson(manifest);
            lock (manifestGate)
            {
                currentManifest = manifest;
                currentManifestJson = json;
            }
        }

        public void Dispose()
        {
            Stop();
        }

        private void LoadPersistedManifest()
        {
            try
            {
                string path = Path.Combine(Path.Combine(root, "scene"), "current.json");
                if (!File.Exists(path))
                {
                    return;
                }

                HotReloadSceneManifest manifest = JsonUtility.FromJson<HotReloadSceneManifest>(File.ReadAllText(path, Encoding.UTF8));
                if (manifest != null && !string.IsNullOrEmpty(manifest.version))
                {
                    SetManifest(manifest);
                }
            }
            catch (Exception exception)
            {
                Log("Could not read persisted scene manifest: " + exception.Message);
            }
        }

        private void AcceptLoop()
        {
            while (running)
            {
                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch (SocketException)
                {
                    if (running)
                    {
                        Log("HTTP accept failed");
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (InvalidOperationException)
                {
                    break;
                }
            }
        }

        private void HandleClient(object state)
        {
            TcpClient client = (TcpClient)state;
            try
            {
                client.NoDelay = true;
                using (client)
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 5000;
                    stream.WriteTimeout = 10000;
                    string requestHead = ReadRequestHead(stream);
                    if (requestHead == null)
                    {
                        return;
                    }

                    string[] parts = requestHead.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2)
                    {
                        WriteStatus(stream, 400, "Bad Request", false);
                        return;
                    }

                    string method = parts[0].ToUpperInvariant();
                    if (method != "GET" && method != "HEAD")
                    {
                        WriteStatus(stream, 405, "Method Not Allowed", false);
                        return;
                    }

                    string rawTarget = parts[1];
                    int queryIndex = rawTarget.IndexOf('?');
                    if (queryIndex >= 0)
                    {
                        rawTarget = rawTarget.Substring(0, queryIndex);
                    }

                    string path = Uri.UnescapeDataString(rawTarget);
                    Route(stream, path, method == "HEAD");
                }
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void Route(NetworkStream stream, string path, bool headOnly)
        {
            if (path == HotReloadProtocol.SceneManifestPath)
            {
                string json;
                HotReloadSceneManifest snapshot;
                lock (manifestGate)
                {
                    json = currentManifestJson;
                    snapshot = currentManifest;
                }

                if (json == null || snapshot == null)
                {
                    WriteStatus(stream, 503, "Service Unavailable", headOnly);
                    return;
                }

                byte[] body = Encoding.UTF8.GetBytes(json);
                WriteResponse(stream, 200, "OK", "application/json; charset=utf-8", "no-store", body, headOnly, snapshot.version);
                return;
            }

            if (path == HotReloadProtocol.HealthPath)
            {
                byte[] body = Encoding.UTF8.GetBytes("ok\n");
                WriteResponse(stream, 200, "OK", "text/plain; charset=utf-8", "no-store", body, headOnly, null);
                return;
            }

            string[] segments = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length != 4 || segments[0] != "scene" || segments[1] != "bundles" || !IsLowerHex(segments[2], 64) || !IsSafeBundleName(segments[3]))
            {
                WriteStatus(stream, 404, "Not Found", headOnly);
                return;
            }

            string versionDirectory = Path.GetFullPath(Path.Combine(versionsRoot, segments[2]));
            string bundlePath = Path.GetFullPath(Path.Combine(versionDirectory, segments[3]));
            string prefix = Path.GetFullPath(versionsRoot) + Path.DirectorySeparatorChar;
            if (!versionDirectory.StartsWith(prefix, StringComparison.Ordinal) || !bundlePath.StartsWith(prefix, StringComparison.Ordinal) || !File.Exists(bundlePath))
            {
                WriteStatus(stream, 404, "Not Found", headOnly);
                return;
            }

            using (FileStream file = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                string header = BuildHeader(200, "OK", "application/octet-stream", "public, max-age=31536000, immutable", file.Length, null);
                byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                stream.Write(headerBytes, 0, headerBytes.Length);
                if (!headOnly)
                {
                    file.CopyTo(stream, 65536);
                }
                stream.Flush();
            }
        }

        private static string ReadRequestHead(NetworkStream stream)
        {
            byte[] buffer = new byte[8192];
            int count = 0;
            while (count < buffer.Length)
            {
                int value = stream.ReadByte();
                if (value < 0)
                {
                    return null;
                }

                buffer[count++] = (byte)value;
                if (count >= 4 && buffer[count - 4] == 13 && buffer[count - 3] == 10 && buffer[count - 2] == 13 && buffer[count - 1] == 10)
                {
                    return Encoding.ASCII.GetString(buffer, 0, count);
                }
            }

            return null;
        }

        private static void WriteStatus(NetworkStream stream, int status, string reason, bool headOnly)
        {
            byte[] body = Encoding.UTF8.GetBytes(reason + "\n");
            WriteResponse(stream, status, reason, "text/plain; charset=utf-8", "no-store", body, headOnly, null);
        }

        private static void WriteResponse(NetworkStream stream, int status, string reason, string contentType, string cacheControl, byte[] body, bool headOnly, string etagVersion)
        {
            string header = BuildHeader(status, reason, contentType, cacheControl, body.Length, etagVersion);
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (!headOnly && body.Length > 0)
            {
                stream.Write(body, 0, body.Length);
            }
            stream.Flush();
        }

        private static string BuildHeader(int status, string reason, string contentType, string cacheControl, long contentLength, string etagVersion)
        {
            StringBuilder builder = new StringBuilder();
            builder.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
            builder.Append("Content-Type: ").Append(contentType).Append("\r\n");
            builder.Append("Content-Length: ").Append(contentLength).Append("\r\n");
            builder.Append("Cache-Control: ").Append(cacheControl).Append("\r\n");
            if (!string.IsNullOrEmpty(etagVersion))
            {
                builder.Append("ETag: \"").Append(etagVersion).Append("\"\r\n");
            }
            builder.Append("Connection: close\r\n\r\n");
            return builder.ToString();
        }

        private static bool IsLowerHex(string value, int expectedLength)
        {
            if (value == null || value.Length != expectedLength)
            {
                return false;
            }

            foreach (char character in value)
            {
                bool digit = character >= '0' && character <= '9';
                bool letter = character >= 'a' && character <= 'f';
                if (!digit && !letter)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsSafeBundleName(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 96 || !value.EndsWith(".bundle", StringComparison.Ordinal))
            {
                return false;
            }

            foreach (char character in value)
            {
                bool digit = character >= '0' && character <= '9';
                bool letter = character >= 'a' && character <= 'z';
                if (!digit && !letter && character != '_' && character != '.' && character != '-')
                {
                    return false;
                }
            }

            return value.IndexOf("..", StringComparison.Ordinal) < 0;
        }

        private void Log(string message)
        {
            if (log != null)
            {
                log(message);
            }
        }
    }
}
