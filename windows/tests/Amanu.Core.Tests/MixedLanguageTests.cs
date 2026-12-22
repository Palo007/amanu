using Amanu.Core.Processing;
using Xunit;

namespace Amanu.Core.Tests;

public sealed class MixedLanguageTests
{
    private const double Loud = 0.01, Quiet = 0.0000001;

    /// <summary>Blocks of 100 ms: (count, level) runs.</summary>
    private static double[] Blocks(params (int Count, double Level)[] runs) =>
        runs.SelectMany(run => Enumerable.Repeat(run.Level, run.Count)).ToArray();

    private static HeardPiece Piece(string text, double? sureness) => new(text, [], sureness);

    [Fact]
    public void Speech_without_words_is_counted_as_skipped_and_silence_is_not()
    {
        // 10 s of speech, 5 s of silence, 10 s of speech. Words cover only the first stretch.
        var blocks = Blocks((100, Loud), (50, Quiet), (100, Loud));
        var first = new TimedWord(0, 9900, "a");
        Assert.Equal(0.5, MixedLanguage.Skipped(blocks, [first]), 2);
        Assert.Equal(0, MixedLanguage.Skipped(blocks, [first, new TimedWord(15000, 25000, "b")]));
        Assert.Equal(1, MixedLanguage.Skipped(blocks, []));
        Assert.Equal(0, MixedLanguage.Skipped([], []));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.001)]
    public void How_loud_the_track_is_does_not_change_the_answer(double gain)
    {
        var blocks = Blocks((100, Loud * gain), (50, Quiet * gain), (100, Loud * gain));
        Assert.Equal(0.5, MixedLanguage.Skipped(blocks, [new TimedWord(0, 9900, "a")]), 2);
        Assert.Equal([(0, 125), (125, 250)], MixedLanguage.Pieces(blocks));
    }

    [Fact]
    public void A_chunk_is_heard_again_when_speech_was_skipped_or_the_engine_was_unsure()
    {
        var blocks = Blocks((100, Loud), (50, Quiet), (100, Loud));
        TimedWord first = new(0, 9900, "a"), second = new(15000, 25000, "b");
        Assert.False(MixedLanguage.HearAgain(blocks, new HeardPiece("a b", [first, second], 0.96)));
        Assert.True(MixedLanguage.HearAgain(blocks, new HeardPiece("a b", [first, second], 0.94)));
        Assert.True(MixedLanguage.HearAgain(blocks, new HeardPiece("a", [first], 0.99)));
    }

    [Fact]
    public void Pieces_cover_the_chunk_once_and_none_is_too_short_or_too_long()
    {
        // A pause after 1 s is too early to cut at, a 0.2 s one is too short, and 40 s of speech has no pause at all.
        var blocks = Blocks((10, Loud), (10, Quiet), (50, Loud), (2, Quiet), (50, Loud), (10, Quiet), (400, Loud), (68, Quiet));
        var pieces = MixedLanguage.Pieces(blocks);
        Assert.Equal(0, pieces[0].From);
        Assert.Equal(blocks.Length, pieces[^1].To);
        for (var at = 1; at < pieces.Count; at++) Assert.Equal(pieces[at - 1].To, pieces[at].From);
        Assert.Contains(127, pieces.Select(piece => piece.To));
        Assert.DoesNotContain(pieces, piece => piece.To - piece.From is < 20 or > 250);
        Assert.Empty(MixedLanguage.Pieces([]));
    }

    [Fact]
    public void The_second_model_wins_only_when_it_is_surer_and_reads_as_its_own_language()
    {
        const string english = "I think that we have to look at this", slovak = "myslím že sa na to ešte treba pozrieť", none = "Bratislava Pipeliner";
        Assert.True(MixedLanguage.PrefersSecond(Piece("aj tink dat", 0.8), Piece(english, 0.98), "parakeet-ultra"));
        Assert.False(MixedLanguage.PrefersSecond(Piece(slovak, 0.98), Piece(english, 0.99), "parakeet-ultra"));
        Assert.False(MixedLanguage.PrefersSecond(Piece(slovak, 0.9), Piece(english, 0.85), "parakeet-ultra"));
        Assert.False(MixedLanguage.PrefersSecond(Piece(slovak, 0.8), Piece(slovak, 0.9), "parakeet-ultra"));
        Assert.False(MixedLanguage.PrefersSecond(Piece(slovak, 0.8), Piece(none, 0.9), "parakeet-ultra"));
        Assert.True(MixedLanguage.PrefersSecond(Piece(english, 0.8), Piece(slovak, 0.9), "parakeet-sk"));
        Assert.False(MixedLanguage.PrefersSecond(Piece(english, 0.8), Piece(english, 0.9), "parakeet-sk"));
        Assert.False(MixedLanguage.PrefersSecond(Piece(slovak, 0.8), Piece(english, null), "parakeet-ultra"));
    }

    [Theory]
    [InlineData("parakeet-sk", false, null, "parakeet-ultra")]
    [InlineData("parakeet-ultra", false, "", "parakeet-sk")]
    [InlineData("parakeet-sk", false, "sk", "parakeet-ultra")]
    [InlineData("parakeet-ultra", false, "en", null)]
    [InlineData("parakeet-ultra", false, "de", null)]
    [InlineData("parakeet-sk", true, null, null)]
    [InlineData("whisper", false, null, null)]
    public void Two_models_are_used_only_in_a_meeting_that_may_be_Slovak(string model, bool sessionChoice, string? language, string? second)
    {
        Assert.Equal(second, MixedLanguage.SecondModel(model, sessionChoice, language, _ => true));
        Assert.Null(MixedLanguage.SecondModel(model, sessionChoice, language, _ => false));
    }
}
