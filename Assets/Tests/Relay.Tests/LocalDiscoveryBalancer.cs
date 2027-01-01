using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace PurrNet.Relay.Tests
{
    /// <summary>
    /// The balancer the local relay comes with is from before Local Discovery. This stands in front of it
    /// and answers the two discovery calls as the hosted balancer does: a machine's tag is given the room
    /// it announced last once that room exists, else the room the asking client was in while it exists,
    /// else 404 with the code no_room. Every other request is passed through.
    /// </summary>
    public sealed class LocalDiscoveryBalancer : IDisposable
    {
        const int Port = 18082;

        public static string url => $"http://127.0.0.1:{Port}/";

        readonly HttpListener _listener = new HttpListener();
        readonly HttpClient _client = new HttpClient();
        readonly Dictionary<string, string> _announced = new Dictionary<string, string>();
        readonly string _behind;
        string _lastAnnounced;
        int _finds;

        /// <summary>Asked in place of the balancer behind this one whether a room exists, when set.</summary>
        public Func<string, bool> roomExists;

        /// <summary>The regions listed in place of the balancer behind this one's, when set. Each answers its ping,
        /// one named far- after <see cref="farMilliseconds"/> and one named away- with an error.</summary>
        public string[] regions;
        public int farMilliseconds = 400;
        int _pings;

        /// <summary>Name the room's own host in the answer to a game that asks for it, as the hosted balancer does.</summary>
        public bool namesRoomHost;

        /// <summary>How many pings the regions were sent.</summary>
        public int pings => Volatile.Read(ref _pings);

        /// <summary>The room a host announced last.</summary>
        public string announced => Volatile.Read(ref _lastAnnounced);

        /// <summary>How many times a client has asked for its machine's room.</summary>
        public int finds => Volatile.Read(ref _finds);

        public LocalDiscoveryBalancer(string behind)
        {
            _behind = behind;
            _listener.Prefixes.Add(url);
            _listener.Start();
            new Thread(Serve) { IsBackground = true, Name = "LocalDiscoveryBalancer" }.Start();
        }

        /// <summary>Every test runs on one machine, so on one tag: none inherits another's room.</summary>
        public void Forget()
        {
            lock (_announced)
                _announced.Clear();
            Volatile.Write(ref _lastAnnounced, null);
            Volatile.Write(ref _finds, 0);
            Volatile.Write(ref _pings, 0);
        }

        public void Dispose()
        {
            _listener.Close();
            _client.Dispose();
        }

        void Serve()
        {
            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = _listener.GetContext();
                }
                catch
                {
                    return;
                }

                try
                {
                    Answer(context);
                }
                catch (Exception e)
                {
                    try
                    {
                        Reply(context, 502, e.Message, "text/plain");
                    }
                    catch
                    {
                        // The caller is gone.
                    }
                }
            }
        }

        void Answer(HttpListenerContext context)
        {
            var request = context.Request;
            // The Consensus test fixture's balancer lives under /consensus/.
            string path = request.Url.AbsolutePath.TrimEnd('/');
            if (path.StartsWith("/consensus/discovery/"))
                path = path.Substring("/consensus".Length);
            string tag = request.Headers["tag"];

            var listed = regions;
            if (listed != null && path.EndsWith("/servers"))
            {
                Reply(context, 200, "{\"servers\":[" + string.Join(",", Array.ConvertAll(listed, region =>
                    "{\"region\":\"" + region + "\",\"host\":\"127.0.0.1\",\"apiEndpoint\":\"" + url + region + "\"}")) + "]}");
                return;
            }

            if (listed != null && path.EndsWith("/ping"))
            {
                bool away = path.StartsWith("/away-");
                Interlocked.Increment(ref _pings);
                if (path.StartsWith("/far-"))
                {
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        Thread.Sleep(farMilliseconds);
                        try { Reply(context, 200, "{}"); }
                        catch { /* The caller is gone. */ }
                    });
                    return;
                }
                Reply(context, away ? 503 : 200, "{}");
                return;
            }

            if (path == "/discovery/announce")
            {
                lock (_announced)
                    _announced[tag] = request.Headers["name"];
                Volatile.Write(ref _lastAnnounced, request.Headers["name"]);
                Reply(context, 200, "{}");
                return;
            }

            if (path == "/discovery/find")
            {
                Interlocked.Increment(ref _finds);
                string announced;
                lock (_announced)
                    _announced.TryGetValue(tag, out announced);
                string last = request.Headers["last"];
                string found = Exists(announced) ? announced : Exists(last) ? last : null;
                if (found != null)
                    Reply(context, 200, "{\"name\":\"" + found + "\"}");
                else
                    Reply(context, 404, "{\"error\":\"PurrBalancer: No room found\",\"code\":\"no_room\"}");
                return;
            }

            using var forwarded = Send(request.Url.PathAndQuery.TrimStart('/'), request.Headers);
            string answer = forwarded.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (namesRoomHost && path == "/allocate_ws" && forwarded.IsSuccessStatusCode &&
                (request.Headers["Accept"] ?? "").Contains("application/vnd.purrnet.relay-host+json"))
                answer = "{\"host\":\"127.0.0.1\"," + answer.Substring(answer.IndexOf('{') + 1);
            Reply(context, (int)forwarded.StatusCode, answer);
        }

        bool Exists(string room)
        {
            if (string.IsNullOrEmpty(room))
                return false;

            var asked = roomExists;
            if (asked != null)
                return asked(room);

            using var answer = Send("join", new WebHeaderCollection { ["name"] = room });
            return answer.IsSuccessStatusCode;
        }

        HttpResponseMessage Send(string path, System.Collections.Specialized.NameValueCollection headers)
        {
            var message = new HttpRequestMessage(HttpMethod.Get, _behind + path);
            foreach (string name in headers)
            {
                // The connection's own headers are this hop's, not the caller's to pass on.
                if (name == "Host" || name == "Connection" || name == "Content-Length" || name == "Accept-Encoding")
                    continue;
                message.Headers.TryAddWithoutValidation(name, headers[name]);
            }

            return _client.SendAsync(message).GetAwaiter().GetResult();
        }

        static void Reply(HttpListenerContext context, int status, string body, string type = "application/json")
        {
            var bytes = Encoding.UTF8.GetBytes(body ?? "");
            context.Response.StatusCode = status;
            context.Response.ContentType = type;
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }
    }
}
