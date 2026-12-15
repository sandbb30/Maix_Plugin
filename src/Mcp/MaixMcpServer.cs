using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rhino;

namespace RhinoAIStudioDock.Mcp
{
    /// <summary>
    /// MAI-X's own Rhino MCP server (Streamable HTTP, JSON responses).
    /// Listens on http://localhost:PORT/ (and /mcp) and is pinned to one Rhino document.
    /// </summary>
    public sealed class MaixMcpServer : IDisposable
    {
        public const string ServerName = "maix-rhino";
        public const string ServerVersion = "1.0.0";
        private const int PreferredPort = 8765;

        private static readonly object Gate = new object();
        private static MaixMcpServer _instance;

        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly RhinoTools _tools;

        public int Port { get; }
        public uint DocSerial { get; }
        public string Url => "http://localhost:" + Port + "/mcp";

        public static MaixMcpServer Current
        {
            get { lock (Gate) return _instance; }
        }

        /// <summary>Port for this document, or 0 when MAI-X's server is not running for it.</summary>
        public static int PortFor(RhinoDoc doc)
        {
            var server = Current;
            return doc != null && server != null && server.DocSerial == doc.RuntimeSerialNumber
                ? server.Port : 0;
        }

        /// <summary>Starts (or re-targets) the server for this document and returns its port.</summary>
        public static int StartFor(RhinoDoc doc)
        {
            if (doc == null) throw new InvalidOperationException("No active Rhino document.");
            lock (Gate)
            {
                if (_instance != null && _instance.DocSerial == doc.RuntimeSerialNumber)
                    return _instance.Port;

                _instance?.Dispose();
                _instance = null;

                Exception last = null;
                foreach (int port in Enumerable.Range(PreferredPort, 10).Concat(new[] { 0 }))
                {
                    try
                    {
                        _instance = new MaixMcpServer(doc.RuntimeSerialNumber, port == 0 ? FreePort() : port);
                        return _instance.Port;
                    }
                    catch (Exception ex) { last = ex; }
                }
                throw new InvalidOperationException("Could not start MAI-X MCP server: " + last?.Message);
            }
        }

        public static void StopAll()
        {
            lock (Gate)
            {
                _instance?.Dispose();
                _instance = null;
            }
        }

        private static int FreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private MaixMcpServer(uint docSerial, int port)
        {
            DocSerial = docSerial;
            Port = port;
            _tools = new RhinoTools(docSerial);
            _listener = new HttpListener();
            _listener.Prefixes.Add("http://localhost:" + port + "/");
            _listener.Start();
            Task.Run(AcceptLoop);
            RhinoApp.WriteLine("MAI-X MCP server running at " + Url);
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
                catch { if (_cts.IsCancellationRequested) return; continue; }
                _ = Task.Run(() => Handle(ctx));
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;
            try
            {
                // Block browser pages on other sites from driving Rhino (DNS rebinding / CSRF).
                string origin = req.Headers["Origin"];
                if (!string.IsNullOrEmpty(origin) && !IsLocalOrigin(origin))
                {
                    Send(res, 403, null);
                    return;
                }

                string path = req.Url?.AbsolutePath.TrimEnd('/') ?? "";
                if (path != "" && path != "/mcp")
                {
                    Send(res, 404, null);
                    return;
                }

                if (req.HttpMethod == "GET" || req.HttpMethod == "DELETE")
                {
                    // No server-initiated stream and no sessions in this server.
                    res.AddHeader("Allow", "POST");
                    Send(res, 405, null);
                    return;
                }
                if (req.HttpMethod != "POST")
                {
                    Send(res, 405, null);
                    return;
                }

                string body;
                using (var reader = new StreamReader(req.InputStream, Encoding.UTF8))
                    body = reader.ReadToEnd();

                string reply = McpProtocol.HandlePayload(body, _tools);
                if (reply == null)
                    Send(res, 202, null);
                else
                    Send(res, 200, reply);
            }
            catch (Exception ex)
            {
                try { Send(res, 500, McpProtocol.ErrorJson(null, -32603, ex.Message)); } catch { }
            }
        }

