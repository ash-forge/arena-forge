using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using ArenaForge.Core;

namespace ArenaForge.Tests;

public static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main()
    {
        Console.WriteLine("⚔️ Arena Forge v0.1.0 — Automated Verification Suite");
        Console.WriteLine(new string('═', 64));

        string tempRoot = Path.Combine(Path.GetTempPath(), $"arena-forge-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            await RunTestAsync("1. Elo & Bradley-Terry MLE Convergence + 95% CI Tightening", TestEloAndBradleyTerry);
            await RunTestAsync("2. BothBad Vote Penalizes Both Contestants", TestBothBadPenalty);
            await RunTestAsync("3. Blind Match Redaction Invariant & Post-Vote Reveal", () => TestBlindMatchRedactionAndReveal(tempRoot));
            await RunTestAsync("4. Persistent Match Log & Leaderboard Reload", () => TestPersistenceReload(tempRoot));
            await RunTestAsync("5. Deterministic LLM Bench (High Profile = 100%)", TestLlmBenchHigh);
            await RunTestAsync("6. Deterministic LLM Bench (Mid vs Weak Separation)", TestLlmBenchSeparation);
            await RunTestAsync("7. GGUF v3 Valid Q8_0 + F32 Zero-NaN Certification", () => TestGgufValid(tempRoot));
            await RunTestAsync("8. GGUF v3 Corrupt NaN Weight Detection", () => TestGgufCorruptNan(tempRoot));
            await RunTestAsync("9. SafeTensors Valid & Corrupt NaN Detection", () => TestSafeTensorsCert(tempRoot));
            await RunTestAsync("10. 48 kHz Stereo WAV Clean vs Clipped/Silent Certifier", () => TestWavCertifier(tempRoot));
            await RunTestAsync("11. Blind Audio Match Anonymous Media Stream Paths", () => TestBlindAudioMatch(tempRoot));
            await RunTestAsync("12. Haven Certification Model Card Markdown + JSON Export", () => TestHavenCertCard(tempRoot));
            await RunTestAsync("13. Live HTTP API End-to-End (Ephemeral Port 18989)", () => TestLiveHttpApi(tempRoot));
            await RunTestAsync("14. CLI Subcommands Smoke (help / leaderboard / certify)", () => TestCliSmoke(tempRoot));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        Console.WriteLine(new string('═', 64));
        Console.WriteLine($"TOTAL: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunTestAsync(string name, Func<Task> body)
    {
        try
        {
            await body();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
        }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    private static Task TestEloAndBradleyTerry()
    {
        var models = new List<ArenaModelEntry>
        {
            new() { Id = "strong", Name = "Strong 8B", Modality = ArenaModality.Text },
            new() { Id = "mid", Name = "Mid 4B", Modality = ArenaModality.Text },
            new() { Id = "weak", Name = "Weak 1B", Modality = ArenaModality.Text }
        };

        var fewMatches = new List<BlindMatchRecord>();
        var manyMatches = new List<BlindMatchRecord>();

        void AddMatch(List<BlindMatchRecord> list, string a, string b, BlindVoteOutcome vote, int idx)
        {
            list.Add(new BlindMatchRecord
            {
                MatchId = $"t_{idx}",
                Status = "voted",
                Vote = vote,
                Modality = ArenaModality.Text,
                SlotAModelId = a,
                SlotAModelName = a,
                SlotBModelId = b,
                SlotBModelName = b,
                VotedAtUtc = DateTime.UtcNow.AddSeconds(idx)
            });
        }

        // Small sample (3 matches)
        AddMatch(fewMatches, "strong", "mid", BlindVoteOutcome.LeftWins, 1);
        AddMatch(fewMatches, "mid", "weak", BlindVoteOutcome.LeftWins, 2);
        AddMatch(fewMatches, "strong", "weak", BlindVoteOutcome.LeftWins, 3);

        // Rich sample (strong beats mid 8-2, strong beats weak 9-1, mid beats weak 8-2)
        int seq = 0;
        for (int i = 0; i < 8; i++) AddMatch(manyMatches, "strong", "mid", BlindVoteOutcome.LeftWins, ++seq);
        for (int i = 0; i < 2; i++) AddMatch(manyMatches, "strong", "mid", BlindVoteOutcome.RightWins, ++seq);
        for (int i = 0; i < 9; i++) AddMatch(manyMatches, "strong", "weak", BlindVoteOutcome.LeftWins, ++seq);
        for (int i = 0; i < 1; i++) AddMatch(manyMatches, "strong", "weak", BlindVoteOutcome.RightWins, ++seq);
        for (int i = 0; i < 8; i++) AddMatch(manyMatches, "mid", "weak", BlindVoteOutcome.LeftWins, ++seq);
        for (int i = 0; i < 2; i++) AddMatch(manyMatches, "mid", "weak", BlindVoteOutcome.RightWins, ++seq);

        var boardFew = EloRatingEngine.ComputeLeaderboard(models, fewMatches);
        var boardMany = EloRatingEngine.ComputeLeaderboard(models, manyMatches);

        var sFew = boardFew.First(e => e.ModelId == "strong");
        var sMany = boardMany.First(e => e.ModelId == "strong");
        var mMany = boardMany.First(e => e.ModelId == "mid");
        var wMany = boardMany.First(e => e.ModelId == "weak");

        Assert(boardMany[0].ModelId == "strong", $"Expected strong at #1, got {boardMany[0].ModelId}");
        Assert(boardMany[1].ModelId == "mid", $"Expected mid at #2, got {boardMany[1].ModelId}");
        Assert(boardMany[2].ModelId == "weak", $"Expected weak at #3, got {boardMany[2].ModelId}");
        Assert(sMany.BradleyTerryRating > mMany.BradleyTerryRating + 100, $"Expected strong BT >> mid BT ({sMany.BradleyTerryRating} vs {mMany.BradleyTerryRating})");
        Assert(mMany.BradleyTerryRating > wMany.BradleyTerryRating + 100, $"Expected mid BT >> weak BT ({mMany.BradleyTerryRating} vs {wMany.BradleyTerryRating})");
        Assert(sMany.Ci95HalfWidth < sFew.Ci95HalfWidth, $"Expected 95% CI to tighten with more matches ({sMany.Ci95HalfWidth} vs {sFew.Ci95HalfWidth})");
        return Task.CompletedTask;
    }

    private static Task TestBothBadPenalty()
    {
        var (dA, dB) = EloRatingEngine.ComputeSingleMatchEloDelta(1500, 1500, 5, 5, BlindVoteOutcome.BothBad);
        Assert(dA < 0 && dB < 0, $"Expected BothBad to penalize both sides, got dA={dA}, dB={dB}");
        return Task.CompletedTask;
    }

    private static async Task TestBlindMatchRedactionAndReveal(string root)
    {
        var ws = Path.Combine(root, "ws_blind");
        var engine = new BlindArenaEngine(ws);
        await engine.SeedStarterRosterAsync(probeLiveLlm: false);

        var match = await engine.StartBlindMatchAsync(ArenaModality.Text, "Test prompt", "haven-sovereign-pro", "haven-draft-1b");
        Assert(!match.Revealed, "Open match must NOT be revealed.");
        Assert(match.SlotA.RevealedModelId == null && match.SlotB.RevealedModelId == null, "Open match leaked model IDs!");
        Assert(match.SlotA.RevealedModelName == null && match.SlotB.RevealedModelName == null, "Open match leaked model names!");
        Assert(match.Vote == null, "Open match should not have a vote yet.");
        Assert(!string.IsNullOrWhiteSpace(match.SlotA.OutputText) && !string.IsNullOrWhiteSpace(match.SlotB.OutputText), "Outputs missing.");

        var revealed = engine.CastVote(match.MatchId, BlindVoteOutcome.LeftWins);
        Assert(revealed.Revealed, "Voted match must be revealed.");
        Assert(!string.IsNullOrWhiteSpace(revealed.SlotA.RevealedModelId), "Slot A identity missing after reveal.");
        Assert(!string.IsNullOrWhiteSpace(revealed.SlotB.RevealedModelId), "Slot B identity missing after reveal.");
        Assert(revealed.SlotA.RevealedModelId != revealed.SlotB.RevealedModelId, "Two slots should have distinct models.");
        Assert(revealed.EloDeltaA > 0 && revealed.EloDeltaB < 0, $"Unexpected Elo deltas ({revealed.EloDeltaA}, {revealed.EloDeltaB}).");

        bool threwDouble = false;
        try { engine.CastVote(match.MatchId, BlindVoteOutcome.RightWins); }
        catch (InvalidOperationException) { threwDouble = true; }
        Assert(threwDouble, "Double voting on an already voted match must throw.");
    }

    private static async Task TestPersistenceReload(string root)
    {
        var ws = Path.Combine(root, "ws_blind");
        var reloaded = new BlindArenaEngine(ws);
        var board = reloaded.GetLeaderboard(ArenaModality.Text);
        Assert(board.Sum(e => e.Matches) >= 2, "Reloaded leaderboard lost persisted match history.");
        var recent = reloaded.GetRecentMatches(10);
        Assert(recent.Count >= 1 && recent[0].Revealed, "Reloaded recent matches missing.");
        await Task.CompletedTask;
    }

    private static async Task TestLlmBenchHigh()
    {
        var rep = await DeterministicBenchmarkEngine.RunLlmBenchmarkAsync(
            "haven-sovereign-pro", "Haven Sovereign Pro", "offline://high", null, true, "high");
        Assert(rep.TotalCases == 8, $"Expected 8 cases, got {rep.TotalCases}");
        Assert(rep.PassedCases == 8 && Math.Abs(rep.PassRatePct - 100.0) < 0.01, $"High profile expected 100%, got {rep.PassRatePct}%");
    }

    private static async Task TestLlmBenchSeparation()
    {
        var mid = await DeterministicBenchmarkEngine.RunLlmBenchmarkAsync("m", "Mid", "offline://mid", null, true, "mid");
        var weak = await DeterministicBenchmarkEngine.RunLlmBenchmarkAsync("w", "Weak", "offline://weak", null, true, "weak");
        Assert(mid.PassRatePct >= 80.0 && mid.PassRatePct < 100.0, $"Expected mid pass rate in [80,100), got {mid.PassRatePct}%");
        Assert(weak.PassRatePct <= 35.0, $"Expected weak pass rate <= 35%, got {weak.PassRatePct}%");
        Assert(mid.PassRatePct > weak.PassRatePct + 40.0, "Mid and Weak benchmark scores did not separate cleanly.");
    }

    private static Task TestGgufValid(string root)
    {
        string path = Path.Combine(root, "valid_model.gguf");
        WriteSyntheticGguf(path, injectNan: false);
        var cert = DeterministicBenchmarkEngine.CertifyArtifact(path);
        Assert(cert.Passed && cert.HavenCertified, $"Expected valid GGUF to pass & certify: {cert.Summary}");
        Assert(cert.ReadinessScore >= 99.0, $"Expected 100 score, got {cert.ReadinessScore}");
        Assert(cert.Sha256.Length == 64, "Invalid SHA-256 digest.");
        return Task.CompletedTask;
    }

    private static Task TestGgufCorruptNan(string root)
    {
        string path = Path.Combine(root, "corrupt_nan.gguf");
        WriteSyntheticGguf(path, injectNan: true);
        var cert = DeterministicBenchmarkEngine.CertifyArtifact(path);
        Assert(!cert.Passed && !cert.HavenCertified, "Corrupt NaN GGUF MUST fail certification!");
        Assert(cert.Metrics.TryGetValue("nanInfCount", out string? cnt) && int.Parse(cnt) >= 1, "NaN count not reported.");
        return Task.CompletedTask;
    }

    private static Task TestSafeTensorsCert(string root)
    {
        string validPath = Path.Combine(root, "valid.safetensors");
        string badPath = Path.Combine(root, "bad_nan.safetensors");
        WriteSyntheticSafeTensors(validPath, injectNan: false);
        WriteSyntheticSafeTensors(badPath, injectNan: true);

        var okCert = DeterministicBenchmarkEngine.CertifyArtifact(validPath);
        var badCert = DeterministicBenchmarkEngine.CertifyArtifact(badPath);

        Assert(okCert.Passed && okCert.HavenCertified, $"Valid SafeTensors failed: {okCert.Summary}");
        Assert(!badCert.Passed && !badCert.HavenCertified, "NaN SafeTensors must fail!");
        return Task.CompletedTask;
    }

    private static Task TestWavCertifier(string root)
    {
        string cleanWav = Path.Combine(root, "clean_48k.wav");
        string silentWav = Path.Combine(root, "silent_48k.wav");
        WriteSyntheticWav(cleanWav, amplitude: 0.45f);
        WriteSyntheticWav(silentWav, amplitude: 0.0f);

        var cleanCert = DeterministicBenchmarkEngine.CertifyArtifact(cleanWav);
        var silentCert = DeterministicBenchmarkEngine.CertifyArtifact(silentWav);

        Assert(cleanCert.Passed && cleanCert.HavenCertified, $"Clean WAV failed: {cleanCert.Summary}");
        Assert(!silentCert.Passed && !silentCert.HavenCertified, "Silent WAV should fail energy check!");
        return Task.CompletedTask;
    }

    private static async Task TestBlindAudioMatch(string root)
    {
        string wav1 = Path.Combine(root, "take_alpha_secret_name.wav");
        string wav2 = Path.Combine(root, "take_beta_secret_name.wav");
        WriteSyntheticWav(wav1, 0.45f, 440.0);
        WriteSyntheticWav(wav2, 0.40f, 523.25);

        var engine = new BlindArenaEngine(Path.Combine(root, "ws_audio"));
        engine.RegisterModel(new ArenaModelEntry { Id = "take-a", Name = "Take Alpha", Modality = ArenaModality.Audio, ArtifactPath = wav1 });
        engine.RegisterModel(new ArenaModelEntry { Id = "take-b", Name = "Take Beta", Modality = ArenaModality.Audio, ArtifactPath = wav2 });

        var match = await engine.StartBlindMatchAsync(ArenaModality.Audio, "Ear-test stereo vocal takes");
        Assert(!match.Revealed, "Audio match must be blind.");
        Assert(match.SlotA.MediaUrl == $"/api/media/{match.MatchId}/a", $"Unexpected anonymous media URL A: {match.SlotA.MediaUrl}");
        Assert(match.SlotB.MediaUrl == $"/api/media/{match.MatchId}/b", $"Unexpected anonymous media URL B: {match.SlotB.MediaUrl}");
        Assert(!match.SlotA.MediaUrl!.Contains("secret_name"), "Media URL leaked source filename!");
        Assert(engine.TryResolveMatchMedia(match.MatchId, "a", out string resolvedA, out string mimeA) && File.Exists(resolvedA) && mimeA == "audio/wav", "Failed to resolve media A.");
    }

    private static Task TestHavenCertCard(string root)
    {
        var paths = new ArenaWorkspacePaths(Path.Combine(root, "ws_card"));
        string gguf = Path.Combine(root, "valid_model.gguf");
        var cert = DeterministicBenchmarkEngine.CertifyArtifact(gguf);
        var bench = DeterministicBenchmarkEngine.RunLlmBenchmarkAsync("haven-8b", "Haven 8B", "offline://high", null, true, "high").Result;
        var lb = new EloLeaderboardEntry
        {
            Rank = 1, ModelId = "haven-8b", ModelName = "Haven 8B", Modality = ArenaModality.Text,
            EloRating = 1612.4, BradleyTerryRating = 1624.8, Ci95HalfWidth = 34.2, Matches = 14, Wins = 11, Losses = 2, Ties = 1, WinRatePct = 82.1
        };

        var card = ModelCardCertifier.GenerateCard(paths, null, lb, bench, cert, "Haven Sovereign 8B", "v1.0.0");
        Assert(card.HavenCertified && card.CertBadge == "HAVEN_CERTIFIED", $"Expected HAVEN_CERTIFIED, got {card.CertBadge}");
        Assert(File.Exists(card.MarkdownPath) && File.Exists(card.JsonPath), "Card files not saved.");
        Assert(card.MarkdownContent.Contains("HAVEN CERTIFIED") && card.MarkdownContent.Contains(cert.Sha256), "Markdown missing badge or SHA-256.");
        return Task.CompletedTask;
    }

    private static async Task TestLiveHttpApi(string root)
    {
        var ws = Path.Combine(root, "ws_http");
        var engine = new BlindArenaEngine(ws);
        using var server = new ArenaForgeApiServer(engine, "127.0.0.1", 18989);
        server.Start();

        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:18989") };

        // 1. HTML Workbench
        string html = await http.GetStringAsync("/");
        Assert(html.Contains("Arena Forge") && html.Contains("Blind Side-by-Side A/B Arena"), "Web UI HTML mismatch.");

        // 2. Health
        string healthJson = await http.GetStringAsync("/api/health");
        Assert(healthJson.Contains("\"status\": \"ok\"") && healthJson.Contains("\"arena-forge\""), $"Health check failed: {healthJson}");

        // 3. Seed (offline deterministic mode so unit tests never hammer a running local LLM)
        using var seedResp = await http.PostAsync("/api/models/seed", new StringContent("{\"probeLiveLlm\":false}", Encoding.UTF8, "application/json"));
        seedResp.EnsureSuccessStatusCode();

        // 4. Start Blind Match & verify strict redaction over wire
        using var startResp = await http.PostAsync("/api/arena/start",
            new StringContent("{\"modality\":\"text\",\"prompt\":\"Verify blind wire redaction\",\"model1Id\":\"haven-sovereign-pro\",\"model2Id\":\"haven-draft-1b\"}", Encoding.UTF8, "application/json"));
        startResp.EnsureSuccessStatusCode();
        string startBody = await startResp.Content.ReadAsStringAsync();
        Assert(!startBody.Contains("revealedModelId", StringComparison.OrdinalIgnoreCase), $"Wire response leaked revealedModelId: {startBody}");
        using var startDoc = JsonDocument.Parse(startBody);
        string matchId = startDoc.RootElement.GetProperty("match").GetProperty("matchId").GetString()!;

        // 5. Cast Vote & verify reveal + leaderboard
        using var voteResp = await http.PostAsync("/api/arena/vote",
            new StringContent(JsonSerializer.Serialize(new { matchId, vote = "leftWins" }), Encoding.UTF8, "application/json"));
        voteResp.EnsureSuccessStatusCode();
        string voteBody = await voteResp.Content.ReadAsStringAsync();
        Assert(voteBody.Contains("\"revealed\": true") && voteBody.Contains("revealedModelName"), "Vote response did not reveal model identities.");

        // 6. LLM Bench endpoint
        using var benchResp = await http.PostAsync("/api/bench/llm",
            new StringContent("{\"modelId\":\"haven-sovereign-pro\",\"endpointUrl\":\"offline://high\",\"offlineProfile\":\"high\"}", Encoding.UTF8, "application/json"));
        benchResp.EnsureSuccessStatusCode();
        string benchBody = await benchResp.Content.ReadAsStringAsync();
        Assert(benchBody.Contains("\"passRatePct\": 100"), $"Expected 100% bench pass rate over HTTP: {benchBody}");

        // 7. Certify endpoint
        string wavPath = Path.Combine(root, "clean_48k.wav");
        using var certResp = await http.PostAsync("/api/certify/artifact",
            new StringContent(JsonSerializer.Serialize(new { artifactPath = wavPath }), Encoding.UTF8, "application/json"));
        certResp.EnsureSuccessStatusCode();
        string certBody = await certResp.Content.ReadAsStringAsync();
        Assert(certBody.Contains("\"havenCertified\": true"), $"Expected WAV certified over HTTP: {certBody}");

        // 8. Export Certification Card endpoint
        using var cardResp = await http.PostAsync("/api/card/export",
            new StringContent("{\"modelId\":\"haven-sovereign-pro\",\"version\":\"v0.1.0\"}", Encoding.UTF8, "application/json"));
        cardResp.EnsureSuccessStatusCode();
        string cardBody = await cardResp.Content.ReadAsStringAsync();
        Assert(cardBody.Contains("HAVEN_CERTIFIED"), $"Expected HAVEN_CERTIFIED card over HTTP: {cardBody}");

        server.Stop();
    }

    private static async Task TestCliSmoke(string root)
    {
        string ws = Path.Combine(root, "ws_cli");
        string gguf = Path.Combine(root, "valid_model.gguf");
        int rcHelp = await ArenaForge.Core.Program.Main(new[] { "--help" });
        int rcCert = await ArenaForge.Core.Program.Main(new[] { "certify", "--file", gguf, "--workspace", ws });
        int rcLb = await ArenaForge.Core.Program.Main(new[] { "leaderboard", "--workspace", ws });
        Assert(rcHelp == 0 && rcCert == 0 && rcLb == 0, $"CLI exit codes unexpected: help={rcHelp}, cert={rcCert}, lb={rcLb}");
    }

    // ──────────────────────── Synthetic Fixture Writers ────────────────────────

    private static void WriteSyntheticGguf(string path, bool injectNan)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);

        bw.Write(0x46554747u); // "GGUF"
        bw.Write(3u);          // version 3
        bw.Write(2UL);         // 2 tensors (F32 + Q8_0)
        bw.Write(2UL);         // 2 metadata KVs

        // KV 1: general.architecture = "haven-test"
        WriteGgufStr(bw, "general.architecture");
        bw.Write(8u); // string
        WriteGgufStr(bw, "haven-test");

        // KV 2: general.alignment = 32
        WriteGgufStr(bw, "general.alignment");
        bw.Write(4u); // uint32
        bw.Write(32u);

        // Tensor 1: "blk.0.weight" [32] F32 (128 bytes, offset 0)
        WriteGgufStr(bw, "blk.0.weight");
        bw.Write(1u);
        bw.Write(32UL);
        bw.Write(0u); // F32
        bw.Write(0UL);

        // Tensor 2: "blk.1.weight_q8" [32] Q8_0 (34 bytes, offset 128 -> 32-byte aligned!)
        WriteGgufStr(bw, "blk.1.weight_q8");
        bw.Write(1u);
        bw.Write(32UL);
        bw.Write(8u); // Q8_0
        bw.Write(128UL);

        // Pad header to 32-byte alignment
        long rem = fs.Position % 32;
        if (rem != 0) bw.Write(new byte[32 - rem]);

        // Payload 1: 32 F32 weights
        for (int i = 0; i < 32; i++)
        {
            float val = (injectNan && i == 7) ? float.NaN : (i - 16) * 0.025f;
            bw.Write(val);
        }

        // Payload 2: 1 Q8_0 block (fp16 scale + 32 sbytes)
        byte[] scaleBytes = new byte[2];
        BinaryPrimitives.WriteHalfLittleEndian(scaleBytes, (Half)0.015625f);
        bw.Write(scaleBytes);
        for (int i = 0; i < 32; i++) bw.Write((sbyte)(i - 16));
    }

    private static void WriteGgufStr(BinaryWriter bw, string s)
    {
        byte[] b = Encoding.UTF8.GetBytes(s);
        bw.Write((ulong)b.Length);
        bw.Write(b);
    }

    private static void WriteSyntheticSafeTensors(string path, bool injectNan)
    {
        string header = "{\"__metadata__\":{\"format\":\"haven-test\"},\"layer.weight\":{\"dtype\":\"F32\",\"shape\":[16],\"data_offsets\":[0,64]}}";
        byte[] headerBytes = Encoding.UTF8.GetBytes(header);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        bw.Write((ulong)headerBytes.Length);
        bw.Write(headerBytes);
        for (int i = 0; i < 16; i++)
            bw.Write(injectNan && i == 3 ? float.NaN : 0.1f * i);
    }

    private static void WriteSyntheticWav(string path, float amplitude, double freqHz = 440.0)
    {
        int sr = 48000;
        int channels = 2;
        int frames = sr; // 1.0 sec (integer cycles of 440 Hz => seamless loop!)
        int dataBytes = frames * channels * 2;

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs, Encoding.ASCII);

        bw.Write("RIFF".ToCharArray());
        bw.Write(36 + dataBytes);
        bw.Write("WAVE".ToCharArray());
        bw.Write("fmt ".ToCharArray());
        bw.Write(16);
        bw.Write((ushort)1);
        bw.Write((ushort)channels);
        bw.Write(sr);
        bw.Write(sr * channels * 2);
        bw.Write((ushort)(channels * 2));
        bw.Write((ushort)16);
        bw.Write("data".ToCharArray());
        bw.Write(dataBytes);

        for (int i = 0; i < frames; i++)
        {
            double phase = 2.0 * Math.PI * freqHz * i / sr;
            short sL = (short)Math.Clamp(Math.Sin(phase) * amplitude * 32767.0, -32767, 32767);
            short sR = (short)Math.Clamp(Math.Sin(phase + 0.15) * amplitude * 32767.0, -32767, 32767);
            bw.Write(sL);
            bw.Write(sR);
        }
    }
}
