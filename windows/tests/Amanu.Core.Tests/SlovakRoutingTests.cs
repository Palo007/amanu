using Amanu.Core.Processing;

namespace Amanu.Core.Tests;

public sealed class SlovakRoutingTests
{
    private const string Slovak =
        "Dobrý deň, som rád, že sme sa dnes stretli. Chcem vám ukázať, čo sme urobili minulý týždeň. " +
        "Ešte treba doriešiť rozpočet, lebo to ešte nie je hotové. Môžeme sa k tomu vrátiť zajtra, keď bude " +
        "Peter v kancelárii. Áno, to je dobrý nápad, ďakujem veľmi pekne.";

    private const string Czech =
        "Dobrý den, jsem rád, že jsme se dnes sešli. Chci vám ukázat, co jsme udělali minulý týden. " +
        "Ještě třeba dořešit rozpočet, protože to ještě není hotové. Můžeme se k tomu vrátit zítra, když bude " +
        "Petr v kanceláři. Ano, to je dobrý nápad, děkuji velmi pěkně.";

    private const string Polish =
        "Dzień dobry, cieszę się, że się dzisiaj spotkaliśmy. Chcę wam pokazać, co zrobiliśmy w zeszłym tygodniu. " +
        "Jeszcze trzeba dokończyć budżet, bo to jeszcze nie jest gotowe. Możemy do tego wrócić jutro, kiedy " +
        "Piotr będzie w biurze. Tak, to jest dobry pomysł, dziękuję bardzo.";

    private const string English =
        "Good morning, I am glad we could meet today. I want to show you what we did last week. " +
        "We still need to settle the budget, because it is not finished yet. We can come back to it tomorrow " +
        "when Peter is in the office. Yes, that is a good idea, thank you very much.";

    [Fact]
    public void Slovak_text_reads_as_Slovak() => Assert.True(SlovakRouting.LooksSlovak([Slovak]));

    [Theory]
    [InlineData(Czech)]
    [InlineData(Polish)]
    [InlineData(English)]
    public void Neighbouring_languages_do_not(string text) => Assert.False(SlovakRouting.LooksSlovak([text]));

    [Fact]
    public void A_few_Slovak_words_are_too_little_to_tell() => Assert.False(SlovakRouting.LooksSlovak(["Áno, som tu."]));

    [Fact]
    public void English_with_a_few_Slovak_lines_is_not_Slovak() =>
        Assert.False(SlovakRouting.LooksSlovak([English, English, English, "Áno, ďakujem."]));

    [Fact]
    public void A_meeting_set_to_Slovak_goes_to_the_Slovak_model_from_the_start()
    {
        Assert.Equal("parakeet-sk", SlovakRouting.Before("parakeet-ultra", false, "sk", _ => true));
        Assert.Null(SlovakRouting.Before("parakeet-ultra", false, "en", _ => true));
        Assert.Null(SlovakRouting.Before("parakeet-ultra", false, null, _ => true));
    }

    [Fact]
    public void Without_the_Slovak_model_the_chosen_model_stays()
    {
        Assert.Null(SlovakRouting.Before("parakeet-ultra", false, "sk", _ => false));
        Assert.False(SlovakRouting.Detects("parakeet-ultra", false, null, _ => false));
    }

    [Fact]
    public void A_session_asked_for_with_a_named_engine_keeps_it()
    {
        Assert.Null(SlovakRouting.Before("parakeet-ultra", true, "sk", _ => true));
        Assert.False(SlovakRouting.Detects("parakeet-ultra", true, null, _ => true));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("en", false)]
    [InlineData("sk", false)]
    public void Only_a_meeting_left_to_detection_is_read_for_Slovak(string? language, bool detects) =>
        Assert.Equal(detects, SlovakRouting.Detects("parakeet-ultra", false, language, _ => true));

    [Fact]
    public void A_short_track_is_heard_whole() =>
        Assert.Equal([(0, 600)], SlovakRouting.SampleRanges([(0, 600)], 600));

    [Fact]
    public void A_long_track_gives_three_pieces_of_thirty_seconds_spread_over_its_speech()
    {
        // One hour; speech only in the second half.
        var ranges = SlovakRouting.SampleRanges([(18_000, 36_000)], 36_000);
        Assert.Equal(3, ranges.Count);
        Assert.All(ranges, range => Assert.Equal(300, range.To - range.From));
        Assert.All(ranges, range => Assert.True(range.From >= 18_000 - 150));
        Assert.True(ranges[0].To <= ranges[1].From && ranges[1].To <= ranges[2].From);
    }

    [Fact]
    public void Pieces_never_run_past_the_track()
    {
        var ranges = SlovakRouting.SampleRanges([(35_900, 36_000)], 36_000);
        Assert.All(ranges, range => Assert.True(range.From >= 0 && range.To <= 36_000));
    }

    [Fact]
    public void The_Slovak_model_and_a_cloud_only_plan_are_left_alone()
    {
        Assert.False(SlovakRouting.Detects("parakeet-sk", false, null, _ => true));
        Assert.False(SlovakRouting.Detects(null, false, null, _ => true));
    }
}
