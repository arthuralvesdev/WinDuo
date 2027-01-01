using WinDuo.Core.Abstractions;
using WinDuo.Core.Services;
using Xunit;

namespace WinDuo.Core.Tests;

public sealed class SessionDpiNormalizerTests
{
    private sealed class FakeSessionDpiBackend : ISessionDpiBackend
    {
        public Dictionary<int, string?> Accounts { get; } = [];
        public Dictionary<int, int?> DpiBySession { get; } = [];
        public List<(int SessionId, int Pixels)> AppliedWrites { get; } = [];
        public bool FailWrite { get; set; }
        public bool StickAfterWrite { get; set; } = true;
        public int? OverrideReadBack { get; set; }

        public string? QuerySessionAccountName(int windowsSessionId) =>
            Accounts.GetValueOrDefault(windowsSessionId);

        public int? QuerySessionDpiPercent(int windowsSessionId) =>
            DpiBySession.GetValueOrDefault(windowsSessionId);

        public bool TryApplySessionDpi(int windowsSessionId, int dpiPixels, out string? error)
        {
            AppliedWrites.Add((windowsSessionId, dpiPixels));
            if (FailWrite)
            {
                error = "simulated access denied";
                return false;
            }

            if (OverrideReadBack.HasValue)
            {
                DpiBySession[windowsSessionId] = OverrideReadBack.Value;
            }
            else if (StickAfterWrite)
            {
                DpiBySession[windowsSessionId] = (int)Math.Round(dpiPixels * 100.0 / 96.0);
            }

            error = null;
            return true;
        }
    }

    [Theory]
    [InlineData(100, 96)]
    [InlineData(125, 120)]
    [InlineData(150, 144)]
    [InlineData(175, 168)]
    [InlineData(200, 192)]
    public void DpiPercentToPixels_MapsStandardWindowsLevels(int percent, int expectedPixels)
    {
        Assert.Equal(expectedPixels, SessionDpiNormalizer.DpiPercentToPixels(percent));
    }

    [Theory]
    [InlineData(150)]
    [InlineData(200)]
    public void Normalize_ManagedWinduoSession_WritesAndVerifiesReadBack(int initialDpi)
    {
        var backend = new FakeSessionDpiBackend();
        backend.Accounts[3] = "winduo-seat1";
        backend.DpiBySession[3] = initialDpi;

        var result = SessionDpiNormalizer.Normalize(backend, 3, 100);

        Assert.Equal(DpiNormalizationOutcome.Applied, result.Outcome);
        Assert.Single(backend.AppliedWrites);
        Assert.Equal((3, 96), backend.AppliedWrites[0]);
        Assert.Equal(100, backend.DpiBySession[3]);
    }

    [Theory]
    [InlineData("arthur")]
    [InlineData("Administrator")]
    [InlineData("")]
    [InlineData(null)]
    public void Normalize_NonWinduoAccount_RefusesWithoutWriting(string? accountName)
    {
        var backend = new FakeSessionDpiBackend();
        backend.Accounts[1] = accountName;
        backend.DpiBySession[1] = 150;

        var result = SessionDpiNormalizer.Normalize(backend, 1, 100);

        Assert.Equal(DpiNormalizationOutcome.Failed, result.Outcome);
        Assert.Empty(backend.AppliedWrites);
        Assert.Equal(150, backend.DpiBySession[1]);
        Assert.Contains("winduo-*", result.Note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Normalize_SessionZero_RefusesWithoutWriting()
    {
        var backend = new FakeSessionDpiBackend();
        backend.Accounts[0] = "winduo-seat1";

        var result = SessionDpiNormalizer.Normalize(backend, 0, 100);

        Assert.Equal(DpiNormalizationOutcome.Failed, result.Outcome);
        Assert.Empty(backend.AppliedWrites);
    }

    [Fact]
    public void Normalize_UnsupportedTargetLevel_RefusesWithoutWriting()
    {
        var backend = new FakeSessionDpiBackend();
        backend.Accounts[3] = "winduo-seat1";
        backend.DpiBySession[3] = 150;

        var result = SessionDpiNormalizer.Normalize(backend, 3, 137);

        Assert.Equal(DpiNormalizationOutcome.Failed, result.Outcome);
        Assert.Empty(backend.AppliedWrites);
    }

    [Fact]
    public void Normalize_WriteFails_ReportsFailedWithReason()
    {
        var backend = new FakeSessionDpiBackend { FailWrite = true };
        backend.Accounts[3] = "winduo-seat1";
        backend.DpiBySession[3] = 200;

        var result = SessionDpiNormalizer.Normalize(backend, 3, 100);

        Assert.Equal(DpiNormalizationOutcome.Failed, result.Outcome);
        Assert.Contains("simulated access denied", result.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Normalize_ReadBackMismatchOrNull_ReportsFailedNeverFakeSuccess()
    {
        var backendMismatch = new FakeSessionDpiBackend { StickAfterWrite = false };
        backendMismatch.Accounts[3] = "winduo-seat1";
        backendMismatch.DpiBySession[3] = 150;

        var mismatch = SessionDpiNormalizer.Normalize(backendMismatch, 3, 100);
        Assert.Equal(DpiNormalizationOutcome.Failed, mismatch.Outcome);
        Assert.Contains("mismatch", mismatch.Note, StringComparison.OrdinalIgnoreCase);

        var backendUnreadable = new FakeSessionDpiBackend { StickAfterWrite = false };
        backendUnreadable.Accounts[3] = "winduo-seat1";
        backendUnreadable.DpiBySession[3] = null;

        var unreadable = SessionDpiNormalizer.Normalize(backendUnreadable, 3, 100);
        Assert.Equal(DpiNormalizationOutcome.Failed, unreadable.Outcome);
        Assert.Contains("re-read", unreadable.Note, StringComparison.OrdinalIgnoreCase);
    }
}
