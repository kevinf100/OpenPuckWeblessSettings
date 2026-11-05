using OpenPuckWeblessSettings.Services;

namespace OpenPuckWeblessSettings.Tests;

public sealed class ExecutableRuleTests
{
    [Theory]
    [InlineData(ExecutableMatchType.ExactPath, @"d:/GAMES/other/../Game.exe", "game.exe", @"D:\Games\game.exe", true)]
    [InlineData(ExecutableMatchType.ExactPath, @"D:\Games\game.exe", "game.exe", null, false)]
    [InlineData(ExecutableMatchType.ExactPath, @"D:\Games\game.exe", "game.exe", @"C:\Games\game.exe", false)]
    [InlineData(ExecutableMatchType.ExactPath, @"D:\Games\game.exe", "game.exe", @"\\?\D:\Games\game.exe", true)]
    [InlineData(ExecutableMatchType.ExactFilename, "GAME", "game.exe", null, true)]
    [InlineData(ExecutableMatchType.ExactFilename, "GAME.EXE", "game.exe", null, true)]
    [InlineData(ExecutableMatchType.ExactFilename, "game", "game-launcher.exe", null, false)]
    [InlineData(ExecutableMatchType.NameContains, "FORZA", "ForzaHorizon5.exe", null, true)]
    [InlineData(ExecutableMatchType.NameContains, "forza", "game.exe", @"D:\Forza\game.exe", false)]
    [InlineData(ExecutableMatchType.FilenameWildcard, "game*-win??.exe", "Game-client-Win64.exe", null, true)]
    [InlineData(ExecutableMatchType.FilenameWildcard, "game*-win??.exe", "Game-client-Win64.exe.old", null, false)]
    [InlineData(ExecutableMatchType.FilenameWildcard, "game.exe", "other-game.exe", null, false)]
    [InlineData(ExecutableMatchType.FilenameWildcard, "game?.exe", "game12.exe", null, false)]
    [InlineData(ExecutableMatchType.FilenameWildcard, "game[1].exe", "game[1].exe", null, true)]
    [InlineData(ExecutableMatchType.FilenameWildcard, "*", "game.exe", null, true)]
    public void MatchesOnlyTheRequestedExecutable(ExecutableMatchType type, string value, string filename, string? path, bool expected)
    {
        var rule = ProfileTestData.Rule(ProfileTestData.Game(), value, type);
        ExecutableRuleEvaluator.Validate(rule);
        Assert.Equal(expected, ExecutableRuleEvaluator.Matches(rule, new(123, filename, path)));
    }

    [Theory]
    [InlineData(@"\\server\share\games\.\game.exe", @"\\server\share\games\game.exe")]
    [InlineData(@"\\?\UNC\server\share\game.exe", @"\\server\share\game.exe")]
    [InlineData(@"C:\Games\a\..\game.exe", @"C:\Games\game.exe")]
    public void NormalizesWindowsPathsWithoutFilesystemAccess(string value, string expected) => Assert.Equal(expected, ExecutableRuleEvaluator.NormalizePath(value));

    [Theory]
    [InlineData(ExecutableMatchType.ExactPath, @"games\game.exe")]
    [InlineData(ExecutableMatchType.ExactPath, @"C:game.exe")]
    [InlineData(ExecutableMatchType.ExactPath, @"C:\games\*.exe")]
    [InlineData(ExecutableMatchType.ExactFilename, @"C:\game.exe")]
    [InlineData(ExecutableMatchType.NameContains, "game*")]
    [InlineData(ExecutableMatchType.FilenameWildcard, @"folder\*.exe")]
    [InlineData(ExecutableMatchType.NameContains, " ")]
    public void RejectsInvalidRuleValues(ExecutableMatchType type, string value) =>
        Assert.Throws<InvalidDataException>(() => ExecutableRuleEvaluator.Validate(ProfileTestData.Rule(ProfileTestData.Game(), value, type)));

    [Fact]
    public void FocusWinsThenListOrderWithoutSpecificityPriority()
    {
        var game = ProfileTestData.Game();
        var running = ProfileTestData.Rule(game);
        var broadFocus = ProfileTestData.Rule(game, "game", ExecutableMatchType.NameContains, ProcessRuleTrigger.Focused);
        var exactFocus = ProfileTestData.Rule(game, @"D:\Games\game.exe", ExecutableMatchType.ExactPath, ProcessRuleTrigger.Focused);
        var result = ExecutableRuleEvaluator.Evaluate([running, broadFocus, exactFocus], ProfileTestData.Snapshot());
        Assert.Same(broadFocus, result.Winner);
        Assert.Equal(3, result.Matches.Count);
    }

    [Fact]
    public void BackgroundRulesMatchUntilProcessExitsAndDisabledRulesDoNotWin()
    {
        var game = ProfileTestData.Game();
        var disabled = ProfileTestData.Rule(game) with { Enabled = false };
        var focused = ProfileTestData.Rule(game, trigger: ProcessRuleTrigger.Focused);
        var running = ProfileTestData.Rule(game);
        var snapshot = ProfileTestData.Snapshot() with { ForegroundProcessId = 999 };
        Assert.Same(running, ExecutableRuleEvaluator.Evaluate([disabled, focused, running], snapshot).Winner);
        Assert.Null(ExecutableRuleEvaluator.Evaluate([running], new([], 999)).Winner);
    }

    [Fact]
    public void WinnerMustRemainTheSameForTwoConsecutiveObservations()
    {
        var stable = new StableRuleSelection();
        var first = Guid.NewGuid(); var second = Guid.NewGuid(); var profile = Guid.NewGuid();
        Assert.False(stable.Observe(first, profile));
        Assert.True(stable.Observe(first, profile));
        Assert.False(stable.Observe(second, profile));
        Assert.False(stable.Observe(first, profile));
        stable.Reset();
        Assert.False(stable.Observe(first, profile));
        Assert.True(stable.Observe(first, profile));
        Assert.False(stable.Observe(null, profile));
        Assert.True(stable.Observe(null, profile));
    }

    [Fact]
    public async Task WindowsSnapshotFindsCurrentProcessAndItsRealExecutablePath()
    {
        var provider = new WindowsProcessSnapshotProvider();
        if (!OperatingSystem.IsWindows()) { Assert.False(provider.IsSupported); return; }
        var snapshot = await provider.CaptureAsync(default);
        var process = Assert.Single(snapshot.Processes, process => process.Id == Environment.ProcessId);
        Assert.Equal(Path.GetFileName(Environment.ProcessPath), process.Filename);
        Assert.Equal(ExecutableRuleEvaluator.NormalizePath(Environment.ProcessPath!), ExecutableRuleEvaluator.NormalizePath(process.ExecutablePath!));
    }
}
