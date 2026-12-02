using System;
using System.Linq;
using Xunit;

namespace Ringside.Tests;

/// <summary>Antigravity's meter, read from "agy usage".</summary>
public sealed class AntigravityTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    const string Fresh =
        "Gemini Models\tWeekly Limit Remaining\t100%\t2026-12-09T13:01:31Z\n" +
        "Gemini Models\tFive Hour Limit Remaining\t100%\t2026-12-02T18:01:31Z\n" +
        "Claude and GPT models\tWeekly Limit Remaining\t100%\t2026-12-09T13:06:18Z\n" +
        "Claude and GPT models\tFive Hour Limit Remaining\t100%\t2026-12-02T18:06:18Z\n";

    const string Used =
        "Gemini Models\tWeekly Limit Remaining\t88%\t2026-12-09T13:01:31Z\n" +
        "Gemini Models\tFive Hour Limit Remaining\t40%\t2026-12-02T15:00:00Z\n" +
        "Claude and GPT models\tWeekly Limit Remaining\t70%\t2026-12-09T13:06:18Z\n" +
        "Claude and GPT models\tFive Hour Limit Remaining\t95%\t1970-01-01T00:00:00Z\n";

    static Snapshot Build(string output, DateTimeOffset? now = null) =>
        AntigravitySource.Build(new AntigravitySource.Answer(AntigravitySource.Parse(output), Now), now ?? Now);

    [Fact]
    public void Reads_all_four_lines()
    {
        var lines = AntigravitySource.Parse(Used);
        Assert.Equal(4, lines.Count);
        Assert.Equal(2, lines.Count(l => l.Gemini));
        var fiveHour = lines.Single(l => l.Gemini && l.Minutes == 300);
        Assert.Equal(60, fiveHour.Used, 3);
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 15, 0, 0, TimeSpan.Zero), fiveHour.ResetsAt);
    }

    [Fact]
    public void The_gauge_goes_by_the_gemini_pool()
    {
        var s = Build(Used);
        Assert.Equal("Antigravity", s.Provider);
        Assert.Equal(new[] { "5-hour", "Weekly", "Claude" }, s.Windows.Select(w => w.Label));
        Assert.Equal("5-hour", s.Primary!.Label);
        Assert.Equal(60, s.Primary.Percent, 3);
        Assert.Equal("Weekly", s.Pick(FocusWindow.Weekly)!.Label);
    }

    [Fact]
    public void The_other_pool_is_one_row_aside_with_its_fuller_window()
    {
        var other = Build(Used).Windows.Single(w => w.Label == "Claude");
        Assert.True(other.Aside);
        Assert.Equal(30, other.Percent, 3);
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 13, 6, 18, TimeSpan.Zero), other.ResetsAt);
    }

    [Fact]
    public void A_full_other_pool_is_never_the_gauge()
    {
        var s = Build("Gemini Models\tWeekly Limit Remaining\t90%\t2026-12-09T13:01:31Z\n" +
                      "Claude and GPT models\tWeekly Limit Remaining\t0%\t2026-12-09T13:06:18Z\n");
        Assert.Equal("Weekly", s.Primary!.Label);
        Assert.Equal(10, s.Primary.Percent, 3);
    }

    [Fact]
    public void An_unused_window_has_no_reset_to_show()
    {
        // While nothing is used, agy's reset moves with the clock, or is a 1970 placeholder.
        var s = Build(Fresh);
        Assert.All(s.Windows, w => { Assert.Equal(0, w.Percent); Assert.Null(w.ResetsAt); Assert.Equal(ResetKind.None, w.Kind); });
        Assert.Null(AntigravitySource.Parse(Used).Single(l => !l.Gemini && l.Minutes == 300).ResetsAt);
    }

    [Fact]
    public void A_window_past_its_reset_shows_as_lapsed()
    {
        var w = Build(Used, Now.AddHours(4)).Windows.Single(x => x.Label == "5-hour");
        Assert.True(w.Lapsed);
        Assert.Equal(0, w.Percent);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Error: not signed in\n")]
    [InlineData("Gemini Models\tWeekly Limit Remaining\tlots\t2026-12-09T13:01:31Z\n")]
    [InlineData("Gemini Models\tMonthly Limit Remaining\t50%\t2026-12-09T13:01:31Z\n")]
    [InlineData("Other Models\tWeekly Limit Remaining\t50%\t2026-12-09T13:01:31Z\n")]
    public void Output_that_is_not_a_reading_gives_no_lines(string? output) =>
        Assert.Empty(AntigravitySource.Parse(output));

    [Fact]
    public void Windows_line_endings_are_read()
    {
        Assert.Equal(4, AntigravitySource.Parse(Used.Replace("\n", "\r\n")).Count);
    }

    [Fact]
    public void Before_the_first_answer_the_meter_says_it_is_asking()
    {
        var src = new AntigravitySource("/nowhere/agy") { Quiet = true };
        var s = src.Read(Now);
        Assert.Empty(s.Windows);
        Assert.Equal("Asking Antigravity", s.Note);
    }

    [Fact]
    public void A_failed_ask_keeps_the_last_answer_with_the_reason()
    {
        var src = new AntigravitySource("/nowhere/agy") { Quiet = true };
        src.Offer(new AntigravitySource.Answer(AntigravitySource.Parse(Used), Now));
        src.Offer(null, "agy usage gave no reading; signed out?");
        var s = src.Read(Now.AddMinutes(3));
        Assert.Equal(3, s.Windows.Count);
        Assert.Equal("agy usage gave no reading; signed out?", s.Note);
        Assert.True(s.IsStale(Now.AddMinutes(20)));
    }

    [Fact]
    public void Settings_carry_the_meter_after_codex()
    {
        var s = new Settings { ShowAntigravity = true, AntigravityColor = "nonsense" };
        s.Normalize();
        Assert.True(s.Shows(AntigravitySource.Name));
        Assert.Equal(Palette.AntigravityDefault, s.ColorOf(AntigravitySource.Name));
        Assert.False(new Settings().ShowAntigravity);
        var only = new Settings { ShowClaude = false, ShowCodex = false, ShowAntigravity = true };
        only.Normalize();
        Assert.False(only.ShowClaude);
        Assert.True(only.ShowAntigravity);
    }
}
