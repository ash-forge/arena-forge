using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using ArenaForge.Core;

namespace ArenaForge.App;

public partial class MainWindow : Window
{
    private readonly BlindArenaEngine _engine;
    private ArenaForgeApiServer? _server;
    private BlindMatchPublicView? _currentMatch;

    public MainWindow()
    {
        InitializeComponent();
        _engine = new BlindArenaEngine(ArenaWorkspacePaths.DefaultWorkspaceRoot());
        SetNavActive("Arena");
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        AttachTaskbarSafeMaximizeHook();

        try
        {
            if (_engine.GetModels().Count == 0)
                await _engine.SeedStarterRosterAsync(probeLiveLlm: true);

            _server = new ArenaForgeApiServer(_engine, "127.0.0.1", ArenaForgeApiServer.DefaultPort);
            _server.Start();
            TxtServerUrl.Text = _server.BaseUrl;
        }
        catch (Exception ex)
        {
            TxtServerUrl.Text = $"Server notice: {ex.Message}";
        }

        await RefreshStatsAsync();
        RefreshLeaderboardView();
    }

    protected override void OnClosed(EventArgs e)
    {
        _server?.Dispose();
        base.OnClosed(e);
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            SetNavActive(tag);
            if (tag == "Leaderboard") RefreshLeaderboardView();
        }
    }

    private void SetNavActive(string tab)
    {
        PanelArena.Visibility = tab == "Arena" ? Visibility.Visible : Visibility.Collapsed;
        PanelLeaderboard.Visibility = tab == "Leaderboard" ? Visibility.Visible : Visibility.Collapsed;
        PanelBench.Visibility = tab == "Bench" ? Visibility.Visible : Visibility.Collapsed;
        PanelCertify.Visibility = tab == "Certify" ? Visibility.Visible : Visibility.Collapsed;
        PanelCard.Visibility = tab == "Card" ? Visibility.Visible : Visibility.Collapsed;

        var activeBg = new SolidColorBrush(Color.FromArgb(46, 234, 179, 8));
        var activeBorder = new SolidColorBrush(Color.FromArgb(130, 234, 179, 8));
        var activeFg = new SolidColorBrush(Color.FromRgb(253, 224, 71));
        var normalFg = new SolidColorBrush(Color.FromRgb(148, 163, 184));

        foreach (var (btn, key) in new[]
        {
            (NavArena, "Arena"),
            (NavLeaderboard, "Leaderboard"),
            (NavBench, "Bench"),
            (NavCertify, "Certify"),
            (NavCard, "Card")
        })
        {
            bool active = key == tab;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.BorderBrush = active ? activeBorder : Brushes.Transparent;
            btn.Foreground = active ? activeFg : normalFg;
        }
    }

    private async Task RefreshStatsAsync()
    {
        var summary = await _engine.GetSummaryAsync(probeLlm: false);
        TxtStatsModels.Text = $"Models: {summary.RegisteredModels}";
        TxtStatsVotes.Text = $"Blind Votes: {summary.VotedMatches}";
        TxtStatsCerts.Text = $"Certified: {summary.CertifiedArtifacts}";
    }

    private async void BtnSeed_Click(object sender, RoutedEventArgs e)
    {
        int added = await _engine.SeedStarterRosterAsync(probeLiveLlm: true);
        await RefreshStatsAsync();
        RefreshLeaderboardView();
        TxtArenaStatus.Text = $"Roster synced (+{added} new entries).";
    }

    private async void BtnStartMatch_Click(object sender, RoutedEventArgs e)
    {
        TxtArenaStatus.Text = "Starting blind A/B match...";
        VoteButtonBar.IsEnabled = false;
        TxtRevealSummary.Text = "";
        try
        {
            _currentMatch = await _engine.StartBlindMatchAsync(ArenaModality.Text, TxtArenaPrompt.Text);
            TxtSlotAHeader.Text = $"🔒 Model A (Anonymous)  ·  {_currentMatch.SlotA.LatencyMs} ms";
            TxtSlotBHeader.Text = $"🔒 Model B (Anonymous)  ·  {_currentMatch.SlotB.LatencyMs} ms";
            TxtSlotAOutput.Text = _currentMatch.SlotA.OutputText ?? "";
            TxtSlotBOutput.Text = _currentMatch.SlotB.OutputText ?? "";
            VoteButtonBar.IsEnabled = true;
            TxtArenaStatus.Text = $"Match {_currentMatch.MatchId} ready — cast your vote to reveal identities!";
        }
        catch (Exception ex)
        {
            TxtArenaStatus.Text = ex.Message;
        }
    }

    private async void BtnVoteA_Click(object sender, RoutedEventArgs e) => await SubmitVoteAsync(BlindVoteOutcome.LeftWins);
    private async void BtnVoteB_Click(object sender, RoutedEventArgs e) => await SubmitVoteAsync(BlindVoteOutcome.RightWins);
    private async void BtnVoteTie_Click(object sender, RoutedEventArgs e) => await SubmitVoteAsync(BlindVoteOutcome.Tie);
    private async void BtnVoteBothBad_Click(object sender, RoutedEventArgs e) => await SubmitVoteAsync(BlindVoteOutcome.BothBad);

    private async Task SubmitVoteAsync(BlindVoteOutcome vote)
    {
        if (_currentMatch == null) return;
        try
        {
            var revealed = _engine.CastVote(_currentMatch.MatchId, vote);
            _currentMatch = revealed;
            VoteButtonBar.IsEnabled = false;
            TxtSlotAHeader.Text = $"🔓 Slot A: {revealed.SlotA.RevealedModelName}  ({(revealed.EloDeltaA >= 0 ? "+" : "")}{revealed.EloDeltaA} Elo)";
            TxtSlotBHeader.Text = $"🔓 Slot B: {revealed.SlotB.RevealedModelName}  ({(revealed.EloDeltaB >= 0 ? "+" : "")}{revealed.EloDeltaB} Elo)";
            TxtRevealSummary.Text = $"Vote [{vote}] recorded! Elo & Bradley-Terry leaderboard updated.";
            TxtArenaStatus.Text = "Identities revealed.";
            await RefreshStatsAsync();
            RefreshLeaderboardView();
        }
        catch (Exception ex)
        {
            TxtArenaStatus.Text = ex.Message;
        }
    }

    private void BtnRefreshLeaderboard_Click(object sender, RoutedEventArgs e) => RefreshLeaderboardView();

    private void RefreshLeaderboardView()
    {
        var board = _engine.GetLeaderboard();
        var sb = new StringBuilder();
        sb.AppendLine($"{"#",-4} {"Model",-34} {"Modality",-8} {"Bradley-Terry ±95%CI",-22} {"Elo",-8} {"W-L-T",-11} {"WinRate",-8} {"Avg tok/s"}");
        sb.AppendLine(new string('─', 108));
        foreach (var e in board)
        {
            string bt = $"{e.BradleyTerryRating:F1} ± {e.Ci95HalfWidth:F1}";
            string rec = $"{e.Wins}-{e.Losses}-{e.Ties}";
            string name = e.ModelName.Length <= 33 ? e.ModelName : e.ModelName[..32] + "…";
            sb.AppendLine($"{e.Rank,-4} {name,-34} {e.Modality,-8} {bt,-22} {e.EloRating,-8:F1} {rec,-11} {e.WinRatePct,-7:F1}% {e.AvgTokensPerSec:F1}");
        }
        TxtLeaderboardTable.Text = sb.ToString();
    }

    private async void BtnRunBench_Click(object sender, RoutedEventArgs e)
    {
        string profile = (CmbBenchProfile.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "high";
        string endpoint = TxtBenchEndpoint.Text.Trim();
        TxtBenchLog.Text = "Running 8-case deterministic LLM benchmark suite...\r\n";

        try
        {
            var report = await DeterministicBenchmarkEngine.RunLlmBenchmarkAsync(
                "haven-bench-target",
                "Haven Bench Target",
                endpoint,
                null,
                allowOfflineFallback: true,
                offlineProfile: profile);
            _engine.RecordBenchReport(report);

            var sb = new StringBuilder();
            sb.AppendLine($"Run ID:     {report.RunId}");
            sb.AppendLine($"Mode:       {report.Mode} ({report.EndpointUrl})");
            sb.AppendLine($"Pass Rate:  {report.PassRatePct:F1}% ({report.PassedCases}/{report.TotalCases})");
            sb.AppendLine($"Avg TTFT:   {report.AvgTtftMs:F1} ms | Throughput: {report.AvgTokensPerSec:F1} tok/s");
            sb.AppendLine(new string('─', 88));
            foreach (var r in report.Results)
            {
                sb.AppendLine($"[{(r.Passed ? "PASS" : "FAIL")}] {r.Title,-38} ({r.Category,-18}) {r.LatencyMs,6:F1} ms — {r.Reason}");
            }
            TxtBenchLog.Text = sb.ToString();
            await RefreshStatsAsync();
        }
        catch (Exception ex)
        {
            TxtBenchLog.Text = $"Benchmark error: {ex.Message}";
        }
    }

    private void BtnDiscoverArtifacts_Click(object sender, RoutedEventArgs e)
    {
        var items = DeterministicBenchmarkEngine.DiscoverHavenArtifacts(_engine.Paths.Root, 60);
        var sb = new StringBuilder();
        sb.AppendLine($"Discovered {items.Count} forged artifacts across ~/HavenSuite:");
        sb.AppendLine(new string('─', 90));
        foreach (var a in items)
            sb.AppendLine($"[{a.Modality,-5}] {a.StudioOrigin,-15} {a.SizeBytes / 1024.0,9:F1} KB  {a.Path}");
        if (items.Count > 0 && string.IsNullOrWhiteSpace(TxtCertPath.Text))
            TxtCertPath.Text = items[0].Path;
        TxtCertLog.Text = sb.ToString();
    }

    private async void BtnCertifyFile_Click(object sender, RoutedEventArgs e) => await CertifyArtifactPathAsync(TxtCertPath.Text.Trim());

    private async Task CertifyArtifactPathAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            TxtCertLog.Text = "Enter or drag-and-drop a .gguf, .safetensors, .wav, .gif, or .png file to certify.";
            return;
        }

        try
        {
            var cert = DeterministicBenchmarkEngine.CertifyArtifact(path);
            _engine.RecordCertReport(cert);

            var sb = new StringBuilder();
            sb.AppendLine($"Artifact:   {cert.FileName} ({cert.Format.ToUpperInvariant()})");
            sb.AppendLine($"Badge:      {(cert.HavenCertified ? "🏆 HAVEN CERTIFIED ✓" : (cert.Passed ? "PASS" : "⚠️ FAILED"))}");
            sb.AppendLine($"Readiness:  {cert.ReadinessScore:F1} / 100 (Grade {cert.Grade})");
            sb.AppendLine($"SHA-256:    {cert.Sha256}");
            sb.AppendLine($"Summary:    {cert.Summary}");
            sb.AppendLine(new string('─', 88));
            foreach (var c in cert.Checks)
                sb.AppendLine($"[{(c.Passed ? "PASS" : "FAIL")}] {c.Name,-30} — {c.Detail}");
            TxtCertLog.Text = sb.ToString();
            await RefreshStatsAsync();
        }
        catch (Exception ex)
        {
            TxtCertLog.Text = $"Certification error: {ex.Message}";
        }
    }

    private async void BtnExportCard_Click(object sender, RoutedEventArgs e)
    {
        var lb = _engine.GetLeaderboard().FirstOrDefault();
        var bench = _engine.GetBenchReports(1).FirstOrDefault();
        var cert = _engine.GetCertReports(1).FirstOrDefault();
        var card = ModelCardCertifier.GenerateCard(
            _engine.Paths,
            null,
            lb,
            bench,
            cert,
            TxtCardModelName.Text.Trim(),
            string.IsNullOrWhiteSpace(TxtCardVersion.Text) ? "v1.0.0" : TxtCardVersion.Text.Trim());

        TxtCardOutput.Text = $"Saved Markdown: {card.MarkdownPath}\r\nSaved JSON:     {card.JsonPath}\r\n\r\n" + card.MarkdownContent;
        await RefreshStatsAsync();
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            TxtCertPath.Text = files[0];
            SetNavActive("Certify");
            await CertifyArtifactPathAsync(files[0]);
        }
    }

    private void BtnOpenWebUi_Click(object sender, RoutedEventArgs e)
    {
        string url = _server?.BaseUrl ?? $"http://127.0.0.1:{ArenaForgeApiServer.DefaultPort}";
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void BtnMax_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object sender, EventArgs e)
    {
        BtnMax.Content = WindowState == WindowState.Maximized ? "❐" : "▢";
        RootBorder.CornerRadius = WindowState == WindowState.Maximized ? new CornerRadius(0) : new CornerRadius(10);
    }

    // ──────────────────────── Taskbar-Safe Frameless Maximize Hook ────────────────────────
    private void AttachTaskbarSafeMaximizeHook()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg == WM_GETMINMAXINFO)
        {
            WmGetMinMaxInfo(hwnd, lParam);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private static void WmGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        IntPtr monitor = MonitorFromWindow(hwnd, 0x00000002);
        if (monitor != IntPtr.Zero)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref mi))
            {
                mmi.ptMaxPosition.x = Math.Abs(mi.rcWork.left - mi.rcMonitor.left);
                mmi.ptMaxPosition.y = Math.Abs(mi.rcWork.top - mi.rcMonitor.top);
                mmi.ptMaxSize.x = Math.Abs(mi.rcWork.right - mi.rcWork.left);
                mmi.ptMaxSize.y = Math.Abs(mi.rcWork.bottom - mi.rcWork.top);
            }
        }
        Marshal.StructureToPtr(mmi, lParam, true);
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x; public int y; }
    [StructLayout(LayoutKind.Sequential)] private struct MINMAXINFO { public POINT ptReserved; public POINT ptMaxSize; public POINT ptMaxPosition; public POINT ptMinTrackSize; public POINT ptMaxTrackSize; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
}
