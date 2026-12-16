namespace ArenaForge.Core;

/// <summary>
/// Dual rating engine combining sequential dynamic-K Elo with iterative
/// Bradley-Terry Maximum Likelihood (MM algorithm with anchor regularization)
/// and Fisher-Information 95% confidence intervals (+/- CI in Elo points).
/// </summary>
public static class EloRatingEngine
{
    public const double InitialRating = 1500.0;
    private const double ScaleFactor = 400.0;
    private static readonly double EloPerNat = ScaleFactor / Math.Log(10.0); // ~173.71779

    public static (double DeltaA, double DeltaB) ComputeSingleMatchEloDelta(
        double ratingA,
        double ratingB,
        int matchesA,
        int matchesB,
        BlindVoteOutcome vote)
    {
        double kA = DynamicK(matchesA);
        double kB = DynamicK(matchesB);

        if (vote == BlindVoteOutcome.BothBad)
        {
            // Both models lose a half-weight round against a 1500 baseline so neither gains Elo.
            double expA = ExpectedScore(ratingA, InitialRating);
            double expB = ExpectedScore(ratingB, InitialRating);
            return (-0.5 * kA * expA, -0.5 * kB * expB);
        }

        double expectedA = ExpectedScore(ratingA, ratingB);
        double expectedB = 1.0 - expectedA;

        double scoreA = vote switch
        {
            BlindVoteOutcome.LeftWins => 1.0,
            BlindVoteOutcome.RightWins => 0.0,
            BlindVoteOutcome.Tie => 0.5,
            _ => 0.5
        };
        double scoreB = 1.0 - scoreA;

        return (kA * (scoreA - expectedA), kB * (scoreB - expectedB));
    }

    public static List<EloLeaderboardEntry> ComputeLeaderboard(
        IEnumerable<ArenaModelEntry> registeredModels,
        IEnumerable<BlindMatchRecord> allMatches,
        ArenaModality? modalityFilter = null)
    {
        var modelMap = new Dictionary<string, ArenaModelEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in registeredModels)
        {
            if (modalityFilter.HasValue && m.Modality != modalityFilter.Value)
                continue;
            modelMap[m.Id] = m;
        }

        var votedMatches = allMatches
            .Where(m => string.Equals(m.Status, "voted", StringComparison.OrdinalIgnoreCase) && m.Vote.HasValue)
            .Where(m => !modalityFilter.HasValue || m.Modality == modalityFilter.Value)
            .OrderBy(m => m.VotedAtUtc ?? m.CreatedAtUtc)
            .ToList();

        // Ensure any model appearing in historical matches is also represented
        foreach (var match in votedMatches)
        {
            if (!modelMap.ContainsKey(match.SlotAModelId))
            {
                modelMap[match.SlotAModelId] = new ArenaModelEntry
                {
                    Id = match.SlotAModelId,
                    Name = string.IsNullOrWhiteSpace(match.SlotAModelName) ? match.SlotAModelId : match.SlotAModelName,
                    Modality = match.Modality
                };
            }
            if (!modelMap.ContainsKey(match.SlotBModelId))
            {
                modelMap[match.SlotBModelId] = new ArenaModelEntry
                {
                    Id = match.SlotBModelId,
                    Name = string.IsNullOrWhiteSpace(match.SlotBModelName) ? match.SlotBModelId : match.SlotBModelName,
                    Modality = match.Modality
                };
            }
        }

        var ids = modelMap.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        int n = ids.Count;
        if (n == 0)
            return new List<EloLeaderboardEntry>();

