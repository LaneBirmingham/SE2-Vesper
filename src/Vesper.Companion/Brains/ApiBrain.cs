using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper.Companion.Brains;

/// <summary>
/// Any OpenAI-compatible chat completions endpoint (<c>POST {api_base}/chat/completions</c>, streamed, tools)
/// (Python: <c>brain.ApiBrain</c>). The request carries the settings' params (max_tokens, temperature, endpoint
/// extras such as DeepSeek's thinking switch). When the endpoint refuses one of them by name (newer OpenAI models take
/// max_completion_tokens and no temperature), the turn is sent again without it and the request stays that way.
/// </summary>
public sealed class ApiBrain : IBrain
{
    static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(120);

    readonly HttpClient _http;
    readonly string _url;
    readonly string _model;
    readonly JsonObject _params;
    readonly IReadOnlyDictionary<string, ToolFn> _tools;
    readonly Func<CancellationToken, Task<string>> _snapshot;
    readonly int _keep;
    readonly SemaphoreSlim _lock = new(1, 1);
    List<JsonObject> _history = [];

    /// <param name="handler">The HTTP stack (tests answer here); null: a real one.</param>
    public ApiBrain(string apiBase, string? apiKey, string model, IReadOnlyDictionary<string, ToolFn> tools,
        Func<CancellationToken, Task<string>> snapshot, int history = 40, JsonObject? @params = null,
        HttpMessageHandler? handler = null)
    {
        // httpx's timeouts: 30 s to connect, 120 s for each read (the first byte included: a thinking model is slow
        // to start), so the client's own timeout covers the headers and each line read has its own.
        handler ??= new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) };
        _http = new HttpClient(handler) { Timeout = ReadTimeout };
        if (!string.IsNullOrEmpty(apiKey)) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        _url = apiBase.TrimEnd('/') + "/chat/completions";
        _model = model;
        _params = (JsonObject?)@params?.DeepClone() ?? new JsonObject { ["max_tokens"] = 600, ["temperature"] = 0.7 };
        _tools = tools;
        _snapshot = snapshot;
        _keep = history;
        Label = $"{model} at {apiBase}";
    }

    public string Label { get; }

    /// <summary>What the next request carries besides model, messages and tools (tests look at it).</summary>
    internal JsonObject Params => _params;

    public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task CloseAsync()
    {
        _http.Dispose();
        return Task.CompletedTask;
    }

    void Trim()
    {
        if (_history.Count <= _keep) return;
        var h = _history.Skip(_history.Count - _keep).ToList();
        // never start on a tool result without its call
        while (h.Count > 0 && ((string?)h[0]["role"] == "tool"
                               || ((string?)h[0]["role"] == "assistant" && Py.Truthy(h[0]["tool_calls"]))))
            h.RemoveAt(0);
        _history = h;
    }

    public async Task<string> TurnAsync(string text, Action<string> onText, Action<string, JsonObject> onTool,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            _history.Add(new JsonObject { ["role"] = "user", ["content"] = text });
            var snap = await _snapshot(ct);
            var system = Prompts.Persona + $"\nLocal time {DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)}.\nLive snapshot (now):\n{snap}";
            var replyAll = new StringBuilder();
            for (var round = 0; round < 5; round++)
            {
                var msgs = new List<JsonObject> { new() { ["role"] = "system", ["content"] = system } };
                msgs.AddRange(_history);
                var (content, calls) = await StreamAsync(msgs, onText, ct);
                replyAll.Append(content);
                var msg = new JsonObject { ["role"] = "assistant", ["content"] = content };
                if (calls.Count > 0) msg["tool_calls"] = new JsonArray(calls.Select(c => (JsonNode?)c.DeepClone()).ToArray());
                _history.Add(msg);
                if (calls.Count == 0) break;
                foreach (var c in calls)
                {
                    var name = (string?)c["function"]!["name"] ?? "";
                    JsonObject args;
                    try
                    {
                        var raw = (string?)c["function"]!["arguments"];
                        args = JsonNode.Parse(string.IsNullOrEmpty(raw) ? "{}" : raw) as JsonObject ?? [];
                    }
                    catch (JsonException)
                    {
                        args = [];
                    }
                    onTool(name, args);
                    var result = await BrainTools.CallAsync(_tools, name, args, ct);
                    _history.Add(new JsonObject
                    {
                        ["role"] = "tool", ["tool_call_id"] = c["id"]!.DeepClone(),
                        ["content"] = Py.Head(PyJson.Dumps(result), 6000),
                    });
                }
                if (content.Length > 0 && !content.EndsWith(' ') && !content.EndsWith('\n'))
                {
                    onText(" ");
                    replyAll.Append(' ');
                }
            }
            Trim();
            return replyAll.ToString().Trim();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Adapts the request to an endpoint that refused one of its optional fields; true when it changed.</summary>
    internal bool DropRefused(int status, string err)
    {
        if (status != 400) return false;
        var low = err.ToLowerInvariant();
        if (low.Contains("max_tokens") && !_params.ContainsKey("max_completion_tokens") && _params.ContainsKey("max_tokens"))
        {
            // the newer field counts a reasoning model's thinking too: room for that, or replies come back empty
            var had = _params["max_tokens"];
            _params.Remove("max_tokens");
            _params["max_completion_tokens"] = Math.Max(4000, Py.Truthy(had) ? (int)Py.Float(had) : 0);
            return true;
        }
        foreach (var (k, _) in _params.ToList())
        {
            if (k == "max_completion_tokens") continue;
            if (new[] { "'", "\"", "`" }.Any(q => low.Contains(q + k + q)))
            {
                _params.Remove(k);
                return true;
            }
        }
        return false;
    }

    sealed class Slot
    {
        public string Id = "";
        public readonly StringBuilder Name = new();
        public readonly StringBuilder Args = new();
    }

    async Task<(string Content, List<JsonObject> Calls)> StreamAsync(List<JsonObject> msgs, Action<string> onText,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var body = new JsonObject
            {
                ["model"] = _model,
                ["messages"] = new JsonArray(msgs.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
                ["tools"] = BrainTools.Functions(),
                ["stream"] = true,
            };
            foreach (var (k, v) in _params) body[k] = v?.DeepClone();
            using var req = new HttpRequestMessage(HttpMethod.Post, _url)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            using var r = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (r.StatusCode != HttpStatusCode.OK)
            {
                var err = Py.Head(await r.Content.ReadAsStringAsync(ct), 400);
                if (DropRefused((int)r.StatusCode, err)) continue;
                throw new ApiException($"chat endpoint {(int)r.StatusCode}: {err}");
            }
            var content = new StringBuilder();
            var calls = new List<Slot>();
            var slots = new Dictionary<string, Slot>();
            using var reader = new StreamReader(await r.Content.ReadAsStreamAsync(ct), Encoding.UTF8);
            while (await reader.ReadLineAsync(ct).AsTask().WaitAsync(ReadTimeout, ct) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data == "[DONE]") break;
                JsonNode? ev;
                try
                {
                    ev = JsonNode.Parse(data);
                }
                catch (JsonException)
                {
                    continue;
                }
                // choices[0].delta, or nothing to take from this line
                var choices = ev.Get("choices");
                var first = !Py.Truthy(choices) ? new JsonObject() : choices is JsonArray a ? a[0] : null;
                if (ev is not JsonObject || first is not JsonObject) continue;
                var delta = first.Get("delta") as JsonObject ?? [];
                if (delta["content"] is JsonValue cv && cv.GetValueKind() == JsonValueKind.String && cv.GetValue<string>() is { Length: > 0 } t)
                {
                    content.Append(t);
                    onText(t);
                }
                foreach (var tc in delta["tool_calls"] as JsonArray ?? [])
                {
                    if (tc is not JsonObject) continue;
                    // Parts of one call share its index. Some endpoints send no index (or always 0) for calls made
                    // side by side: a new id starts a new call there.
                    var index = tc is JsonObject tco && tco.TryGetPropertyValue("index", out var ix) ? Py.Str(ix) : "0";
                    var id = tc.Get("id") is { } idn && Py.Truthy(idn) ? Py.Str(idn) : null;
                    if (!slots.TryGetValue(index, out var slot) || (id is not null && slot.Id.Length > 0 && id != slot.Id))
                    {
                        slot = new Slot();
                        slots[index] = slot;
                        calls.Add(slot);
                    }
                    if (id is not null) slot.Id = id;
                    var f = tc.Get("function");
                    if (Py.Truthy(f.Get("name"))) slot.Name.Append(Py.Str(f.Get("name")));
                    if (Py.Truthy(f.Get("arguments"))) slot.Args.Append(Py.Str(f.Get("arguments")));
                }
            }
            var o = calls.Select((c, i) => new JsonObject
            {
                ["id"] = c.Id.Length > 0 ? c.Id : $"call_{i}",
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = c.Name.ToString(), ["arguments"] = c.Args.ToString() },
            }).ToList();
            return (content.ToString(), o);
        }
        throw new ApiException("the chat endpoint keeps refusing the request");
    }
}
