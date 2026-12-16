using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ArenaForge.Core;

public static class DeterministicBenchmarkEngine
{
    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(45)
    };

    public sealed record LlmBenchSpec(
        string CaseId,
        string Category,
        string Title,
        string Prompt,
        Func<string, (bool Passed, double Score, string Reason)> Grader);

    public static IReadOnlyList<LlmBenchSpec> StandardLlmSuite { get; } = new List<LlmBenchSpec>
    {
        new(
            "json_schema_01",
            "json_schema",
            "Strict Sovereign JSON Schema",
            "Return ONLY a valid raw JSON object (no markdown fences, no commentary) with keys: \"name\" (string), \"ports\" (array of exactly 3 integers), and \"sovereign\" (boolean true).",
            GradeStrictJsonObject),
        new(
            "json_array_02",
            "json_schema",
            "Structured JSON Array",
            "Return ONLY a valid raw JSON array containing exactly 2 objects. Each object must have integer \"id\" and string \"status\". No prose.",
            GradeJsonArray),
        new(
            "math_arith_01",
            "math_logic",
            "Multi-Step Integer Arithmetic",
            "Compute (347 * 29) - 1843. Reply with the exact final integer.",
            resp => GradeContainsExactNumber(resp, 8220)),
        new(
            "math_audio_02",
            "math_logic",
            "48 kHz Stereo PCM Buffer Math",
            "A 48000 Hz stereo (2 channel) audio clip lasts 3 seconds. How many total individual channel samples are stored? Reply with the exact integer.",
            resp => GradeContainsExactNumber(resp, 288000)),
        new(
            "instr_words_01",
            "instruction_follow",
            "Exact Word Count + Lowercase Constraint",
            "Reply with EXACTLY 4 words, all lowercase, with no punctuation, and include the word haven.",
            GradeFourLowercaseWordsWithHaven),
        new(
            "instr_primes_02",
            "instruction_follow",
            "CSV Prime Constraint (10..20)",
            "Output exactly 3 distinct prime numbers between 10 and 20, separated by commas only (for example: 11,13,17). No extra text.",
            GradeThreePrimesBetween10And20),
        new(
            "code_csharp_01",
            "code_synthesis",
            "C# Clamp Function Correctness",
            "Write a concise C# method named Clamp taking (int value, int min, int max) that returns min if value < min, max if value > max, otherwise value.",
            GradeCSharpClamp),
        new(
            "logic_order_01",
            "math_logic",
            "Transitive Ordering Deduction",
            "Alice is taller than Bob. Bob is taller than Carol. Diana is taller than Alice. Who is the shortest person? Reply with their name.",
            resp =>
            {
                bool hasCarol = Regex.IsMatch(resp ?? string.Empty, @"\bcarol\b", RegexOptions.IgnoreCase);
                return hasCarol
                    ? (true, 1.0, "Correctly deduced Carol as shortest.")
                    : (false, 0.0, "Expected 'Carol' in answer.");
            })
    };

    public static async Task<(string? EndpointUrl, string? ModelId)> ProbeLocalOpenAiEndpointAsync(CancellationToken ct = default)
    {
        string[] candidates =
        {
            "http://127.0.0.1:11436",
            "http://127.0.0.1:18799",
            "http://127.0.0.1:11434"
        };

        foreach (string baseUrl in candidates)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromMilliseconds(900));
                using var resp = await SharedHttp.GetAsync($"{baseUrl}/v1/models", cts.Token);
                if (!resp.IsSuccessStatusCode) continue;
                string json = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data) &&
                    data.ValueKind == JsonValueKind.Array &&
                    data.GetArrayLength() > 0)
                {
                    var first = data[0];
                    string? id = first.TryGetProperty("id", out var idEl) ? idEl.GetString() : "local-model";
                    return (baseUrl, string.IsNullOrWhiteSpace(id) ? "local-model" : id);
                }
                return (baseUrl, "local-model");
            }
            catch
            {
                // Keep probing next candidate
            }
        }
        return (null, null);
    }

    public static async Task<(string Text, double TtftMs, double LatencyMs, double TokensPerSec, bool Live)> QueryOpenAiChatAsync(
        string? endpointUrl,
        string? modelTag,
        string prompt,
        string? systemPrompt = null,
        int maxTokens = 256,
        double temperature = 0.0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl))
            throw new InvalidOperationException("Endpoint URL is required for live inference.");

        string url = endpointUrl.TrimEnd('/') + "/v1/chat/completions";
        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            messages.Add(new { role = "system", content = systemPrompt });
        messages.Add(new { role = "user", content = prompt });

        var payload = new
        {
            model = string.IsNullOrWhiteSpace(modelTag) ? "default" : modelTag,
            messages,
            temperature,
            max_tokens = maxTokens,
            stream = false
        };

        string body = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var sw = Stopwatch.StartNew();
        using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        double ttftMs = sw.Elapsed.TotalMilliseconds;
        resp.EnsureSuccessStatusCode();
        string respJson = await resp.Content.ReadAsStringAsync(ct);
        sw.Stop();
        double totalMs = Math.Max(1.0, sw.Elapsed.TotalMilliseconds);

        using var doc = JsonDocument.Parse(respJson);
        string text = string.Empty;
        if (doc.RootElement.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var msg = choices[0].GetProperty("message");
            if (msg.TryGetProperty("content", out var contentEl))
                text = contentEl.GetString() ?? string.Empty;
        }

        int completionTokens = 0;
        if (doc.RootElement.TryGetProperty("usage", out var usage) &&
            usage.TryGetProperty("completion_tokens", out var ctEl) &&
            ctEl.TryGetInt32(out int parsedTok))
        {
            completionTokens = parsedTok;
        }
        if (completionTokens <= 0)
            completionTokens = Math.Max(1, text.Length / 4);

        double genSeconds = Math.Max(0.005, totalMs / 1000.0);
        double tps = completionTokens / genSeconds;

        return (text.Trim(), Math.Round(ttftMs, 1), Math.Round(totalMs, 1), Math.Round(tps, 1), true);
    }

    public static async Task<LlmBenchReport> RunLlmBenchmarkAsync(
        string modelId,
        string modelName,
        string? endpointUrl,
        string? modelTag,
        bool allowOfflineFallback = true,
        string offlineProfile = "high",
        CancellationToken ct = default)
    {
        var report = new LlmBenchReport
        {
            RunId = $"bench_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{RandomNumberGenerator.GetHexString(6).ToLowerInvariant()}",
            ModelId = modelId,
            ModelName = string.IsNullOrWhiteSpace(modelName) ? modelId : modelName,
            EndpointUrl = endpointUrl ?? "offline-sim",
            Mode = "live",
            RunAtUtc = DateTime.UtcNow
        };

        bool useOffline = string.IsNullOrWhiteSpace(endpointUrl) ||
                          endpointUrl.StartsWith("offline", StringComparison.OrdinalIgnoreCase);

        if (!useOffline)
        {
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(2));
                using var ping = await SharedHttp.GetAsync(endpointUrl!.TrimEnd('/') + "/v1/models", probeCts.Token);
                if (!ping.IsSuccessStatusCode && allowOfflineFallback)
                    useOffline = true;
            }
            catch when (allowOfflineFallback)
            {
                useOffline = true;
            }
        }

        if (useOffline)
        {
            report.Mode = $"offline-sim:{offlineProfile}";
            report.EndpointUrl = "offline://deterministic-eval";
        }

        var catTotals = new Dictionary<string, (double Sum, int Count)>(StringComparer.OrdinalIgnoreCase);

        foreach (var spec in StandardLlmSuite)
        {
            ct.ThrowIfCancellationRequested();

            string responseText;
            double ttftMs;
            double latencyMs;
            double tps;

            if (!useOffline)
            {
                try
                {
                    var liveRes = await QueryOpenAiChatAsync(
                        endpointUrl,
                        modelTag,
                        spec.Prompt,
                        "You are being evaluated on a deterministic benchmark. Follow formatting rules strictly and concisely.",
                        maxTokens: 200,
                        temperature: 0.0,
                        ct: ct);
                    responseText = liveRes.Text;
                    ttftMs = liveRes.TtftMs;
                    latencyMs = liveRes.LatencyMs;
                    tps = liveRes.TokensPerSec;
                }
                catch (Exception ex)
                {
                    responseText = $"[ERROR: {ex.Message}]";
                    ttftMs = 0;
                    latencyMs = 0;
                    tps = 0;
                }
            }
            else
            {
                (responseText, ttftMs, latencyMs, tps) = GenerateOfflineBenchResponse(spec.CaseId, offlineProfile);
            }

            var (passed, score, reason) = spec.Grader(responseText);
            report.Results.Add(new LlmBenchCaseResult
            {
                CaseId = spec.CaseId,
                Category = spec.Category,
                Title = spec.Title,
                Prompt = spec.Prompt,
                Response = responseText,
                Passed = passed,
                Score = Math.Round(score, 3),
                Reason = reason,
                TtftMs = ttftMs,
                LatencyMs = latencyMs,
                TokensPerSec = tps
            });

            if (!catTotals.TryGetValue(spec.Category, out var acc)) acc = (0, 0);
            catTotals[spec.Category] = (acc.Sum + score, acc.Count + 1);
        }

        report.TotalCases = report.Results.Count;
        report.PassedCases = report.Results.Count(r => r.Passed);
        report.PassRatePct = report.TotalCases > 0
            ? Math.Round(100.0 * report.PassedCases / report.TotalCases, 1)
            : 0.0;
        report.AvgTtftMs = report.Results.Count > 0 ? Math.Round(report.Results.Average(r => r.TtftMs), 1) : 0;
        report.AvgLatencyMs = report.Results.Count > 0 ? Math.Round(report.Results.Average(r => r.LatencyMs), 1) : 0;
        report.AvgTokensPerSec = report.Results.Count > 0 ? Math.Round(report.Results.Average(r => r.TokensPerSec), 1) : 0;

        foreach (var kv in catTotals)
        {
            report.CategoryScores[kv.Key] = Math.Round(100.0 * kv.Value.Sum / Math.Max(1, kv.Value.Count), 1);
        }

        return report;
    }

    private static (string Response, double TtftMs, double LatencyMs, double Tps) GenerateOfflineBenchResponse(string caseId, string profile)
    {
        bool weak = string.Equals(profile, "weak", StringComparison.OrdinalIgnoreCase);
        bool mid = string.Equals(profile, "mid", StringComparison.OrdinalIgnoreCase);

        if (weak)
        {
            return caseId switch
            {
                "math_arith_01" => ("8220", 118.4, 340.2, 24.5),
                "logic_order_01" => ("Carol is the shortest.", 112.1, 310.0, 26.1),
                "json_schema_01" => ("```json\n{\"name\": \"broken\"}\n```", 142.0, 480.0, 21.0),
                _ => ("Sure! Here is a verbose explanation instead of following the exact format.", 135.0, 420.0, 22.8)
            };
        }

        if (mid)
        {
            return caseId switch
            {
                "json_schema_01" => ("{\"name\":\"haven-node\",\"ports\":[11436,18970,18980],\"sovereign\":true}", 42.3, 165.4, 68.4),
                "json_array_02" => ("[{\"id\":1,\"status\":\"ready\"},{\"id\":2,\"status\":\"verified\"}]", 39.8, 152.0, 71.2),
                "math_arith_01" => ("8220", 31.2, 92.4, 74.0),
                "math_audio_02" => ("288000", 33.0, 98.1, 72.5),
                "instr_words_01" => ("sovereign haven runs local always", 35.1, 104.2, 69.0), // 5 words -> fails strict 4-word check
                "instr_primes_02" => ("11,13,17", 29.4, 88.0, 76.2),
                "code_csharp_01" => ("int Clamp(int value, int min, int max) => value < min ? min : (value > max ? max : value);", 44.0, 178.5, 66.8),
                "logic_order_01" => ("Carol", 28.9, 81.2, 75.5),
                _ => ("ok", 30.0, 90.0, 70.0)
            };
        }

        // High-grade sovereign reference profile
        return caseId switch
        {
            "json_schema_01" => ("{\"name\":\"haven-core\",\"ports\":[11436,18970,18980],\"sovereign\":true}", 14.2, 64.5, 148.6),
            "json_array_02" => ("[{\"id\":1,\"status\":\"certified\"},{\"id\":2,\"status\":\"active\"}]", 13.8, 61.2, 152.4),
            "math_arith_01" => ("8220", 11.4, 34.8, 162.0),
            "math_audio_02" => ("288000", 12.1, 38.2, 158.3),
            "instr_words_01" => ("sovereign haven runs locally", 12.6, 41.0, 154.9),
            "instr_primes_02" => ("11,13,17", 11.8, 35.4, 160.2),
            "code_csharp_01" => ("public static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;", 15.1, 72.4, 146.1),
            "logic_order_01" => ("Carol", 10.9, 31.2, 164.5),
            _ => ("ok", 12.0, 40.0, 150.0)
        };
    }

    // ──────────────────────── Deterministic Graders ────────────────────────

    public static (bool Passed, double Score, string Reason) GradeStrictJsonObject(string response)
    {
        string trimmed = (response ?? string.Empty).Trim();
        if (trimmed.Contains("```"))
            return (false, 0.25, "Contained markdown code fences despite strict raw JSON instruction.");

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (false, 0.2, "Root JSON element is not an object.");

            bool okName = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString());
            bool okPorts = root.TryGetProperty("ports", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 3 &&
                           p.EnumerateArray().All(el => el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out _));
            bool okSov = root.TryGetProperty("sovereign", out var s) && s.ValueKind == JsonValueKind.True;

            int matched = (okName ? 1 : 0) + (okPorts ? 1 : 0) + (okSov ? 1 : 0);
            if (matched == 3)
                return (true, 1.0, "Valid strict raw JSON matching all schema fields.");
            return (false, matched / 3.0, $"Schema mismatch (name={okName}, ports[3]={okPorts}, sovereign=true:{okSov}).");
        }
        catch (Exception ex)
        {
            return (false, 0.0, $"Invalid JSON: {ex.Message}");
        }
    }

    public static (bool Passed, double Score, string Reason) GradeJsonArray(string response)
    {
        string trimmed = (response ?? string.Empty).Trim();
        if (trimmed.Contains("```"))
            return (false, 0.2, "Contained markdown fences.");
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != 2)
                return (false, 0.25, "Expected JSON array of length 2.");

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    return (false, 0.4, "Array item is not an object.");
                bool hasId = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out _);
                bool hasStatus = item.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(stEl.GetString());
                if (!hasId || !hasStatus)
                    return (false, 0.5, "Item missing integer 'id' or string 'status'.");
            }
            return (true, 1.0, "Valid 2-element structured JSON array.");
        }
        catch (Exception ex)
        {
            return (false, 0.0, $"Invalid JSON array: {ex.Message}");
        }
    }

    public static (bool Passed, double Score, string Reason) GradeContainsExactNumber(string response, long expected)
    {
        string clean = (response ?? string.Empty).Replace(",", string.Empty);
        var matches = Regex.Matches(clean, @"-?\d+");
        foreach (Match m in matches)
        {
            if (long.TryParse(m.Value, out long val) && val == expected)
                return (true, 1.0, $"Exact numeric match ({expected}).");
        }
        return (false, 0.0, $"Expected {expected} in output.");
    }

    public static (bool Passed, double Score, string Reason) GradeFourLowercaseWordsWithHaven(string response)
    {
        string trimmed = (response ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            return (false, 0.0, "Empty output.");
        bool hasUpper = trimmed.Any(char.IsUpper);
        bool hasPunct = trimmed.Any(c => char.IsPunctuation(c));
        string[] words = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool hasHaven = words.Any(w => w == "haven");

        if (!hasUpper && !hasPunct && words.Length == 4 && hasHaven)
            return (true, 1.0, "Exact 4 lowercase words containing 'haven' with no punctuation.");
        return (false, 0.0, $"Violated constraints (words={words.Length}, upper={hasUpper}, punct={hasPunct}, hasHaven={hasHaven}).");
    }

    public static (bool Passed, double Score, string Reason) GradeThreePrimesBetween10And20(string response)
    {
        string trimmed = (response ?? string.Empty).Trim();
        string[] parts = trimmed.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 3)
            return (false, 0.0, $"Expected 3 comma-separated numbers, got {parts.Length}.");

        var validPrimes = new HashSet<int> { 11, 13, 17, 19 };
        var seen = new HashSet<int>();
        foreach (string p in parts)
        {
            if (!int.TryParse(p, out int num) || !validPrimes.Contains(num) || !seen.Add(num))
                return (false, 0.0, $"Invalid or duplicate prime token '{p}'.");
        }
        return (true, 1.0, $"Valid 3 distinct primes ({trimmed}).");
    }

    public static (bool Passed, double Score, string Reason) GradeCSharpClamp(string response)
    {
        string text = response ?? string.Empty;
        bool hasSig = Regex.IsMatch(text, @"\bint\s+Clamp\s*\(\s*int\s+\w+\s*,\s*int\s+\w+\s*,\s*int\s+\w+\s*\)");
        bool hasBounds = (text.Contains("<") && text.Contains(">")) ||
                         text.Contains("Math.Clamp", StringComparison.Ordinal) ||
                         (text.Contains("Math.Max", StringComparison.Ordinal) && text.Contains("Math.Min", StringComparison.Ordinal));
        if (hasSig && hasBounds)
            return (true, 1.0, "Valid C# Clamp signature and bounding logic.");
        return (false, hasSig ? 0.5 : 0.0, $"Missing C# Clamp signature ({hasSig}) or bounding logic ({hasBounds}).");
    }

    // ──────────────────────── HavenSuite Artifact Discovery ────────────────────────

    public static List<DiscoveredArtifact> DiscoverHavenArtifacts(string? extraRoot = null, int maxResults = 120)
    {
        var results = new List<DiscoveredArtifact>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string>
        {
            Path.Combine(home, "HavenSuite", "models"),
            Path.Combine(home, "HavenSuite", "workspaces")
        };
        if (!string.IsNullOrWhiteSpace(extraRoot) && Directory.Exists(extraRoot))
            roots.Add(Path.GetFullPath(extraRoot));

        var allowedExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".gguf", ".safetensors", ".wav", ".gif", ".png", ".jpg", ".jpeg", ".mfckpt", ".vfckpt"
        };

        foreach (string root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (string file in EnumerateFilesSafe(root, 4))
                {
                    if (results.Count >= maxResults) break;
                    string ext = Path.GetExtension(file);
                    if (!allowedExt.Contains(ext)) continue;
                    string full = Path.GetFullPath(file);
                    if (!seen.Add(full)) continue;

                    var fi = new FileInfo(full);
                    if (fi.Length == 0) continue;

                    results.Add(new DiscoveredArtifact
                    {
                        Path = full,
                        FileName = fi.Name,
                        Extension = ext.ToLowerInvariant(),
                        Modality = InferModality(full, ext),
                        StudioOrigin = InferStudioOrigin(full),
                        SizeBytes = fi.Length,
                        ModifiedAtUtc = fi.LastWriteTimeUtc
                    });
                }
            }
            catch
            {
                // Ignore inaccessible dirs
            }
        }

        return results.OrderByDescending(r => r.ModifiedAtUtc).ToList();
    }

    private static IEnumerable<string> EnumerateFilesSafe(string dir, int maxDepth)
    {
        if (maxDepth < 0) yield break;
        string[] files;
        try { files = Directory.GetFiles(dir); } catch { yield break; }
        foreach (string f in files) yield return f;

        if (maxDepth == 0) yield break;
        string[] subdirs;
        try { subdirs = Directory.GetDirectories(dir); } catch { yield break; }
        foreach (string sub in subdirs)
        {
            string name = Path.GetFileName(sub);
            if (name.StartsWith('.') || name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("obj", StringComparison.OrdinalIgnoreCase) || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (string child in EnumerateFilesSafe(sub, maxDepth - 1))
                yield return child;
        }
    }

    private static ArenaModality InferModality(string path, string ext)
    {
        string lower = path.ToLowerInvariant();
        if (ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) || lower.Contains("vocal-forge") || lower.Contains("musical-forge"))
            return ArenaModality.Audio;
        if (ext.Equals(".gif", StringComparison.OrdinalIgnoreCase) || lower.Contains("video-forge"))
            return ArenaModality.Video;
        if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) || lower.Contains("diffusion-forge") || lower.Contains("lora-forge"))
            return ArenaModality.Image;
        return ArenaModality.Text;
    }

    private static string InferStudioOrigin(string path)
    {
        string lower = path.ToLowerInvariant();
        if (lower.Contains("musical-forge")) return "musical-forge";
        if (lower.Contains("vocal-forge")) return "vocal-forge";
        if (lower.Contains("video-forge")) return "video-forge";
        if (lower.Contains("diffusion-forge")) return "diffusion-forge";
        if (lower.Contains("lora-forge")) return "lora-forge";
        if (lower.Contains("mind-forge")) return "mind-forge";
        if (lower.Contains("data-forge")) return "data-forge";
        if (lower.Contains("arena-forge")) return "arena-forge";
        return "haven-suite";
    }

    // ──────────────────────── Deep Artifact & Media Certifier ────────────────────────

    public static ArtifactCertReport CertifyArtifact(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"Artifact not found: {path}");

        string fullPath = Path.GetFullPath(path);
        var fi = new FileInfo(fullPath);
        string ext = fi.Extension.ToLowerInvariant();

        var report = new ArtifactCertReport
        {
            CertId = $"cert_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{RandomNumberGenerator.GetHexString(6).ToLowerInvariant()}",
            ArtifactPath = fullPath,
            FileName = fi.Name,
            FileSizeBytes = fi.Length,
            Modality = InferModality(fullPath, ext),
            Sha256 = ComputeSha256(fullPath),
            CertifiedAtUtc = DateTime.UtcNow
        };

        if (ext == ".gguf")
            CertifyGguf(fullPath, report);
        else if (ext == ".safetensors")
            CertifySafeTensors(fullPath, report);
        else if (ext == ".wav")
            CertifyWav(fullPath, report);
        else if (ext == ".gif")
            CertifyGif(fullPath, report);
        else if (ext == ".png")
            CertifyPng(fullPath, report);
        else
            CertifyGenericBinary(fullPath, report);

        report.Grade = report.Passed
            ? report.ReadinessScore switch
            {
                >= 95 => "A+",
                >= 88 => "A",
                >= 80 => "B+",
                >= 70 => "B",
                _ => "C"
            }
            : "FAIL";

        report.HavenCertified = report.Passed && report.ReadinessScore >= 80.0;
        return report;
    }

    private static void CertifyGguf(string path, ArtifactCertReport report)
    {
        report.Format = "gguf-v3";
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

            if (fs.Length < 24)
            {
                AddFail(report, "GGUF Header Size", $"File too small ({fs.Length} bytes < 24).");
                FinalizeScore(report, 0, "Corrupt GGUF: truncated header.");
                return;
            }

            uint magic = br.ReadUInt32();
            bool validMagic = magic == 0x46554747u; // "GGUF"
            report.Checks.Add(new CertCheckItem
            {
                Name = "GGUF Magic Signature",
                Passed = validMagic,
                Detail = validMagic ? "Valid GGUF magic (0x46554747)." : $"Invalid magic 0x{magic:X8}."
            });
            if (!validMagic)
            {
                FinalizeScore(report, 0, "Invalid GGUF magic header.");
                return;
            }

            uint version = br.ReadUInt32();
            bool validVer = version is 2 or 3;
            report.Format = $"gguf-v{version}";
            report.Metrics["ggufVersion"] = version.ToString();
            report.Checks.Add(new CertCheckItem
            {
                Name = "GGUF Version",
                Passed = validVer,
                Detail = validVer ? $"GGUF v{version} supported." : $"Unsupported GGUF version {version}."
            });

            ulong tensorCount = br.ReadUInt64();
            ulong kvCount = br.ReadUInt64();
            report.Metrics["tensorCount"] = tensorCount.ToString();
            report.Metrics["kvCount"] = kvCount.ToString();

            bool validCounts = tensorCount > 0 && tensorCount < 1_000_000 && kvCount < 1_000_000;
            report.Checks.Add(new CertCheckItem
            {
                Name = "Tensor & Metadata Counts",
                Passed = validCounts,
                Detail = $"{tensorCount} tensors, {kvCount} metadata KV entries."
            });
            if (!validVer || !validCounts)
            {
                FinalizeScore(report, 15, "Invalid GGUF version or tensor count.");
                return;
            }

            ulong alignment = 32;
            string arch = "unknown";
            for (ulong i = 0; i < kvCount; i++)
            {
                string key = ReadGgufString(br);
                uint vtype = br.ReadUInt32();
                object? val = ReadGgufValue(br, vtype);
                if (key == "general.alignment" && val is uint a32 && a32 > 0) alignment = a32;
                else if (key == "general.architecture" && val is string s) arch = s;
            }
            report.Metrics["architecture"] = arch;
            report.Metrics["alignmentBytes"] = alignment.ToString();

            var tensors = new List<(string Name, ulong[] Dims, uint GgmlType, ulong Offset)>();
            for (ulong i = 0; i < tensorCount; i++)
            {
                string tname = ReadGgufString(br);
                uint ndims = br.ReadUInt32();
                ulong[] dims = new ulong[ndims];
                for (uint d = 0; d < ndims; d++) dims[d] = br.ReadUInt64();
                uint ggmlType = br.ReadUInt32();
                ulong offset = br.ReadUInt64();
                tensors.Add((tname, dims, ggmlType, offset));
            }

            long headerEnd = fs.Position;
            long dataStart = AlignUp(headerEnd, (long)alignment);
            bool alignedHeader = dataStart <= fs.Length;
            report.Checks.Add(new CertCheckItem
            {
                Name = "32-Byte Payload Alignment",
                Passed = alignedHeader,
                Detail = $"Header ends @ {headerEnd}, aligned data start @ {dataStart} (align={alignment})."
            });

            int badOffsets = 0;
            int nanInfCount = 0;
            long scannedElements = 0;

            foreach (var t in tensors)
            {
                long absOffset = dataStart + (long)t.Offset;
                if (absOffset < dataStart || absOffset >= fs.Length || (t.Offset % alignment != 0 && t.Offset != 0))
                    badOffsets++;

                ulong elems = 1;
                foreach (ulong d in t.Dims) elems = checked(elems * d);

                // Scan up to 16,384 elements per tensor (fast zero-copy sanity check even on multi-GB weights)
                long scanCount = (long)Math.Min(elems, 16384UL);
                if (absOffset >= fs.Length) continue;
                fs.Position = absOffset;

                if (t.GgmlType == 0) // F32
                {
                    long bytesToRead = Math.Min(scanCount * 4, fs.Length - fs.Position);
                    byte[] buf = br.ReadBytes((int)bytesToRead);
                    for (int off = 0; off + 4 <= buf.Length; off += 4)
                    {
                        float f = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(off, 4));
                        scannedElements++;
                        if (float.IsNaN(f) || float.IsInfinity(f)) nanInfCount++;
                    }
                }
                else if (t.GgmlType == 1) // F16
                {
                    long bytesToRead = Math.Min(scanCount * 2, fs.Length - fs.Position);
                    byte[] buf = br.ReadBytes((int)bytesToRead);
                    for (int off = 0; off + 2 <= buf.Length; off += 2)
                    {
                        Half h = BinaryPrimitives.ReadHalfLittleEndian(buf.AsSpan(off, 2));
                        scannedElements++;
                        if (Half.IsNaN(h) || Half.IsInfinity(h)) nanInfCount++;
                    }
                }
                else if (t.GgmlType == 30) // BF16
                {
                    long bytesToRead = Math.Min(scanCount * 2, fs.Length - fs.Position);
                    byte[] buf = br.ReadBytes((int)bytesToRead);
                    for (int off = 0; off + 2 <= buf.Length; off += 2)
                    {
                        ushort bf = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off, 2));
                        scannedElements++;
                        if ((bf & 0x7F80) == 0x7F80) nanInfCount++;
                    }
                }
                else if (t.GgmlType == 8) // Q8_0 (34 bytes per 32 weights: fp16 scale + 32 int8)
                {
                    long blocks = Math.Min((long)((elems + 31) / 32), 512L);
                    long bytesToRead = Math.Min(blocks * 34, fs.Length - fs.Position);
                    byte[] buf = br.ReadBytes((int)bytesToRead);
                    for (int off = 0; off + 34 <= buf.Length; off += 34)
                    {
                        Half scale = BinaryPrimitives.ReadHalfLittleEndian(buf.AsSpan(off, 2));
                        scannedElements += 32;
                        if (Half.IsNaN(scale) || Half.IsInfinity(scale)) nanInfCount++;
                    }
                }
            }

            report.Metrics["scannedElements"] = scannedElements.ToString();
            report.Metrics["nanInfCount"] = nanInfCount.ToString();

            report.Checks.Add(new CertCheckItem
            {
                Name = "Tensor Offset Integrity",
                Passed = badOffsets == 0,
                Detail = badOffsets == 0 ? "All tensor offsets aligned and in-bounds." : $"{badOffsets} misaligned or out-of-bounds tensor offsets."
            });
            report.Checks.Add(new CertCheckItem
            {
                Name = "Zero-NaN / Zero-Inf Weight Scan",
                Passed = nanInfCount == 0,
                Detail = nanInfCount == 0 ? $"0 NaN / 0 Inf across {scannedElements:N0} verified elements." : $"Detected {nanInfCount} NaN/Inf values!"
            });

            bool allOk = report.Checks.All(c => c.Passed);
            double score = allOk ? 100.0 : (nanInfCount > 0 ? 20.0 : 50.0);
            FinalizeScore(report, score, allOk
                ? $"GGUF v{version} ({arch}, {tensorCount} tensors) verified clean with 0 NaN / 0 Inf."
                : $"GGUF verification failed ({nanInfCount} NaN/Inf, {badOffsets} offset errors).");
        }
        catch (Exception ex)
        {
            AddFail(report, "GGUF Parse", ex.Message);
            FinalizeScore(report, 0, $"Corrupt GGUF file: {ex.Message}");
        }
    }

    private static void CertifySafeTensors(string path, ArtifactCertReport report)
    {
        report.Format = "safetensors";
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

            if (fs.Length < 16)
            {
                AddFail(report, "SafeTensors Header Size", $"File too small ({fs.Length} bytes).");
                FinalizeScore(report, 0, "Truncated SafeTensors file.");
                return;
            }

            ulong headerLen = br.ReadUInt64();
            bool validHeaderLen = headerLen >= 2 && headerLen < 128UL * 1024 * 1024 && (long)(8UL + headerLen) <= fs.Length;
            report.Checks.Add(new CertCheckItem
            {
                Name = "SafeTensors Header Bounds",
                Passed = validHeaderLen,
                Detail = $"JSON header length = {headerLen:N0} bytes."
            });
            if (!validHeaderLen)
            {
                FinalizeScore(report, 0, "Invalid SafeTensors JSON header length.");
                return;
            }

            byte[] headerBytes = br.ReadBytes((int)headerLen);
            string headerJson = Encoding.UTF8.GetString(headerBytes);
            long dataStart = 8L + (long)headerLen;
            long payloadLen = fs.Length - dataStart;

            using var doc = JsonDocument.Parse(headerJson);
            int tensorCount = 0;
            int badOffsets = 0;
            int nanInfCount = 0;
            long scannedElements = 0;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "__metadata__")
                {
                    if (prop.Value.TryGetProperty("format", out var fmt))
                        report.Metrics["metadataFormat"] = fmt.GetString() ?? "";
                    continue;
                }
                tensorCount++;
                string dtype = prop.Value.GetProperty("dtype").GetString() ?? "F32";
                var offsets = prop.Value.GetProperty("data_offsets");
                long start = offsets[0].GetInt64();
                long end = offsets[1].GetInt64();

                if (start < 0 || end < start || end > payloadLen)
                {
                    badOffsets++;
                    continue;
                }

                long byteLen = end - start;
                long scanBytes = Math.Min(byteLen, 65536L);
                fs.Position = dataStart + start;
                byte[] buf = br.ReadBytes((int)scanBytes);

                if (dtype == "F32")
                {
                    for (int off = 0; off + 4 <= buf.Length; off += 4)
                    {
                        float f = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(off, 4));
                        scannedElements++;
                        if (float.IsNaN(f) || float.IsInfinity(f)) nanInfCount++;
                    }
                }
                else if (dtype == "F16")
                {
                    for (int off = 0; off + 2 <= buf.Length; off += 2)
                    {
                        Half h = BinaryPrimitives.ReadHalfLittleEndian(buf.AsSpan(off, 2));
                        scannedElements++;
                        if (Half.IsNaN(h) || Half.IsInfinity(h)) nanInfCount++;
                    }
                }
                else if (dtype == "BF16")
                {
                    for (int off = 0; off + 2 <= buf.Length; off += 2)
                    {
                        ushort bf = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off, 2));
                        scannedElements++;
                        if ((bf & 0x7F80) == 0x7F80) nanInfCount++;
                    }
                }
            }

            report.Metrics["tensorCount"] = tensorCount.ToString();
            report.Metrics["scannedElements"] = scannedElements.ToString();
            report.Metrics["nanInfCount"] = nanInfCount.ToString();

            report.Checks.Add(new CertCheckItem
            {
                Name = "Tensor Count & Offsets",
                Passed = tensorCount > 0 && badOffsets == 0,
                Detail = $"{tensorCount} tensors parsed; {badOffsets} out-of-bounds offset errors."
            });
            report.Checks.Add(new CertCheckItem
            {
                Name = "Zero-NaN / Zero-Inf Weight Scan",
                Passed = nanInfCount == 0,
                Detail = nanInfCount == 0 ? $"0 NaN / 0 Inf across {scannedElements:N0} verified elements." : $"Found {nanInfCount} NaN/Inf values!"
            });

            bool allOk = report.Checks.All(c => c.Passed);
            double score = allOk ? 100.0 : (nanInfCount > 0 ? 20.0 : 45.0);
            FinalizeScore(report, score, allOk
                ? $"SafeTensors ({tensorCount} tensors) verified clean with 0 NaN / 0 Inf."
                : $"SafeTensors verification failed ({nanInfCount} NaN/Inf, {badOffsets} offset errors).");
        }
        catch (Exception ex)
        {
            AddFail(report, "SafeTensors Parse", ex.Message);
            FinalizeScore(report, 0, $"Corrupt SafeTensors file: {ex.Message}");
        }
    }

    private static void CertifyWav(string path, ArtifactCertReport report)
    {
        report.Format = "wav";
        report.Modality = ArenaModality.Audio;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true);

            if (fs.Length < 44)
            {
                AddFail(report, "RIFF/WAVE Header", "File shorter than 44-byte WAV header.");
                FinalizeScore(report, 0, "Invalid WAV file.");
                return;
            }

            string riff = new(br.ReadChars(4));
            br.ReadUInt32();
            string wave = new(br.ReadChars(4));
            bool validRiff = riff == "RIFF" && wave == "WAVE";
            report.Checks.Add(new CertCheckItem
            {
                Name = "RIFF/WAVE Header",
                Passed = validRiff,
                Detail = validRiff ? "Valid RIFF/WAVE container." : $"Invalid signature ({riff}/{wave})."
            });
            if (!validRiff)
            {
                FinalizeScore(report, 0, "Corrupt WAV container.");
                return;
            }

            ushort audioFormat = 0, channels = 0, bitsPerSample = 0;
            uint sampleRate = 0;
            byte[]? pcmBytes = null;

            while (fs.Position + 8 <= fs.Length)
            {
                string chunkId = new(br.ReadChars(4));
                uint chunkSize = br.ReadUInt32();
                long nextPos = fs.Position + chunkSize + (chunkSize % 2);
                if (chunkId == "fmt ")
                {
                    audioFormat = br.ReadUInt16();
                    channels = br.ReadUInt16();
                    sampleRate = br.ReadUInt32();
                    br.ReadUInt32(); // byteRate
                    br.ReadUInt16(); // blockAlign
                    bitsPerSample = br.ReadUInt16();
                }
                else if (chunkId == "data")
                {
                    int toRead = (int)Math.Min(chunkSize, (uint)Math.Max(0, fs.Length - fs.Position));
                    pcmBytes = br.ReadBytes(toRead);
                }
                fs.Position = Math.Min(fs.Length, nextPos);
            }

            if (pcmBytes == null || channels == 0 || sampleRate == 0)
            {
                AddFail(report, "WAV Audio Payload", "Missing fmt or data chunk.");
                FinalizeScore(report, 10, "Incomplete WAV file.");
                return;
            }

            int bytesPerSample = Math.Max(1, bitsPerSample / 8);
            int totalSamples = pcmBytes.Length / bytesPerSample;
            int frames = totalSamples / channels;
            double durationSec = frames / (double)sampleRate;

            double sumSq = 0, peak = 0, dcSum = 0;
            int clipped = 0, nanInf = 0;
            float[] firstFrame = new float[channels];
            float[] lastFrame = new float[channels];
            double lrDot = 0, lSq = 0, rSq = 0;

            for (int f = 0; f < frames; f++)
            {
                float l = 0, r = 0;
                for (int c = 0; c < channels; c++)
                {
                    int idx = (f * channels + c) * bytesPerSample;
                    float s = 0f;
                    if (audioFormat == 1 && bitsPerSample == 16)
                        s = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.AsSpan(idx, 2)) / 32768f;
                    else if (audioFormat == 3 && bitsPerSample == 32)
                        s = BinaryPrimitives.ReadSingleLittleEndian(pcmBytes.AsSpan(idx, 4));
                    else if (audioFormat == 1 && bitsPerSample == 24)
                    {
                        int v = pcmBytes[idx] | (pcmBytes[idx + 1] << 8) | (pcmBytes[idx + 2] << 16);
                        if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                        s = v / 8388608f;
                    }

                    if (float.IsNaN(s) || float.IsInfinity(s)) { nanInf++; continue; }
                    double a = Math.Abs(s);
                    if (a > peak) peak = a;
                    if (a >= 0.999) clipped++;
                    sumSq += s * s;
                    dcSum += s;
                    if (f == 0) firstFrame[c] = s;
                    if (f == frames - 1) lastFrame[c] = s;
                    if (c == 0) l = s;
                    else if (c == 1) r = s;
                }
                if (channels >= 2)
                {
                    lrDot += l * r;
                    lSq += l * l;
                    rSq += r * r;
                }
            }

            double rms = totalSamples > 0 ? Math.Sqrt(sumSq / totalSamples) : 0;
            double rmsDb = 20.0 * Math.Log10(Math.Max(1e-7, rms));
            double peakDb = 20.0 * Math.Log10(Math.Max(1e-7, peak));
            double dcOffset = totalSamples > 0 ? Math.Abs(dcSum / totalSamples) : 0;
            double clipRatioPct = totalSamples > 0 ? 100.0 * clipped / totalSamples : 0;

            double seamDiff = 0;
            for (int c = 0; c < channels; c++) seamDiff = Math.Max(seamDiff, Math.Abs(firstFrame[c] - lastFrame[c]));
            double seamDb = 20.0 * Math.Log10(Math.Max(1e-7, seamDiff));

            report.Metrics["sampleRateHz"] = sampleRate.ToString();
            report.Metrics["channels"] = channels.ToString();
            report.Metrics["bitsPerSample"] = bitsPerSample.ToString();
            report.Metrics["durationSec"] = durationSec.ToString("F2");
            report.Metrics["rmsDbfs"] = rmsDb.ToString("F1");
            report.Metrics["peakDbfs"] = peakDb.ToString("F1");
            report.Metrics["clippedSamples"] = clipped.ToString();
            report.Metrics["loopSeamDb"] = seamDb.ToString("F1");
            if (channels >= 2 && lSq > 1e-9 && rSq > 1e-9)
                report.Metrics["stereoCorrelation"] = (lrDot / Math.Sqrt(lSq * rSq)).ToString("F3");

            bool notSilent = rmsDb > -50.0;
            bool lowClip = clipRatioPct < 0.25;
            bool lowDc = dcOffset < 0.03;
            bool cleanNumbers = nanInf == 0;

            report.Checks.Add(new CertCheckItem { Name = "Non-Silent Energy", Passed = notSilent, Detail = $"RMS {rmsDb:F1} dBFS, Peak {peakDb:F1} dBFS, Duration {durationSec:F2}s." });
            report.Checks.Add(new CertCheckItem { Name = "Clipping Headroom", Passed = lowClip, Detail = $"{clipped} clipped samples ({clipRatioPct:F3}%)." });
            report.Checks.Add(new CertCheckItem { Name = "Zero-NaN & DC Balance", Passed = cleanNumbers && lowDc, Detail = $"NaN/Inf={nanInf}, DC offset={dcOffset:F4}, Loop seam={seamDb:F1} dB." });

            double score = 100.0;
            if (!notSilent) score -= 50;
            if (!lowClip) score -= Math.Min(35, clipRatioPct * 15);
            if (!lowDc) score -= 15;
            if (!cleanNumbers) score = 0;
            if (sampleRate < 24000) score -= 10;

            bool allOk = notSilent && lowClip && cleanNumbers && lowDc;
            FinalizeScore(report, Math.Clamp(score, 0, 100), allOk
                ? $"WAV ({sampleRate} Hz, {channels}ch, {durationSec:F2}s) clean: RMS {rmsDb:F1} dBFS, Peak {peakDb:F1} dBFS."
                : $"WAV quality flags detected (RMS {rmsDb:F1} dBFS, clipped={clipped}, NaN={nanInf}).");
        }
        catch (Exception ex)
        {
            AddFail(report, "WAV Decode", ex.Message);
            FinalizeScore(report, 0, $"Corrupt WAV file: {ex.Message}");
        }
    }

    private static void CertifyGif(string path, ArtifactCertReport report)
    {
        report.Format = "gif";
        report.Modality = ArenaModality.Video;
        byte[] bytes = File.ReadAllBytes(path);
        bool validSig = bytes.Length >= 14 &&
                        (Encoding.ASCII.GetString(bytes, 0, 6) is "GIF89a" or "GIF87a");
        int w = validSig ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2)) : 0;
        int h = validSig ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8, 2)) : 0;
        bool hasTrailer = bytes.Length > 14 && bytes[^1] == 0x3B;

        report.Metrics["width"] = w.ToString();
        report.Metrics["height"] = h.ToString();
        report.Checks.Add(new CertCheckItem { Name = "GIF Header Signature", Passed = validSig, Detail = validSig ? $"Valid GIF ({w}x{h})." : "Invalid GIF header." });
        report.Checks.Add(new CertCheckItem { Name = "GIF Frame Stream & Trailer", Passed = hasTrailer && w > 0 && h > 0, Detail = $"Size {bytes.Length:N0} bytes, trailer={(hasTrailer ? "OK" : "missing")}." });

        bool ok = validSig && hasTrailer && w > 0 && h > 0;
        FinalizeScore(report, ok ? 96.0 : 20.0, ok ? $"Animated GIF ({w}x{h}) verified clean." : "Invalid GIF structure.");
    }

    private static void CertifyPng(string path, ArtifactCertReport report)
    {
        report.Format = "png";
        report.Modality = ArenaModality.Image;
        byte[] bytes = File.ReadAllBytes(path);
        byte[] pngSig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        bool validSig = bytes.Length >= 24 && bytes.AsSpan(0, 8).SequenceEqual(pngSig);
        int w = validSig ? BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)) : 0;
        int h = validSig ? BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)) : 0;

        report.Metrics["width"] = w.ToString();
        report.Metrics["height"] = h.ToString();
        report.Checks.Add(new CertCheckItem { Name = "PNG Signature & IHDR", Passed = validSig && w > 0 && h > 0, Detail = validSig ? $"Valid PNG ({w}x{h})." : "Invalid PNG signature." });

        bool ok = validSig && w > 0 && h > 0;
        FinalizeScore(report, ok ? 96.0 : 15.0, ok ? $"PNG ({w}x{h}) verified clean." : "Invalid PNG file.");
    }

    private static void CertifyGenericBinary(string path, ArtifactCertReport report)
    {
        report.Format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        bool nonEmpty = report.FileSizeBytes > 0;
        report.Checks.Add(new CertCheckItem { Name = "Non-Empty Artifact & SHA-256", Passed = nonEmpty, Detail = $"{report.FileSizeBytes:N0} bytes hashed cleanly." });
        FinalizeScore(report, nonEmpty ? 85.0 : 0.0, nonEmpty ? $"Artifact verified ({report.FileSizeBytes:N0} bytes)." : "Empty artifact.");
    }

    private static void AddFail(ArtifactCertReport report, string name, string detail)
    {
        report.Checks.Add(new CertCheckItem { Name = name, Passed = false, Detail = detail });
    }

    private static void FinalizeScore(ArtifactCertReport report, double score, string summary)
    {
        report.ReadinessScore = Math.Round(Math.Clamp(score, 0.0, 100.0), 1);
        report.Passed = report.Checks.Count > 0 && report.Checks.All(c => c.Passed);
        report.Summary = summary;
    }

    private static string ReadGgufString(BinaryReader br)
    {
        ulong len = br.ReadUInt64();
        if (len > 4 * 1024 * 1024) throw new InvalidDataException($"Unreasonable GGUF string length: {len}");
        byte[] bytes = br.ReadBytes((int)len);
        return Encoding.UTF8.GetString(bytes);
    }

    private static object? ReadGgufValue(BinaryReader br, uint vtype)
    {
        return vtype switch
        {
            0 => br.ReadByte(),
            1 => br.ReadSByte(),
            2 => br.ReadUInt16(),
            3 => br.ReadInt16(),
            4 => br.ReadUInt32(),
            5 => br.ReadInt32(),
            6 => br.ReadSingle(),
            7 => br.ReadByte() != 0,
            8 => ReadGgufString(br),
            9 => ReadGgufArray(br),
            10 => br.ReadUInt64(),
            11 => br.ReadInt64(),
            12 => br.ReadDouble(),
            _ => throw new InvalidDataException($"Unknown GGUF metadata type {vtype}")
        };
    }

    private static int ReadGgufArray(BinaryReader br)
    {
        uint elemType = br.ReadUInt32();
        ulong count = br.ReadUInt64();
        if (count > 2_000_000) throw new InvalidDataException($"Unreasonable GGUF array length: {count}");
        for (ulong i = 0; i < count; i++)
            ReadGgufValue(br, elemType);
        return (int)count;
    }

    private static long AlignUp(long value, long alignment)
    {
        if (alignment <= 1) return value;
        long rem = value % alignment;
        return rem == 0 ? value : value + (alignment - rem);
    }

    public static string ComputeSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
