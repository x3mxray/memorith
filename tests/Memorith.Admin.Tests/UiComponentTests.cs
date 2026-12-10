using Bunit;
using Memorith.Admin.Components.Ui;
using Shouldly;

namespace Memorith.Admin.Tests;

/// <summary>The shared UI pieces: status tones, badges, meters and compact times.</summary>
public sealed class UiComponentTests : BunitContext
{
    [Theory]
    [InlineData("active", Tone.Positive)]
    [InlineData("Synced", Tone.Positive)]
    [InlineData("superseded", Tone.Neutral)]
    [InlineData("expired", Tone.Caution)]
    [InlineData("erased", Tone.Critical)]
    [InlineData("failed", Tone.Critical)]
    [InlineData("something new", Tone.Neutral)]
    [InlineData(null, Tone.Neutral)]
    public void Status_words_map_to_a_tone(string? status, string tone) => Tone.Of(status).ShouldBe(tone);

    [Fact]
    public void A_badge_keeps_the_word_as_its_text()
    {
        var cut = Render<Badge>(p => p.Add(c => c.Text, "erased"));

        cut.Find("span.badge").TextContent.ShouldBe("erased");
        cut.Find("span.badge").ClassList.ShouldContain("tone-critical");
    }

    [Fact]
    public void A_meter_shows_the_number_and_clamps_the_bar()
    {
        var cut = Render<Meter>(p => p.Add(c => c.Value, 6.5).Add(c => c.Max, 4));

        cut.Find(".meter-value").TextContent.ShouldBe("6.5");
        cut.Find(".meter-fill").GetAttribute("style").ShouldBe("--fill: 100%");
    }

    [Fact]
    public void A_time_shows_minutes_and_keeps_seconds_in_the_tooltip()
    {
        var at = new DateTimeOffset(2026, 12, 10, 14, 3, 5, TimeSpan.FromHours(2));

        var cut = Render<When>(p => p.Add(c => c.At, at));

        var time = cut.Find("time");
        time.TextContent.ShouldBe("2026-12-10 12:03");
        time.GetAttribute("title").ShouldBe("2026-12-10 12:03:05Z");
    }

    [Fact]
    public void No_time_renders_nothing()
    {
        var cut = Render<When>(p => p.Add(c => c.At, null));

        cut.Markup.Trim().ShouldBeEmpty();
    }
}
