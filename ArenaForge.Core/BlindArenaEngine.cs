using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace ArenaForge.Core;

/// <summary>
/// Manages registered models, blind A/B matches (with cryptographic 50/50 side randomization),
/// identity redaction until vote, match persistence (matches.jsonl), and live Elo/BT updates.
/// </summary>
public sealed class BlindArenaEngine
{
    private readonly object _sync = new();
    public ArenaWorkspacePaths Paths { get; }

    private readonly List<ArenaModelEntry> _models = new();
    private readonly ConcurrentDictionary<string, BlindMatchRecord> _openMatches = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<BlindMatchRecord> _votedMatches = new();
    private readonly List<LlmBenchReport> _benchReports = new();
    private readonly List<ArtifactCertReport> _certReports = new();

    public BlindArenaEngine(string workspaceRoot)
    {
        Paths = new ArenaWorkspacePaths(workspaceRoot);
        LoadState();
    }

    private void LoadState()
    {
        lock (_sync)
        {
            _models.Clear();
            _votedMatches.Clear();
            _benchReports.Clear();
            _certReports.Clear();

            if (File.Exists(Paths.ModelsFile))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<List<ArenaModelEntry>>(File.ReadAllText(Paths.ModelsFile), ArenaJson.Options);
                    if (loaded != null) _models.AddRange(loaded);
                }
                catch { }
            }

