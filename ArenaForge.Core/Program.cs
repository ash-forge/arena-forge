using System.Text.Json;

namespace ArenaForge.Core;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        string cmd = args[0].ToLowerInvariant();
        string workspace = GetArg(args, "--workspace") ?? ArenaWorkspacePaths.DefaultWorkspaceRoot();

        try
        {
            switch (cmd)
            {
                case "serve":
                {
                    string host = GetArg(args, "--host") ?? "127.0.0.1";
                    int port = int.TryParse(GetArg(args, "--port"), out int p) ? p : ArenaForgeApiServer.DefaultPort;
                    var engine = new BlindArenaEngine(workspace);
                    if (engine.GetModels().Count == 0)
                        await engine.SeedStarterRosterAsync(probeLiveLlm: true);

                    using var server = new ArenaForgeApiServer(engine, host, port);
                    server.Start();
                    Console.WriteLine($"Arena Forge v0.1.0 serving at {server.BaseUrl}");
                    Console.WriteLine($"Workspace: {engine.Paths.Root}");
                    Console.WriteLine("Press Ctrl+C to stop.");

                    using var stopEvent = new ManualResetEventSlim(false);
                    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stopEvent.Set(); };
                    stopEvent.Wait();
                    server.Stop();
                    return 0;
                }

                case "seed":
                {
                    var engine = new BlindArenaEngine(workspace);
                    int added = await engine.SeedStarterRosterAsync(probeLiveLlm: true);
                    Console.WriteLine($"Seeded {added} models/artifacts. Total registered: {engine.GetModels().Count}");
                    return 0;
                }

                case "discover":
                {
                    var (ep, tag) = await DeterministicBenchmarkEngine.ProbeLocalOpenAiEndpointAsync();
                    Console.WriteLine($"Local OpenAI LLM: {(ep != null ? $"{ep} (model: {tag})" : "none detected")}");
                    var items = DeterministicBenchmarkEngine.DiscoverHavenArtifacts(workspace, 50);
                    Console.WriteLine($"Discovered {items.Count} forged artifacts:");
                    foreach (var a in items.Take(25))
                        Console.WriteLine($"  [{a.Modality,-5}] {a.StudioOrigin,-15} {a.SizeBytes / 1024.0,9:F1} KB  {a.Path}");
                    return 0;
                }

                case "bench-llm":
                {
                    string modelId = GetArg(args, "--model") ?? "haven-live-local";
                    string? endpoint = GetArg(args, "--endpoint");
                    string? tag = GetArg(args, "--tag");
                    string profile = GetArg(args, "--profile") ?? "high";

                    if (string.IsNullOrWhiteSpace(endpoint))
                    {
                        var probed = await DeterministicBenchmarkEngine.ProbeLocalOpenAiEndpointAsync();
                        endpoint = probed.EndpointUrl;
                        tag ??= probed.ModelId;
                    }

                    var engine = new BlindArenaEngine(workspace);
                    var report = await DeterministicBenchmarkEngine.RunLlmBenchmarkAsync(
                        modelId,
                        modelId,
                        endpoint,
                        tag,
                        allowOfflineFallback: true,
                        offlineProfile: profile);
                    engine.RecordBenchReport(report);

                    Console.WriteLine($"LLM Bench [{report.Mode}] — {report.ModelName}: {report.PassRatePct:F1}% ({report.PassedCases}/{report.TotalCases}) | TTFT {report.AvgTtftMs:F1} ms | {report.AvgTokensPerSec:F1} tok/s");
                    foreach (var r in report.Results)
                        Console.WriteLine($"  [{(r.Passed ? "PASS" : "FAIL")}] {r.Title,-38} ({r.Category}) — {r.Reason}");
                    return 0;
                }

                case "certify":
                {
                    string? artifactPath = GetArg(args, "--file") ?? (args.Length >= 2 && !args[1].StartsWith('-') ? args[1] : null);
                    if (string.IsNullOrWhiteSpace(artifactPath))
                    {
                        Console.Error.WriteLine("Usage: arena-forge certify --file <path-to-gguf|safetensors|wav|gif|png>");
                        return 1;
                    }

                    var engine = new BlindArenaEngine(workspace);
                    var cert = DeterministicBenchmarkEngine.CertifyArtifact(artifactPath);
                    engine.RecordCertReport(cert);

                    Console.WriteLine($"Artifact Certification: {cert.FileName} ({cert.Format})");
                    Console.WriteLine($"  Status: {(cert.HavenCertified ? "HAVEN CERTIFIED ✓" : (cert.Passed ? "PASS" : "FAILED"))} | Readiness: {cert.ReadinessScore:F1}/100 ({cert.Grade})");
                    Console.WriteLine($"  SHA-256: {cert.Sha256}");
                    foreach (var c in cert.Checks)
                        Console.WriteLine($"  [{(c.Passed ? "PASS" : "FAIL")}] {c.Name}: {c.Detail}");
                    return cert.Passed ? 0 : 2;
                }

                case "leaderboard":
                {
                    var engine = new BlindArenaEngine(workspace);
                    var board = engine.GetLeaderboard();
                    Console.WriteLine($"Arena Forge Leaderboard ({board.Count} models):");
                    Console.WriteLine($"{"#",-3} {"Model",-32} {"Modality",-7} {"BT Rating",-15} {"Elo",-7} {"Record",-11} {"WR%",-6}");
                    foreach (var e in board)
                    {
                        string bt = $"{e.BradleyTerryRating:F1} ±{e.Ci95HalfWidth:F0}";
                        string rec = $"{e.Wins}-{e.Losses}-{e.Ties}";
                        Console.WriteLine($"{e.Rank,-3} {Trunc(e.ModelName, 32),-32} {e.Modality,-7} {bt,-15} {e.EloRating,-7:F1} {rec,-11} {e.WinRatePct,-6:F1}");
                    }
                    return 0;
                }

                case "export-card":
                {
                    string? modelId = GetArg(args, "--model");
                    string? artifactPath = GetArg(args, "--file");
                    string version = GetArg(args, "--version") ?? "v1.0.0";
                    var engine = new BlindArenaEngine(workspace);

                    var model = !string.IsNullOrWhiteSpace(modelId)
                        ? engine.GetModels().FirstOrDefault(m => m.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase))
                        : null;
                    var lb = !string.IsNullOrWhiteSpace(modelId)
                        ? engine.GetLeaderboard().FirstOrDefault(e => e.ModelId.Equals(modelId, StringComparison.OrdinalIgnoreCase))
                        : engine.GetLeaderboard().FirstOrDefault();
                    var bench = engine.GetBenchReports(1).FirstOrDefault();
                    ArtifactCertReport? cert = !string.IsNullOrWhiteSpace(artifactPath)
                        ? DeterministicBenchmarkEngine.CertifyArtifact(artifactPath)
                        : engine.GetCertReports(1).FirstOrDefault();

                    var card = ModelCardCertifier.GenerateCard(engine.Paths, model, lb, bench, cert, null, version);
                    Console.WriteLine($"Exported Haven Certification Card ({card.CertBadge}):");
                    Console.WriteLine($"  Markdown: {card.MarkdownPath}");
                    Console.WriteLine($"  JSON:     {card.JsonPath}");
                    return 0;
                }

                default:
                    Console.Error.WriteLine($"Unknown command: {cmd}");
                    PrintUsage();
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Arena Forge v0.1.0 — Blind A/B Elo Arena, Deterministic Benchmark & Haven Certification Studio

            Commands:
              serve [--host 127.0.0.1] [--port 18980] [--workspace <dir>]
              seed [--workspace <dir>]
              discover [--workspace <dir>]
              bench-llm [--model <id>] [--endpoint http://127.0.0.1:11436] [--profile high|mid|weak] [--workspace <dir>]
              certify --file <path-to-gguf|safetensors|wav|gif|png> [--workspace <dir>]
              leaderboard [--workspace <dir>]
              export-card [--model <id>] [--file <artifact>] [--version v1.0.0] [--workspace <dir>]
            """);
    }
}
