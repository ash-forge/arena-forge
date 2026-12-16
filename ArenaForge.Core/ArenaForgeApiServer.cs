using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ArenaForge.Core;

public sealed class ArenaForgeApiServer : IDisposable
{
    public const int DefaultPort = 18980;

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly BlindArenaEngine _engine;
    private readonly string _host;
    private readonly int _port;
    private Task? _loopTask;

    public string BaseUrl => $"http://{_host}:{_port}";
    public BlindArenaEngine Engine => _engine;

    public ArenaForgeApiServer(BlindArenaEngine engine, string host = "127.0.0.1", int port = DefaultPort)
    {
        _engine = engine;
        _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host;
        _port = port;
        _listener.Prefixes.Add($"http://{_host}:{_port}/");
    }

    public void Start()
    {
        _listener.Start();
        _loopTask = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
    }

    public void Dispose()
    {
        Stop();
        _cts.Dispose();
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleContextAsync(ctx, ct), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers["Access-Control-Allow-Origin"] = "*";
        res.Headers["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS";
        res.Headers["Access-Control-Allow-Headers"] = "Content-Type";

        if (req.HttpMethod == "OPTIONS")
        {
            res.StatusCode = 204;
            res.Close();
            return;
        }

        string path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
        if (string.IsNullOrEmpty(path)) path = "/";

        try
        {
            if (req.HttpMethod == "GET" && path == "/")
            {
                await WriteHtmlAsync(res, LoadEmbeddedWebUi());
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/health")
            {
                var summary = await _engine.GetSummaryAsync(probeLlm: false, ct);
                await WriteJsonAsync(res, new
                {
                    status = "ok",
                    service = "arena-forge",
                    version = "0.1.0",
                    workspace = summary.WorkspacePath,
                    registeredModels = summary.RegisteredModels,
                    votedMatches = summary.VotedMatches,
                    openMatches = summary.OpenMatches
                });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/workspace")
            {
                bool probe = string.Equals(req.QueryString["probe"], "true", StringComparison.OrdinalIgnoreCase);
                var summary = await _engine.GetSummaryAsync(probeLlm: probe, ct);
                await WriteJsonAsync(res, summary);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/models")
            {
                ArenaModality? mod = ParseOptionalModality(req.QueryString["modality"]);
                await WriteJsonAsync(res, new { models = _engine.GetModels(mod) });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/models")
            {
                var model = await ReadJsonAsync<ArenaModelEntry>(req)
                            ?? throw new ArgumentException("Invalid model JSON payload.");
                var saved = _engine.RegisterModel(model);
                await WriteJsonAsync(res, new { model = saved });
                return;
            }

            if (req.HttpMethod == "DELETE" && path.StartsWith("/api/models/", StringComparison.OrdinalIgnoreCase))
            {
                string id = Uri.UnescapeDataString(path["/api/models/".Length..]);
                bool removed = _engine.RemoveModel(id);
                await WriteJsonAsync(res, new { removed, id });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/models/seed")
            {
                var body = await ReadJsonAsync<SeedRosterRequest>(req);
                bool probe = body?.ProbeLiveLlm ?? true;
                int added = await _engine.SeedStarterRosterAsync(probeLiveLlm: probe, ct);
                await WriteJsonAsync(res, new { added, models = _engine.GetModels() });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/discover")
            {
                string? extra = req.QueryString["root"];
                var items = DeterministicBenchmarkEngine.DiscoverHavenArtifacts(extra ?? _engine.Paths.Root, 120);
                var (ep, tag) = await DeterministicBenchmarkEngine.ProbeLocalOpenAiEndpointAsync(ct);
                await WriteJsonAsync(res, new
                {
                    localLlmEndpoint = ep,
                    localLlmModel = tag,
                    artifacts = items
                });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/arena/start")
            {
                var body = await ReadJsonAsync<StartMatchRequest>(req) ?? new StartMatchRequest();
                var mod = ParseOptionalModality(body.Modality) ?? ArenaModality.Text;
                var match = await _engine.StartBlindMatchAsync(mod, body.Prompt ?? string.Empty, body.Model1Id, body.Model2Id, ct);
                await WriteJsonAsync(res, new { match });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/arena/vote")
            {
                var body = await ReadJsonAsync<VoteMatchRequest>(req)
                           ?? throw new ArgumentException("Invalid vote payload.");
                if (string.IsNullOrWhiteSpace(body.MatchId))
                    throw new ArgumentException("matchId is required.");
                var vote = ParseVote(body.Vote);
                var revealed = _engine.CastVote(body.MatchId, vote);
                var board = _engine.GetLeaderboard(revealed.Modality);
                await WriteJsonAsync(res, new { match = revealed, leaderboard = board });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/arena/matches")
            {
                int limit = int.TryParse(req.QueryString["limit"], out int l) ? Math.Clamp(l, 1, 200) : 50;
                await WriteJsonAsync(res, new { matches = _engine.GetRecentMatches(limit) });
                return;
            }

            if (req.HttpMethod == "GET" && path.StartsWith("/api/media/", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = path["/api/media/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && _engine.TryResolveMatchMedia(parts[0], parts[1], out string filePath, out string mime))
                {
                    res.ContentType = mime;
                    res.Headers["Cache-Control"] = "no-store";
                    byte[] bytes = await File.ReadAllBytesAsync(filePath, ct);
                    res.ContentLength64 = bytes.Length;
                    await res.OutputStream.WriteAsync(bytes, ct);
                    res.Close();
                    return;
                }
                res.StatusCode = 404;
                await WriteJsonAsync(res, new { error = "Media not found" }, 404);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/leaderboard")
            {
                ArenaModality? mod = ParseOptionalModality(req.QueryString["modality"]);
                await WriteJsonAsync(res, new { leaderboard = _engine.GetLeaderboard(mod) });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/bench/llm")
            {
                var body = await ReadJsonAsync<RunLlmBenchRequest>(req) ?? new RunLlmBenchRequest();
                string modelId = string.IsNullOrWhiteSpace(body.ModelId) ? "haven-sovereign-pro" : body.ModelId.Trim();
                var reg = _engine.GetModels().FirstOrDefault(m => m.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));
                string modelName = !string.IsNullOrWhiteSpace(body.ModelName) ? body.ModelName! : (reg?.Name ?? modelId);
                string? ep = !string.IsNullOrWhiteSpace(body.EndpointUrl) ? body.EndpointUrl : reg?.EndpointUrl;
                string? tag = !string.IsNullOrWhiteSpace(body.ModelTag) ? body.ModelTag : reg?.ModelTag;
                string profile = !string.IsNullOrWhiteSpace(body.OfflineProfile)
                    ? body.OfflineProfile!
                    : (reg?.Provider.Contains("weak", StringComparison.OrdinalIgnoreCase) == true ? "weak"
                        : reg?.Provider.Contains("mid", StringComparison.OrdinalIgnoreCase) == true ? "mid" : "high");

                var report = await DeterministicBenchmarkEngine.RunLlmBenchmarkAsync(
                    modelId,
                    modelName,
                    ep,
                    tag,
                    allowOfflineFallback: body.AllowOfflineFallback ?? true,
                    offlineProfile: profile,
                    ct: ct);
                _engine.RecordBenchReport(report);
                await WriteJsonAsync(res, new { report });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/bench/reports")
            {
                await WriteJsonAsync(res, new { reports = _engine.GetBenchReports(20) });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/certify/artifact")
            {
                var body = await ReadJsonAsync<CertifyArtifactRequest>(req)
                           ?? throw new ArgumentException("Invalid certify payload.");
                if (string.IsNullOrWhiteSpace(body.ArtifactPath))
                    throw new ArgumentException("artifactPath is required.");

                var report = DeterministicBenchmarkEngine.CertifyArtifact(body.ArtifactPath);
                _engine.RecordCertReport(report);
                await WriteJsonAsync(res, new { report });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/certify/reports")
            {
                await WriteJsonAsync(res, new { reports = _engine.GetCertReports(30) });
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/card/export")
            {
                var body = await ReadJsonAsync<ExportCardRequest>(req) ?? new ExportCardRequest();
                var model = !string.IsNullOrWhiteSpace(body.ModelId)
                    ? _engine.GetModels().FirstOrDefault(m => m.Id.Equals(body.ModelId, StringComparison.OrdinalIgnoreCase))
                    : null;

                var lb = !string.IsNullOrWhiteSpace(body.ModelId)
                    ? _engine.GetLeaderboard().FirstOrDefault(e => e.ModelId.Equals(body.ModelId, StringComparison.OrdinalIgnoreCase))
                    : _engine.GetLeaderboard().FirstOrDefault();

                var bench = !string.IsNullOrWhiteSpace(body.BenchRunId)
                    ? _engine.GetBenchReports(50).FirstOrDefault(r => r.RunId.Equals(body.BenchRunId, StringComparison.OrdinalIgnoreCase))
                    : (!string.IsNullOrWhiteSpace(body.ModelId)
                        ? _engine.GetBenchReports(50).FirstOrDefault(r => r.ModelId.Equals(body.ModelId, StringComparison.OrdinalIgnoreCase))
                        : _engine.GetBenchReports(1).FirstOrDefault());

                ArtifactCertReport? cert = null;
                if (!string.IsNullOrWhiteSpace(body.CertId))
                    cert = _engine.GetCertReports(50).FirstOrDefault(c => c.CertId.Equals(body.CertId, StringComparison.OrdinalIgnoreCase));
                else if (!string.IsNullOrWhiteSpace(body.ArtifactPath) && File.Exists(body.ArtifactPath))
                {
                    cert = DeterministicBenchmarkEngine.CertifyArtifact(body.ArtifactPath);
                    _engine.RecordCertReport(cert);
                }
                else
                    cert = _engine.GetCertReports(1).FirstOrDefault();

                var card = ModelCardCertifier.GenerateCard(
                    _engine.Paths,
                    model,
                    lb,
                    bench,
                    cert,
                    body.CustomName,
                    string.IsNullOrWhiteSpace(body.Version) ? "v1.0.0" : body.Version!);

                await WriteJsonAsync(res, new { card });
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/cards")
            {
                var cards = new List<HavenCertificationCard>();
                if (Directory.Exists(_engine.Paths.CardsDir))
                {
                    foreach (string file in Directory.GetFiles(_engine.Paths.CardsDir, "*.json").OrderByDescending(f => f).Take(25))
                    {
                        try
                        {
                            var c = JsonSerializer.Deserialize<HavenCertificationCard>(File.ReadAllText(file), ArenaJson.Options);
                            if (c != null) cards.Add(c);
                        }
                        catch { }
                    }
                }
                await WriteJsonAsync(res, new { cards });
                return;
            }

            await WriteJsonAsync(res, new { error = $"Not found: {req.HttpMethod} {path}" }, 404);
        }
        catch (KeyNotFoundException ex)
        {
            await WriteJsonAsync(res, new { error = ex.Message }, 404);
        }
        catch (FileNotFoundException ex)
        {
            await WriteJsonAsync(res, new { error = ex.Message }, 404);
        }
        catch (ArgumentException ex)
        {
            await WriteJsonAsync(res, new { error = ex.Message }, 400);
        }
        catch (InvalidOperationException ex)
        {
            await WriteJsonAsync(res, new { error = ex.Message }, 400);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(res, new { error = ex.Message }, 500);
        }
    }

    private static ArenaModality? ParseOptionalModality(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("all", StringComparison.OrdinalIgnoreCase))
            return null;
        return Enum.TryParse<ArenaModality>(raw, ignoreCase: true, out var m) ? m : null;
    }

    private static BlindVoteOutcome ParseVote(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("vote is required (leftWins | rightWins | tie | bothBad).");
        string norm = raw.Trim().ToLowerInvariant().Replace("_", "").Replace("-", "");
        return norm switch
        {
            "a" or "left" or "leftwins" or "awins" => BlindVoteOutcome.LeftWins,
            "b" or "right" or "rightwins" or "bwins" => BlindVoteOutcome.RightWins,
            "tie" or "draw" => BlindVoteOutcome.Tie,
            "bothbad" or "bad" => BlindVoteOutcome.BothBad,
            _ => throw new ArgumentException($"Unknown vote value: {raw}")
        };
    }

    private static string LoadEmbeddedWebUi()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("ArenaForge.Core.WebUi.index.html");
        if (stream == null)
            return "<html><body><h1>Arena Forge Web UI resource missing</h1></body></html>";
        using var sr = new StreamReader(stream, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpListenerRequest req)
    {
        using var sr = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
        string raw = await sr.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(raw)) return default;
        return JsonSerializer.Deserialize<T>(raw, ArenaJson.Options);
    }

    private static async Task WriteHtmlAsync(HttpListenerResponse res, string html)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(html);
        res.StatusCode = 200;
        res.ContentType = "text/html; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, object payload, int statusCode = 200)
    {
        string json = JsonSerializer.Serialize(payload, ArenaJson.Options);
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        res.StatusCode = statusCode;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private sealed class SeedRosterRequest
    {
        public bool? ProbeLiveLlm { get; set; }
    }

    private sealed class StartMatchRequest
    {
        public string? Modality { get; set; }
        public string? Prompt { get; set; }
        public string? Model1Id { get; set; }
        public string? Model2Id { get; set; }
    }

    private sealed class VoteMatchRequest
    {
        public string? MatchId { get; set; }
        public string? Vote { get; set; }
    }

    private sealed class RunLlmBenchRequest
    {
        public string? ModelId { get; set; }
        public string? ModelName { get; set; }
        public string? EndpointUrl { get; set; }
        public string? ModelTag { get; set; }
        public bool? AllowOfflineFallback { get; set; }
        public string? OfflineProfile { get; set; }
    }

    private sealed class CertifyArtifactRequest
    {
        public string? ArtifactPath { get; set; }
    }

    private sealed class ExportCardRequest
    {
        public string? ModelId { get; set; }
        public string? CustomName { get; set; }
        public string? Version { get; set; }
        public string? BenchRunId { get; set; }
        public string? CertId { get; set; }
        public string? ArtifactPath { get; set; }
    }
}
