using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArenaForge.Core;

public static class ArenaJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
}

public enum ArenaModality
{
    Text,
    Audio,
    Image,
    Video
}

public enum BlindVoteOutcome
{
    LeftWins,
    RightWins,
    Tie,
    BothBad
}

public sealed class ArenaModelEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Provider { get; set; } = "local-artifact";
    public ArenaModality Modality { get; set; } = ArenaModality.Text;
    public string? EndpointUrl { get; set; }
    public string? ModelTag { get; set; }
    public string? ArtifactPath { get; set; }
    public string StudioOrigin { get; set; } = "arena-forge";
    public string? ParametersHint { get; set; }
    public string? Notes { get; set; }
    public DateTime RegisteredAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class BlindMatchSide
{
    public string Slot { get; set; } = "A";
    public string? OutputText { get; set; }
    public string? MediaUrl { get; set; }
    public string? MediaMime { get; set; }
    public double LatencyMs { get; set; }
    public double TokensPerSec { get; set; }
    public Dictionary<string, string> Metrics { get; set; } = new();
    public string? RevealedModelId { get; set; }
    public string? RevealedModelName { get; set; }
}

public sealed class BlindMatchRecord
{
    public string MatchId { get; set; } = string.Empty;
    public ArenaModality Modality { get; set; } = ArenaModality.Text;
    public string Prompt { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? VotedAtUtc { get; set; }
    public string Status { get; set; } = "open"; // "open" | "voted"
    public BlindVoteOutcome? Vote { get; set; }

    // Internal true assignment (redacted on open public views!)
    public string SlotAModelId { get; set; } = string.Empty;
    public string SlotAModelName { get; set; } = string.Empty;
    public string SlotBModelId { get; set; } = string.Empty;
    public string SlotBModelName { get; set; } = string.Empty;
    public string? SlotAMediaPath { get; set; }
    public string? SlotBMediaPath { get; set; }

    public BlindMatchSide SlotA { get; set; } = new() { Slot = "A" };
    public BlindMatchSide SlotB { get; set; } = new() { Slot = "B" };

    public double EloDeltaA { get; set; }
    public double EloDeltaB { get; set; }

    public BlindMatchPublicView ToPublicView()
    {
        bool revealed = string.Equals(Status, "voted", StringComparison.OrdinalIgnoreCase);
        var sideA = new BlindMatchSide
        {
            Slot = "A",
            OutputText = SlotA.OutputText,
            MediaUrl = SlotA.MediaUrl,
            MediaMime = SlotA.MediaMime,
            LatencyMs = SlotA.LatencyMs,
            TokensPerSec = SlotA.TokensPerSec,
            Metrics = new Dictionary<string, string>(SlotA.Metrics),
            RevealedModelId = revealed ? SlotAModelId : null,
            RevealedModelName = revealed ? SlotAModelName : null
        };
        var sideB = new BlindMatchSide
        {
            Slot = "B",
            OutputText = SlotB.OutputText,
            MediaUrl = SlotB.MediaUrl,
            MediaMime = SlotB.MediaMime,
            LatencyMs = SlotB.LatencyMs,
            TokensPerSec = SlotB.TokensPerSec,
            Metrics = new Dictionary<string, string>(SlotB.Metrics),
            RevealedModelId = revealed ? SlotBModelId : null,
            RevealedModelName = revealed ? SlotBModelName : null
        };

        return new BlindMatchPublicView
        {
            MatchId = MatchId,
            Modality = Modality,
            Prompt = Prompt,
            CreatedAtUtc = CreatedAtUtc,
            VotedAtUtc = VotedAtUtc,
            Status = Status,
            Revealed = revealed,
            Vote = revealed ? Vote : null,
            SlotA = sideA,
            SlotB = sideB,
            EloDeltaA = revealed ? Math.Round(EloDeltaA, 2) : 0,
            EloDeltaB = revealed ? Math.Round(EloDeltaB, 2) : 0
        };
    }
}

public sealed class BlindMatchPublicView
{
    public string MatchId { get; set; } = string.Empty;
    public ArenaModality Modality { get; set; } = ArenaModality.Text;
    public string Prompt { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? VotedAtUtc { get; set; }
    public string Status { get; set; } = "open";
    public bool Revealed { get; set; }
    public BlindVoteOutcome? Vote { get; set; }
    public BlindMatchSide SlotA { get; set; } = new() { Slot = "A" };
    public BlindMatchSide SlotB { get; set; } = new() { Slot = "B" };
    public double EloDeltaA { get; set; }
    public double EloDeltaB { get; set; }
}

public sealed class EloLeaderboardEntry
{
    public int Rank { get; set; }
    public string ModelId { get; set; } = string.Empty;
    public string ModelName { get; set; } = string.Empty;
    public ArenaModality Modality { get; set; } = ArenaModality.Text;
    public string StudioOrigin { get; set; } = "arena-forge";
    public double EloRating { get; set; } = 1500.0;
    public double BradleyTerryRating { get; set; } = 1500.0;
    public double Ci95HalfWidth { get; set; } = 120.0;
    public int Matches { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public int Ties { get; set; }
    public int BothBad { get; set; }
    public double WinRatePct { get; set; }
    public double AvgLatencyMs { get; set; }
    public double AvgTokensPerSec { get; set; }
}

public sealed class LlmBenchCaseResult
{
    public string CaseId { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public string Response { get; set; } = string.Empty;
    public bool Passed { get; set; }
    public double Score { get; set; }
    public string Reason { get; set; } = string.Empty;
    public double TtftMs { get; set; }
    public double LatencyMs { get; set; }
    public double TokensPerSec { get; set; }
}

public sealed class LlmBenchReport
{
    public string RunId { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public string ModelName { get; set; } = string.Empty;
    public string EndpointUrl { get; set; } = string.Empty;
    public string Mode { get; set; } = "live"; // "live" | "offline-sim"
    public DateTime RunAtUtc { get; set; } = DateTime.UtcNow;
    public int TotalCases { get; set; }
    public int PassedCases { get; set; }
    public double PassRatePct { get; set; }
    public double AvgTtftMs { get; set; }
    public double AvgLatencyMs { get; set; }
    public double AvgTokensPerSec { get; set; }
    public Dictionary<string, double> CategoryScores { get; set; } = new();
    public List<LlmBenchCaseResult> Results { get; set; } = new();
}

public sealed class CertCheckItem
{
    public string Name { get; set; } = string.Empty;
    public bool Passed { get; set; }
    public string Detail { get; set; } = string.Empty;
}

public sealed class ArtifactCertReport
{
    public string CertId { get; set; } = string.Empty;
    public string ArtifactPath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Format { get; set; } = "unknown";
    public ArenaModality Modality { get; set; } = ArenaModality.Text;
    public long FileSizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public bool Passed { get; set; }
    public double ReadinessScore { get; set; }
    public string Grade { get; set; } = "F";
    public bool HavenCertified { get; set; }
    public string Summary { get; set; } = string.Empty;
    public Dictionary<string, string> Metrics { get; set; } = new();
    public List<CertCheckItem> Checks { get; set; } = new();
    public DateTime CertifiedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class DiscoveredArtifact
{
    public string Path { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public ArenaModality Modality { get; set; } = ArenaModality.Text;
    public string StudioOrigin { get; set; } = "haven-suite";
    public long SizeBytes { get; set; }
    public DateTime ModifiedAtUtc { get; set; }
}

public sealed class HavenCertificationCard
{
    public string CardId { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public string ModelName { get; set; } = string.Empty;
    public ArenaModality Modality { get; set; } = ArenaModality.Text;
    public string Version { get; set; } = "v1.0.0";
    public bool HavenCertified { get; set; }
    public string CertBadge { get; set; } = "PROVISIONAL"; // HAVEN_CERTIFIED | PROVISIONAL | FAILED
    public double? EloRating { get; set; }
    public double? BradleyTerryRating { get; set; }
    public double? Ci95HalfWidth { get; set; }
    public string ArenaRecord { get; set; } = "0W-0L-0T";
    public double? LlmBenchPassRatePct { get; set; }
    public double? AvgTtftMs { get; set; }
    public double? AvgTokensPerSec { get; set; }
    public double? ArtifactReadinessScore { get; set; }
    public string? ArtifactFormat { get; set; }
    public string? ArtifactSha256 { get; set; }
    public string MarkdownContent { get; set; } = string.Empty;
    public string MarkdownPath { get; set; } = string.Empty;
    public string JsonPath { get; set; } = string.Empty;
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ArenaWorkspacePaths
{
    public string Root { get; }
    public string ModelsFile => Path.Combine(Root, "models.json");
    public string MatchesLogFile => Path.Combine(Root, "matches.jsonl");
    public string LeaderboardFile => Path.Combine(Root, "leaderboard.json");
    public string BenchDir => Path.Combine(Root, "benchmarks");
    public string CertsDir => Path.Combine(Root, "certifications");
    public string CardsDir => Path.Combine(Root, "cards");
    public string SamplesDir => Path.Combine(Root, "samples");

    public ArenaWorkspacePaths(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(BenchDir);
        Directory.CreateDirectory(CertsDir);
        Directory.CreateDirectory(CardsDir);
        Directory.CreateDirectory(SamplesDir);
    }

    public static string DefaultWorkspaceRoot()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "HavenSuite", "workspaces", "arena-forge");
    }
}

public sealed class ArenaWorkspaceSummary
{
    public string Version { get; set; } = "0.1.0";
    public string WorkspacePath { get; set; } = string.Empty;
    public int RegisteredModels { get; set; }
    public int TotalMatches { get; set; }
    public int OpenMatches { get; set; }
    public int VotedMatches { get; set; }
    public int BenchmarkRuns { get; set; }
    public int CertifiedArtifacts { get; set; }
    public int ExportedCards { get; set; }
    public string? TopModelName { get; set; }
    public double? TopModelElo { get; set; }
    public string? DetectedLocalLlmEndpoint { get; set; }
    public string? DetectedLocalLlmModel { get; set; }
}