        var idxById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < n; i++) idxById[ids[i]] = i;

        double[] elo = new double[n];
        int[] played = new int[n];
        int[] wins = new int[n];
        int[] losses = new int[n];
        int[] ties = new int[n];
        int[] bothBad = new int[n];
        double[] latencySum = new double[n];
        int[] latencyCount = new int[n];
        double[] tpsSum = new double[n];
        int[] tpsCount = new int[n];

        for (int i = 0; i < n; i++) elo[i] = InitialRating;

        // Pairwise counts for Bradley-Terry (include virtual anchor index n at strength = 1.0)
        int dim = n + 1;
        double[,] w = new double[dim, dim]; // wins of i over j (ties = 0.5 each)
        double[,] games = new double[dim, dim];

        // Weak Dirichlet prior: 0.25 virtual tie against the anchor (1500) keeps MLE finite and smooth
        const double anchorPrior = 0.25;
        for (int i = 0; i < n; i++)
        {
            w[i, n] += anchorPrior * 0.5;
            w[n, i] += anchorPrior * 0.5;
            games[i, n] += anchorPrior;
            games[n, i] += anchorPrior;
        }

        foreach (var match in votedMatches)
        {
            if (!idxById.TryGetValue(match.SlotAModelId, out int a) ||
                !idxById.TryGetValue(match.SlotBModelId, out int b))
                continue;

            var vote = match.Vote!.Value;
            var (dA, dB) = ComputeSingleMatchEloDelta(elo[a], elo[b], played[a], played[b], vote);
            elo[a] += dA;
            elo[b] += dB;

            played[a]++;
            played[b]++;

            if (match.SlotA.LatencyMs > 0) { latencySum[a] += match.SlotA.LatencyMs; latencyCount[a]++; }
            if (match.SlotB.LatencyMs > 0) { latencySum[b] += match.SlotB.LatencyMs; latencyCount[b]++; }
            if (match.SlotA.TokensPerSec > 0) { tpsSum[a] += match.SlotA.TokensPerSec; tpsCount[a]++; }
            if (match.SlotB.TokensPerSec > 0) { tpsSum[b] += match.SlotB.TokensPerSec; tpsCount[b]++; }

            switch (vote)
            {
                case BlindVoteOutcome.LeftWins:
                    wins[a]++;
                    losses[b]++;
                    if (a != b)
                    {
                        w[a, b] += 1.0;
                        games[a, b] += 1.0;
                        games[b, a] += 1.0;
                    }
                    break;
                case BlindVoteOutcome.RightWins:
                    wins[b]++;
                    losses[a]++;
                    if (a != b)
                    {
                        w[b, a] += 1.0;
                        games[a, b] += 1.0;
                        games[b, a] += 1.0;
                    }
                    break;
                case BlindVoteOutcome.Tie:
                    ties[a]++;
                    ties[b]++;
                    if (a != b)
                    {
                        w[a, b] += 0.5;
                        w[b, a] += 0.5;
                        games[a, b] += 1.0;
                        games[b, a] += 1.0;
                    }
                    break;
                case BlindVoteOutcome.BothBad:
                    bothBad[a]++;
                    bothBad[b]++;
                    // Both count as 0.5 loss against anchor baseline
                    w[n, a] += 0.5;
                    games[a, n] += 0.5;
                    games[n, a] += 0.5;
                    w[n, b] += 0.5;
                    games[b, n] += 0.5;
                    games[n, b] += 0.5;
                    break;
            }
        }

        // Iterative Bradley-Terry MM Solver (Hunter 2004):
        // p_i^{(t+1)} = (sum_j w_ij) / (sum_j games_ij / (p_i^{(t)} + p_j^{(t)}))
        double[] p = new double[dim];
        for (int i = 0; i < dim; i++) p[i] = 1.0;

        for (int iter = 0; iter < 160; iter++)
        {
            double maxDiff = 0.0;
            for (int i = 0; i < n; i++)
            {
                double winSum = 0.0;
                double denom = 0.0;
                for (int j = 0; j < dim; j++)
                {
                    if (i == j || games[i, j] <= 0) continue;
                    winSum += w[i, j];
                    denom += games[i, j] / (p[i] + p[j]);
                }
                if (denom > 0 && winSum > 0)
                {
                    double next = winSum / denom;
                    maxDiff = Math.Max(maxDiff, Math.Abs(next - p[i]) / Math.Max(1e-9, p[i]));
                    p[i] = next;
                }
            }
            p[n] = 1.0; // Pin anchor strength = 1.0
            if (maxDiff < 1e-8)
                break;
        }

        // Convert strengths to log-odds centered around anchor (or fleet mean for played models)
        double[] theta = new double[n];
        double meanTheta = 0.0;
        int activeCount = 0;
        for (int i = 0; i < n; i++)
        {
            theta[i] = Math.Log(Math.Max(1e-9, p[i]));
            if (played[i] > 0) { meanTheta += theta[i]; activeCount++; }
        }
        if (activeCount > 0) meanTheta /= activeCount;

        // Fisher Information diagonal for 95% confidence interval:
        // I_ii = sum_{j != i} games_ij * prob(i>j) * (1 - prob(i>j))
        double[] ci95 = new double[n];
        for (int i = 0; i < n; i++)
        {
            double fisher = 0.0;
            for (int j = 0; j < dim; j++)
            {
                if (i == j || games[i, j] <= 0) continue;
                double pij = p[i] / (p[i] + p[j]);
                fisher += games[i, j] * pij * (1.0 - pij);
            }
            double seTheta = fisher > 1e-9 ? 1.0 / Math.Sqrt(fisher) : 2.0;
            double halfWidth = 1.96 * EloPerNat * seTheta;
            // Cap unplayed uncertainty cleanly
            ci95[i] = Math.Round(Math.Clamp(halfWidth, 5.0, 260.0), 1);
        }

        var entries = new List<EloLeaderboardEntry>(n);
        for (int i = 0; i < n; i++)
        {
            var m = modelMap[ids[i]];
            double btElo = played[i] > 0
                ? InitialRating + EloPerNat * (theta[i] - meanTheta)
                : InitialRating;

            double decisiveScore = wins[i] + 0.5 * ties[i];
            double winRate = played[i] > 0 ? 100.0 * decisiveScore / played[i] : 0.0;

            entries.Add(new EloLeaderboardEntry
            {
                ModelId = m.Id,
                ModelName = m.Name,
                Modality = m.Modality,
                StudioOrigin = m.StudioOrigin,
                EloRating = Math.Round(elo[i], 1),
                BradleyTerryRating = Math.Round(btElo, 1),
                Ci95HalfWidth = ci95[i],
                Matches = played[i],
                Wins = wins[i],
                Losses = losses[i],
                Ties = ties[i],
                BothBad = bothBad[i],
                WinRatePct = Math.Round(winRate, 1),
                AvgLatencyMs = latencyCount[i] > 0 ? Math.Round(latencySum[i] / latencyCount[i], 1) : 0,
                AvgTokensPerSec = tpsCount[i] > 0 ? Math.Round(tpsSum[i] / tpsCount[i], 1) : 0
            });
        }

        // Rank by Bradley-Terry rating when matches exist, breaking ties by sequential Elo and matches played
        entries.Sort((x, y) =>
        {
            int playedCmp = (y.Matches > 0 ? 1 : 0).CompareTo(x.Matches > 0 ? 1 : 0);
            if (playedCmp != 0) return playedCmp;
            int btCmp = y.BradleyTerryRating.CompareTo(x.BradleyTerryRating);
            if (btCmp != 0) return btCmp;
            int eloCmp = y.EloRating.CompareTo(x.EloRating);
            if (eloCmp != 0) return eloCmp;
            return string.Compare(x.ModelName, y.ModelName, StringComparison.OrdinalIgnoreCase);
        });

        for (int i = 0; i < entries.Count; i++)
            entries[i].Rank = i + 1;

        return entries;
    }

    private static double ExpectedScore(double ratingA, double ratingB)
    {
        return 1.0 / (1.0 + Math.Pow(10.0, (ratingB - ratingA) / ScaleFactor));
    }

    private static double DynamicK(int matchesPlayed)
    {
        if (matchesPlayed < 15) return 32.0;
        if (matchesPlayed < 30) return 24.0;
        return 16.0;
    }
}