            if (File.Exists(Paths.MatchesLogFile))
            {
                foreach (string line in File.ReadLines(Paths.MatchesLogFile))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var rec = JsonSerializer.Deserialize<BlindMatchRecord>(line, ArenaJson.Options);
                        if (rec != null) _votedMatches.Add(rec);
                    }
                    catch { }
                }
            }

            foreach (string file in Directory.GetFiles(Paths.BenchDir, "*.json").OrderByDescending(f => f).Take(30))
            {
                try
                {
                    var b = JsonSerializer.Deserialize<LlmBenchReport>(File.ReadAllText(file), ArenaJson.Options);
                    if (b != null) _benchReports.Add(b);
                }
                catch { }
            }

            foreach (string file in Directory.GetFiles(Paths.CertsDir, "*.json").OrderByDescending(f => f).Take(50))
            {
                try
                {
                    var c = JsonSerializer.Deserialize<ArtifactCertReport>(File.ReadAllText(file), ArenaJson.Options);
                    if (c != null) _certReports.Add(c);
                }
                catch { }
            }
        }
    }

    public List<ArenaModelEntry> GetModels(ArenaModality? modality = null)
    {
        lock (_sync)
        {
            return _models
                .Where(m => !modality.HasValue || m.Modality == modality.Value)
                .OrderBy(m => m.Modality)
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public ArenaModelEntry RegisterModel(ArenaModelEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Name))
            throw new ArgumentException("Model name is required.");

        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(entry.Id))
            {
                string slug = new string(entry.Name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
                while (slug.Contains("--")) slug = slug.Replace("--", "-");
                entry.Id = string.IsNullOrWhiteSpace(slug) ? $"model-{RandomNumberGenerator.GetHexString(6).ToLowerInvariant()}" : slug;
            }

            var existing = _models.FirstOrDefault(m => m.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Name = entry.Name;
                existing.Provider = entry.Provider;
                existing.Modality = entry.Modality;
                existing.EndpointUrl = entry.EndpointUrl;
                existing.ModelTag = entry.ModelTag;
                existing.ArtifactPath = entry.ArtifactPath;
                existing.StudioOrigin = entry.StudioOrigin;
                existing.ParametersHint = entry.ParametersHint;
                existing.Notes = entry.Notes;
                SaveModelsLocked();
                return existing;
            }

            entry.RegisteredAtUtc = DateTime.UtcNow;
            _models.Add(entry);
            SaveModelsLocked();
            return entry;
        }
    }

    public bool RemoveModel(string modelId)
    {
        lock (_sync)
        {
            int removed = _models.RemoveAll(m => m.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));
            if (removed > 0) SaveModelsLocked();
            return removed > 0;
        }
    }

    /// <summary>
    /// Seeds built-in starter models (and optionally auto-discovers live local LLM + HavenSuite artifacts)
    /// so a new Arena Forge workspace is immediately battle-ready on first click.
    /// </summary>
    public async Task<int> SeedStarterRosterAsync(bool probeLiveLlm = true, CancellationToken ct = default)
    {
        int added = 0;

        if (probeLiveLlm)
        {
            var (ep, tag) = await DeterministicBenchmarkEngine.ProbeLocalOpenAiEndpointAsync(ct);
            if (!string.IsNullOrWhiteSpace(ep))
            {
                RegisterModel(new ArenaModelEntry
                {
                    Id = "haven-live-local",
                    Name = $"Haven Live ({tag ?? "local"})",
                    Provider = ep.Contains("11436") ? "haven-cpp" : (ep.Contains("18799") ? "haven-server" : "ollama"),
                    Modality = ArenaModality.Text,
                    EndpointUrl = ep,
                    ModelTag = tag ?? "default",
                    StudioOrigin = "haven-cpp",
                    Notes = $"Auto-detected local OpenAI-compatible server at {ep}"
                });
                added++;
            }
        }

        // Seed 3 well-differentiated sovereign offline baseline contestants for instant blind A/B evaluation
        var starters = new[]
        {
            new ArenaModelEntry
            {
                Id = "haven-sovereign-pro",
                Name = "Haven Sovereign 8B (Q8_0 Ref)",
                Provider = "offline-sim:high",
                Modality = ArenaModality.Text,
                EndpointUrl = "offline://high",
                StudioOrigin = "mind-forge",
                ParametersHint = "8B Q8_0",
                Notes = "Concise, structured, high-accuracy local reference profile."
            },
            new ArenaModelEntry
            {
                Id = "haven-balanced-4b",
                Name = "Haven Balanced 4B (Q4_K_M Ref)",
                Provider = "offline-sim:mid",
                Modality = ArenaModality.Text,
                EndpointUrl = "offline://mid",
                StudioOrigin = "mind-forge",
                ParametersHint = "4B Q4_K_M",
                Notes = "Fast balanced quantized local profile."
            },
            new ArenaModelEntry
            {
                Id = "haven-draft-1b",
                Name = "Haven Draft 1B (Early Ckpt)",
                Provider = "offline-sim:weak",
                Modality = ArenaModality.Text,
                EndpointUrl = "offline://weak",
                StudioOrigin = "mind-forge",
                ParametersHint = "1B F16",
                Notes = "Early under-trained checkpoint for A/B contrast."
            }
        };

        foreach (var s in starters)
        {
            lock (_sync)
            {
                if (_models.Any(m => m.Id.Equals(s.Id, StringComparison.OrdinalIgnoreCase)))
                    continue;
            }
            RegisterModel(s);
            added++;
        }

        // Also register up to 6 freshly discovered local WAV/GIF/PNG artifacts from HavenSuite if present
        foreach (var art in DeterministicBenchmarkEngine.DiscoverHavenArtifacts(Paths.Root, 24).Take(8))
        {
            if (art.Extension is ".wav" or ".gif" or ".png" or ".jpg")
            {
                string id = $"art-{Path.GetFileNameWithoutExtension(art.FileName).ToLowerInvariant()}";
                id = new string(id.Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
                lock (_sync)
                {
                    if (_models.Any(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                        continue;
                }
                RegisterModel(new ArenaModelEntry
                {
                    Id = id,
                    Name = $"{art.FileName} ({art.StudioOrigin})",
                    Provider = "local-artifact",
                    Modality = art.Modality,
                    ArtifactPath = art.Path,
                    StudioOrigin = art.StudioOrigin,
                    Notes = $"Discovered at {art.Path}"
                });
                added++;
            }
        }

        return added;
    }

    public async Task<BlindMatchPublicView> StartBlindMatchAsync(
        ArenaModality modality,
        string prompt,
        string? model1Id = null,
        string? model2Id = null,
        CancellationToken ct = default)
    {
        List<ArenaModelEntry> pool = GetModels(modality);
        if (pool.Count < 2)
        {
            if (modality == ArenaModality.Text)
            {
                await SeedStarterRosterAsync(probeLiveLlm: false, ct);
                pool = GetModels(modality);
            }
            if (pool.Count < 2)
                throw new InvalidOperationException($"At least 2 registered {modality} models/artifacts are required for a blind A/B match.");
        }

        ArenaModelEntry first;
        ArenaModelEntry second;

        if (!string.IsNullOrWhiteSpace(model1Id) && !string.IsNullOrWhiteSpace(model2Id))
        {
            first = pool.FirstOrDefault(m => m.Id.Equals(model1Id, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"Model not found: {model1Id}");
            second = pool.FirstOrDefault(m => m.Id.Equals(model2Id, StringComparison.OrdinalIgnoreCase))
                     ?? throw new ArgumentException($"Model not found: {model2Id}");
            if (first.Id.Equals(second.Id, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Please choose two distinct models for a blind A/B match.");
        }
        else
        {
            // Cryptographically pick 2 distinct models at random
            int idx1 = RandomNumberGenerator.GetInt32(pool.Count);
            int idx2 = RandomNumberGenerator.GetInt32(pool.Count - 1);
            if (idx2 >= idx1) idx2++;
            first = pool[idx1];
            second = pool[idx2];
        }

        // Cryptographic 50/50 coin flip so Side A vs Side B cannot be inferred by selection order!
        bool swap = RandomNumberGenerator.GetInt32(2) == 1;
        ArenaModelEntry slotAModel = swap ? second : first;
        ArenaModelEntry slotBModel = swap ? first : second;

        string matchId = $"m_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{RandomNumberGenerator.GetHexString(6).ToLowerInvariant()}";
        string effectivePrompt = string.IsNullOrWhiteSpace(prompt)
            ? (modality == ArenaModality.Text
                ? "Explain why zero-copy memory-mapped weights matter for running large LLMs locally, in 3 concise bullet points."
                : $"Blind quality comparison ({modality})")
            : prompt.Trim();

        var sideATask = ProduceSideAsync(matchId, "a", slotAModel, effectivePrompt, ct);
        var sideBTask = ProduceSideAsync(matchId, "b", slotBModel, effectivePrompt, ct);
        await Task.WhenAll(sideATask, sideBTask);

        var (sideA, mediaPathA) = sideATask.Result;
        var (sideB, mediaPathB) = sideBTask.Result;

        var record = new BlindMatchRecord
        {
            MatchId = matchId,
            Modality = modality,
            Prompt = effectivePrompt,
            CreatedAtUtc = DateTime.UtcNow,
            Status = "open",
            SlotAModelId = slotAModel.Id,
            SlotAModelName = slotAModel.Name,
            SlotBModelId = slotBModel.Id,
            SlotBModelName = slotBModel.Name,
            SlotAMediaPath = mediaPathA,
            SlotBMediaPath = mediaPathB,
            SlotA = sideA,
            SlotB = sideB
        };

        _openMatches[matchId] = record;
        return record.ToPublicView();
    }

    public BlindMatchPublicView CastVote(string matchId, BlindVoteOutcome vote)
    {
        if (!_openMatches.TryRemove(matchId, out var match))
        {
            lock (_sync)
            {
                var already = _votedMatches.FirstOrDefault(m => m.MatchId.Equals(matchId, StringComparison.OrdinalIgnoreCase));
                if (already != null)
                    throw new InvalidOperationException($"Match {matchId} has already been voted and revealed.");
            }
            throw new KeyNotFoundException($"Open blind match not found: {matchId}");
        }

        lock (_sync)
        {
            // Snapshot current sequential Elo before this match so we can show exact Elo delta!
            var preBoard = EloRatingEngine.ComputeLeaderboard(_models, _votedMatches, match.Modality);
            var preA = preBoard.FirstOrDefault(e => e.ModelId.Equals(match.SlotAModelId, StringComparison.OrdinalIgnoreCase));
            var preB = preBoard.FirstOrDefault(e => e.ModelId.Equals(match.SlotBModelId, StringComparison.OrdinalIgnoreCase));

            var (deltaA, deltaB) = EloRatingEngine.ComputeSingleMatchEloDelta(
                preA?.EloRating ?? EloRatingEngine.InitialRating,
                preB?.EloRating ?? EloRatingEngine.InitialRating,
                preA?.Matches ?? 0,
                preB?.Matches ?? 0,
                vote);

            match.Vote = vote;
            match.Status = "voted";
            match.VotedAtUtc = DateTime.UtcNow;
            match.EloDeltaA = Math.Round(deltaA, 2);
            match.EloDeltaB = Math.Round(deltaB, 2);

            _votedMatches.Add(match);

            string jsonLine = JsonSerializer.Serialize(match, ArenaJson.CompactOptions);
            File.AppendAllText(Paths.MatchesLogFile, jsonLine + Environment.NewLine);

            // Refresh persisted leaderboard snapshot
            var updatedBoard = EloRatingEngine.ComputeLeaderboard(_models, _votedMatches);
            File.WriteAllText(Paths.LeaderboardFile, JsonSerializer.Serialize(updatedBoard, ArenaJson.Options));
        }

        return match.ToPublicView();
    }

    public bool TryResolveMatchMedia(string matchId, string slot, out string filePath, out string mime)
    {
        filePath = string.Empty;
        mime = "application/octet-stream";

        BlindMatchRecord? match = null;
        if (!_openMatches.TryGetValue(matchId, out match))
        {
            lock (_sync)
            {
                match = _votedMatches.FirstOrDefault(m => m.MatchId.Equals(matchId, StringComparison.OrdinalIgnoreCase));
            }
        }
        if (match == null) return false;

        bool isA = slot.Equals("a", StringComparison.OrdinalIgnoreCase);
        string? p = isA ? match.SlotAMediaPath : match.SlotBMediaPath;
        if (string.IsNullOrWhiteSpace(p) || !File.Exists(p)) return false;

        filePath = p;
        mime = Path.GetExtension(p).ToLowerInvariant() switch
        {
            ".wav" => "audio/wav",
            ".mp3" => "audio/mpeg",
            ".gif" => "image/gif",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            _ => "application/octet-stream"
        };
        return true;
    }

    public List<EloLeaderboardEntry> GetLeaderboard(ArenaModality? modality = null)
    {
        lock (_sync)
        {
            return EloRatingEngine.ComputeLeaderboard(_models, _votedMatches, modality);
        }
    }

    public List<BlindMatchPublicView> GetRecentMatches(int limit = 40)
    {
        lock (_sync)
        {
            return _votedMatches
                .OrderByDescending(m => m.VotedAtUtc ?? m.CreatedAtUtc)
                .Take(limit)
                .Select(m => m.ToPublicView())
                .ToList();
        }
    }

    public void RecordBenchReport(LlmBenchReport report)
    {
        lock (_sync)
        {
            _benchReports.Insert(0, report);
            string path = Path.Combine(Paths.BenchDir, $"{report.RunId}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(report, ArenaJson.Options));
        }
    }

    public List<LlmBenchReport> GetBenchReports(int limit = 20)
    {
        lock (_sync) { return _benchReports.Take(limit).ToList(); }
    }

    public void RecordCertReport(ArtifactCertReport report)
    {
        lock (_sync)
        {
            _certReports.Insert(0, report);
            string path = Path.Combine(Paths.CertsDir, $"{report.CertId}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(report, ArenaJson.Options));
        }
    }

    public List<ArtifactCertReport> GetCertReports(int limit = 30)
    {
        lock (_sync) { return _certReports.Take(limit).ToList(); }
    }

    public async Task<ArenaWorkspaceSummary> GetSummaryAsync(bool probeLlm = false, CancellationToken ct = default)
    {
        var board = GetLeaderboard();
        var top = board.FirstOrDefault(e => e.Matches > 0) ?? board.FirstOrDefault();

        string? detectedEp = null;
        string? detectedModel = null;
        if (probeLlm)
            (detectedEp, detectedModel) = await DeterministicBenchmarkEngine.ProbeLocalOpenAiEndpointAsync(ct);

        lock (_sync)
        {
            int cardsCount = Directory.Exists(Paths.CardsDir)
                ? Directory.GetFiles(Paths.CardsDir, "*.md").Length
                : 0;

            return new ArenaWorkspaceSummary
            {
                Version = "0.1.0",
                WorkspacePath = Paths.Root,
                RegisteredModels = _models.Count,
                TotalMatches = _votedMatches.Count + _openMatches.Count,
                OpenMatches = _openMatches.Count,
                VotedMatches = _votedMatches.Count,
                BenchmarkRuns = _benchReports.Count,
                CertifiedArtifacts = _certReports.Count(c => c.HavenCertified),
                ExportedCards = cardsCount,
                TopModelName = top?.ModelName,
                TopModelElo = top?.BradleyTerryRating,
                DetectedLocalLlmEndpoint = detectedEp,
                DetectedLocalLlmModel = detectedModel
            };
        }
    }

    private async Task<(BlindMatchSide Side, string? MediaPath)> ProduceSideAsync(
        string matchId,
        string slotKey,
        ArenaModelEntry model,
        string prompt,
        CancellationToken ct)
    {
        var side = new BlindMatchSide { Slot = slotKey.ToUpperInvariant() };

        if (model.Modality == ArenaModality.Text)
        {
            if (!string.IsNullOrWhiteSpace(model.EndpointUrl) &&
                (model.EndpointUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 model.EndpointUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    var res = await DeterministicBenchmarkEngine.QueryOpenAiChatAsync(
                        model.EndpointUrl,
                        model.ModelTag,
                        prompt,
                        maxTokens: 320,
                        temperature: 0.4,
                        ct: ct);
                    side.OutputText = res.Text;
                    side.LatencyMs = res.LatencyMs;
                    side.TokensPerSec = res.TokensPerSec;
                    side.Metrics["ttftMs"] = res.TtftMs.ToString("F1");
                    side.Metrics["mode"] = "live";
                    return (side, null);
                }
                catch (Exception ex)
                {
                    side.OutputText = $"[Live endpoint {model.EndpointUrl} unreachable: {ex.Message}]\n\nFallback offline preview generated.";
                    side.Metrics["mode"] = "fallback";
                }
            }

            string profile = model.Provider.Contains("weak", StringComparison.OrdinalIgnoreCase) ? "weak"
                : model.Provider.Contains("mid", StringComparison.OrdinalIgnoreCase) ? "mid"
                : "high";

            var (text, lat, tps) = GenerateOfflineArenaResponse(prompt, profile);
            side.OutputText = text;
            side.LatencyMs = lat;
            side.TokensPerSec = tps;
            side.Metrics["mode"] = "offline-sim";
            return (side, null);
        }

        // Audio / Image / Video artifact comparison
        if (!string.IsNullOrWhiteSpace(model.ArtifactPath) && File.Exists(model.ArtifactPath))
        {
            var fi = new FileInfo(model.ArtifactPath);
            string ext = fi.Extension.ToLowerInvariant();
            side.MediaUrl = $"/api/media/{matchId}/{slotKey}";
            side.MediaMime = ext switch
            {
                ".wav" => "audio/wav",
                ".mp3" => "audio/mpeg",
                ".gif" => "image/gif",
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                _ => "application/octet-stream"
            };
            side.Metrics["sizeKb"] = (fi.Length / 1024.0).ToString("F1");
            side.Metrics["format"] = ext.TrimStart('.').ToUpperInvariant();
            if (ext == ".wav")
            {
                var cert = DeterministicBenchmarkEngine.CertifyArtifact(model.ArtifactPath);
                foreach (var kv in cert.Metrics)
                    side.Metrics[kv.Key] = kv.Value;
                side.OutputText = $"Blind Audio Candidate {side.Slot} — {cert.Metrics.GetValueOrDefault("sampleRateHz", "?")} Hz, {cert.Metrics.GetValueOrDefault("channels", "?")}ch, {cert.Metrics.GetValueOrDefault("durationSec", "?")}s (RMS {cert.Metrics.GetValueOrDefault("rmsDbfs", "?")} dBFS, Peak {cert.Metrics.GetValueOrDefault("peakDbfs", "?")} dBFS)";
            }
            else
            {
                side.OutputText = $"Blind {model.Modality} Candidate {side.Slot} ({fi.Length / 1024.0:F1} KB)";
            }
            return (side, model.ArtifactPath);
        }

        side.OutputText = $"[Artifact file missing for candidate {side.Slot}]";
        return (side, null);
    }

    private static (string Text, double LatencyMs, double Tps) GenerateOfflineArenaResponse(string prompt, string profile)
    {
        if (profile == "high")
        {
            string reply =
                $"1. **Zero-Copy Startup (<300 ms)**: Memory-mapping weights directly from NVMe skips duplicating multi-gigabyte tensors into managed RAM, letting huge GGUF/SafeTensors checkpoints open almost instantaneously.\n" +
                $"2. **OS Page-Cache Efficiency**: The kernel streams only active tensor pages into RAM and evicts cold pages cleanly under pressure, avoiding OOM spikes on consumer hardware.\n" +
                $"3. **Deterministic Verification**: Because file backing stays intact, Arena Forge can hash and inspect tensor alignment and NaN/Inf integrity without rewriting or mutating a single byte.\n\n" +
                $"*(Prompt focus: \"{Truncate(prompt, 90)}\")*";
            return (reply, 68.4, 149.2);
        }

        if (profile == "mid")
        {
            string reply =
                $"Memory-mapped weights help local LLMs load faster because the operating system maps the model file into virtual address space rather than copying every tensor eagerly into heap memory. " +
                $"This lowers RAM overhead and improves cold-start latency on SSDs.\n\n" +
                $"*(Topic: \"{Truncate(prompt, 80)}\")*";
            return (reply, 148.2, 74.6);
        }

        string weakReply =
            $"Well, running models locally is really cool and weights are files on disk. Zero copy means you do not copy it so it can maybe be faster depending on your computer and stuff. " +
            $"Also AI models have lots of parameters and memory.";
        return (weakReply, 392.0, 23.4);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    private void SaveModelsLocked()
    {
        File.WriteAllText(Paths.ModelsFile, JsonSerializer.Serialize(_models, ArenaJson.Options));
    }
}
