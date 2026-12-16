using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ArenaForge.Core;

/// <summary>
/// Generates publication-ready "Haven Certified" Markdown & JSON benchmark cards
/// combining Elo / Bradley-Terry standing, deterministic LLM benchmark scores,
/// and deep artifact integrity verification.
/// </summary>
public static class ModelCardCertifier
{
    public static HavenCertificationCard GenerateCard(
        ArenaWorkspacePaths paths,
        ArenaModelEntry? model,
        EloLeaderboardEntry? leaderboardEntry,
        LlmBenchReport? benchReport,
        ArtifactCertReport? artifactReport,
        string? customName = null,
        string version = "v1.0.0")
    {
        string modelId = model?.Id ?? leaderboardEntry?.ModelId ?? benchReport?.ModelId ?? "forged-model";
        string modelName = !string.IsNullOrWhiteSpace(customName)
            ? customName.Trim()
            : model?.Name ?? leaderboardEntry?.ModelName ?? benchReport?.ModelName ?? artifactReport?.FileName ?? modelId;
        ArenaModality modality = model?.Modality ?? leaderboardEntry?.Modality ?? artifactReport?.Modality ?? ArenaModality.Text;

        bool artifactPass = artifactReport == null || artifactReport.HavenCertified;
        bool benchPass = benchReport == null || benchReport.PassRatePct >= 75.0;
        bool hasAnyProof = artifactReport != null || benchReport != null || (leaderboardEntry != null && leaderboardEntry.Matches > 0);
        bool eloOk = leaderboardEntry == null || leaderboardEntry.Matches == 0 || leaderboardEntry.BradleyTerryRating >= 1450.0;

        bool certified = hasAnyProof && artifactPass && benchPass && eloOk;
        string badge = !hasAnyProof
            ? "PROVISIONAL"
            : certified
                ? "HAVEN_CERTIFIED"
                : "FAILED";

        string cardId = $"card_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{RandomNumberGenerator.GetHexString(6).ToLowerInvariant()}";
        string safeSlug = new string(modelId.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        if (string.IsNullOrWhiteSpace(safeSlug)) safeSlug = "model";

        string recordStr = leaderboardEntry != null
            ? $"{leaderboardEntry.Wins}W-{leaderboardEntry.Losses}L-{leaderboardEntry.Ties}T"
            : "0W-0L-0T";

        var card = new HavenCertificationCard
        {
            CardId = cardId,
            ModelId = modelId,
            ModelName = modelName,
            Modality = modality,
            Version = version,
            HavenCertified = certified,
            CertBadge = badge,
            EloRating = leaderboardEntry?.EloRating,
            BradleyTerryRating = leaderboardEntry?.BradleyTerryRating,
            Ci95HalfWidth = leaderboardEntry?.Ci95HalfWidth,
            ArenaRecord = recordStr,
            LlmBenchPassRatePct = benchReport?.PassRatePct,
            AvgTtftMs = benchReport?.AvgTtftMs,
            AvgTokensPerSec = benchReport?.AvgTokensPerSec,
            ArtifactReadinessScore = artifactReport?.ReadinessScore,
            ArtifactFormat = artifactReport?.Format,
            ArtifactSha256 = artifactReport?.Sha256,
            GeneratedAtUtc = DateTime.UtcNow
        };

        card.MarkdownContent = BuildMarkdown(card, leaderboardEntry, benchReport, artifactReport);

        string mdPath = Path.Combine(paths.CardsDir, $"{safeSlug}-{cardId}.md");
        string jsonPath = Path.Combine(paths.CardsDir, $"{safeSlug}-{cardId}.json");
        card.MarkdownPath = mdPath;
        card.JsonPath = jsonPath;

        File.WriteAllText(mdPath, card.MarkdownContent, Encoding.UTF8);
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(card, ArenaJson.Options), Encoding.UTF8);

        return card;
    }

    private static string BuildMarkdown(
        HavenCertificationCard card,
        EloLeaderboardEntry? lb,
        LlmBenchReport? bench,
        ArtifactCertReport? cert)
    {
        var sb = new StringBuilder();
        string badgeIcon = card.CertBadge switch
        {
            "HAVEN_CERTIFIED" => "🏆 **HAVEN CERTIFIED ✓**",
            "FAILED" => "⚠️ **CERTIFICATION FAILED**",
            _ => "🧪 **PROVISIONAL BENCHMARK CARD**"
        };

        sb.AppendLine($"# {card.ModelName} ({card.Version}) — Arena Forge Model Card");
        sb.AppendLine();
        sb.AppendLine($"> {badgeIcon}  ");
        sb.AppendLine($"> **Modality**: `{card.Modality}` · **Card ID**: `{card.CardId}` · **Generated**: `{card.GeneratedAtUtc:yyyy-MM-dd HH:mm:ss} UTC`");
        sb.AppendLine();

        sb.AppendLine("## Summary Scorecard");
        sb.AppendLine();
        sb.AppendLine("| Dimension | Metric | Status |");
        sb.AppendLine("| :--- | :--- | :--- |");
        if (lb != null && lb.Matches > 0)
        {
            sb.AppendLine($"| **Blind A/B Arena (Bradley-Terry)** | `{lb.BradleyTerryRating:F1} ± {lb.Ci95HalfWidth:F1}` (95% CI) | Rank **#{lb.Rank}** ({card.ArenaRecord}, {lb.WinRatePct:F1}% WR) |");
            sb.AppendLine($"| **Sequential Elo** | `{lb.EloRating:F1}` | {lb.Matches} blind matches |");
        }
        else
        {
            sb.AppendLine("| **Blind A/B Arena** | `Unrated` | No blind votes logged yet |");
        }

        if (bench != null)
        {
            sb.AppendLine($"| **Deterministic LLM Bench** | `{bench.PassRatePct:F1}%` ({bench.PassedCases}/{bench.TotalCases} passed) | TTFT `{bench.AvgTtftMs:F1} ms` · `{bench.AvgTokensPerSec:F1} tok/s` ({bench.Mode}) |");
        }

        if (cert != null)
        {
            sb.AppendLine($"| **Artifact Integrity (`{cert.Format}`)** | `{cert.ReadinessScore:F1} / 100` (Grade **{cert.Grade}**) | {(cert.HavenCertified ? "PASS ✓" : "FLAGGED")} |");
            sb.AppendLine($"| **SHA-256 Digest** | `{cert.Sha256}` | `{cert.FileSizeBytes:N0}` bytes |");
        }

        if (bench != null && bench.Results.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Deterministic Benchmark Breakdown");
            sb.AppendLine();
            sb.AppendLine("| Case | Category | Result | Score | Latency | Notes |");
            sb.AppendLine("| :--- | :--- | :--- | ---: | ---: | :--- |");
            foreach (var r in bench.Results)
            {
                sb.AppendLine($"| {r.Title} | `{r.Category}` | {(r.Passed ? "PASS" : "FAIL")} | {r.Score:F2} | {r.LatencyMs:F1} ms | {r.Reason} |");
            }
        }

        if (cert != null && cert.Checks.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Artifact Verification Checks");
            sb.AppendLine();
            sb.AppendLine("| Check | Result | Detail |");
            sb.AppendLine("| :--- | :--- | :--- |");
            foreach (var c in cert.Checks)
            {
                sb.AppendLine($"| {c.Name} | {(c.Passed ? "PASS" : "FAIL")} | {c.Detail} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine("*Certified locally with **Arena Forge v0.1.0** — Zero-NuGet `.NET 10` Evaluation & Certification Studio for the Ash Forge Sovereign Foundry.*");
        return sb.ToString();
    }
}