        private static bool IsLocalOrigin(string origin)
        {
            return Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
                   (uri.Host == "localhost" || uri.Host == "127.0.0.1" || uri.Host == "[::1]" || uri.Host == "::1");
        }

        private static void Send(HttpListenerResponse res, int status, string json)
        {
            res.StatusCode = status;
            if (json != null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                res.ContentType = "application/json; charset=utf-8";
                res.ContentLength64 = bytes.Length;
                res.OutputStream.Write(bytes, 0, bytes.Length);
            }
            res.Close();
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
        }
    }

    /// <summary>JSON-RPC / MCP message handling, independent of HTTP so it can be tested.</summary>
    public static class McpProtocol
    {
        private static readonly string[] KnownVersions =
            { "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05" };

        public static string HandlePayload(string body, IToolHost tools)
        {
            JsonNode root;
            try { root = JsonNode.Parse(body); }
            catch { return ErrorJson(null, -32700, "Parse error"); }

            if (root is JsonArray batch)
            {
                var replies = new JsonArray();
                foreach (var item in batch)
                {
                    var r = HandleMessage(item as JsonObject, tools);
                    if (r != null) replies.Add(r);
                }
                return replies.Count == 0 ? null : replies.ToJsonString();
            }

            var single = HandleMessage(root as JsonObject, tools);
            return single?.ToJsonString();
        }

        private static JsonObject HandleMessage(JsonObject msg, IToolHost tools)
        {
            if (msg == null) return Error(null, -32600, "Invalid request");

            JsonNode id = msg["id"]?.DeepClone();
            string method = msg["method"]?.GetValue<string>();
            bool isNotification = !msg.ContainsKey("id");

            if (method == null)
                return isNotification ? null : Error(id, -32600, "Invalid request"); // responses from client: ignore

            if (isNotification) return null; // notifications/initialized, cancelled, etc.

            var p = msg["params"] as JsonObject ?? new JsonObject();
            try
            {
                switch (method)
                {
                    case "initialize":
                    {
                        string requested = p["protocolVersion"]?.GetValue<string>();
                        string version = KnownVersions.Contains(requested) ? requested : KnownVersions[1];
                        return Result(id, new JsonObject
                        {
                            ["protocolVersion"] = version,
                            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                            ["serverInfo"] = new JsonObject
                            {
                                ["name"] = MaixMcpServer.ServerName,
                                ["version"] = MaixMcpServer.ServerVersion
                            },
                            ["instructions"] = tools.Instructions
                        });
                    }
                    case "ping":
                        return Result(id, new JsonObject());
                    case "tools/list":
                        return Result(id, new JsonObject { ["tools"] = tools.ListTools() });
                    case "tools/call":
                    {
                        string name = p["name"]?.GetValue<string>();
                        var args = p["arguments"] as JsonObject ?? new JsonObject();
                        if (!tools.HasTool(name))
                            return Error(id, -32602, "Unknown tool: " + name);
                        return Result(id, tools.CallTool(name, args));
                    }
                    case "resources/list":
                        return Result(id, new JsonObject { ["resources"] = new JsonArray() });
                    case "prompts/list":
                        return Result(id, new JsonObject { ["prompts"] = new JsonArray() });
                    default:
                        return Error(id, -32601, "Method not found: " + method);
                }
            }
            catch (Exception ex)
            {
                return Error(id, -32603, ex.Message);
            }
        }

        private static JsonObject Result(JsonNode id, JsonObject result) =>
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

        private static JsonObject Error(JsonNode id, int code, string message) =>
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
            };

        public static string ErrorJson(JsonNode id, int code, string message) =>
            Error(id, code, message).ToJsonString();
    }

    public interface IToolHost
    {
        string Instructions { get; }
        JsonArray ListTools();
        bool HasTool(string name);
        JsonObject CallTool(string name, JsonObject args);
    }
}
