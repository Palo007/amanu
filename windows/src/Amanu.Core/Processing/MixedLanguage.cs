using System.Text.RegularExpressions;

namespace Amanu.Core.Processing;

/// <summary>
/// A 60 s chunk that holds two languages makes Parakeet skip whole sentences: it settles on
/// one language and writes nothing for the other. This finds such a chunk by the speech that
/// has no word over it, says where to cut it at pauses, and picks the model for each piece.
/// The numbers were set on read sentences of both languages joined into calls, and checked for how
/// often they start on real calls (windows/tests/quality/README.md, "Two languages in one call").
/// </summary>
public static partial class MixedLanguage
{
    private const string English = "parakeet-ultra";
    /// <summary>More of the speech than this without words means that the engine skipped something.</summary>
    public const double SkippedShare = 0.05;
    /// <summary>
    /// A chunk under this mean token probability is heard again too: the Slovak model sometimes writes
    /// Slovak-sounding words over English instead of skipping it. At 0.97 half of the minutes of real
    /// Slovak calls were heard again, and nothing was gained there.
    /// </summary>
    public const double UnsureChunk = 0.95;
    /// <summary>Under this mean token probability the other model is asked about a piece.</summary>
    public const double Sure = 0.97;

    private const int PauseBlocks = 4, ShortestBlocks = 20, LongestBlocks = 250, SearchFromBlocks = 150;

    /// <summary>
    /// The share of the speech, 0 to 1, that no word covers. <paramref name="blocks"/> are the mean
    /// squares of the chunk's 100 ms blocks. Half a second around a word counts as covered.
    /// </summary>
    public static double Skipped(IReadOnlyList<double> blocks, IReadOnlyList<TimedWord> words)
    {
        var (levels, floor, speech) = Measure(blocks);
        var limit = Math.Max(floor + 6, speech - 22);
        var covered = new bool[blocks.Count];
        foreach (var word in words)
            for (var at = Math.Max(0, (int)(word.StartMs / 100) - 5); at < Math.Min(covered.Length, (int)(word.EndMs / 100) + 6); at++)
                covered[at] = true;
        int spoken = 0, missed = 0;
        for (var at = 0; at < levels.Length; at++)
        {
            if (levels[at] <= limit) continue;
            spoken++;
            if (!covered[at]) missed++;
        }
        return spoken == 0 ? 0 : (double)missed / spoken;
    }

    public static bool HearAgain(IReadOnlyList<double> blocks, HeardPiece whole) =>
        whole.Sureness < UnsureChunk || Skipped(blocks, whole.Words) > SkippedShare;

    /// <summary>
    /// The chunk as pieces [From, To) in blocks: cut in the middle of each pause of 0.4 s or more,
    /// no piece under 2 s, and one over 25 s cut at its quietest block.
    /// </summary>
    public static IReadOnlyList<(int From, int To)> Pieces(IReadOnlyList<double> blocks)
    {
        var (levels, floor, speech) = Measure(blocks);
        var limit = Math.Max(floor + 6, speech - 27);
        var pieces = new List<(int From, int To)>();
        var start = 0;
        void Add(int end)
        {
            while (end - start > LongestBlocks)
            {
                var cut = start + SearchFromBlocks;
                for (var at = cut; at < start + LongestBlocks; at++) if (levels[at] < levels[cut]) cut = at;
                pieces.Add((start, cut));
                start = cut;
            }
            if (end > start) pieces.Add((start, end));
            start = end;
        }
        for (var at = 0; at < levels.Length; at++)
        {
            if (levels[at] >= limit) continue;
            var end = at;
            while (end < levels.Length && levels[end] < limit) end++;
            if (end - at >= PauseBlocks && at - start >= ShortestBlocks && levels.Length - end >= ShortestBlocks) Add((at + end) / 2);
            at = end;
        }
        Add(levels.Length);
        return pieces;
    }

    /// <summary>
    /// The model asked beside <paramref name="model"/> in a meeting that may hold both languages, or null.
    /// A meeting set to a language other than Slovak is that language, and a model somebody asked for by
    /// name for this session is the only one used.
    /// </summary>
    public static string? SecondModel(string model, bool sessionChoice, string? language, Func<string, bool> ready)
    {
        var expected = MeetingLanguages.Expected(language);
        if (sessionChoice || (expected.Count > 0 && expected[0] != "sk")) return null;
        var second = model.Equals(SlovakRouting.Engine, StringComparison.OrdinalIgnoreCase) ? English
            : model.Equals(English, StringComparison.OrdinalIgnoreCase) ? SlovakRouting.Engine : null;
        return second is not null && ready(second) ? second : null;
    }

    /// <summary>
    /// Whether the second model's answer for a piece is kept over the first one's. Sureness alone is
    /// not enough: on noisy Slovak it chose the English model for 14 % of the pieces, wrongly. So the
    /// second answer must also read as the language that its model is for.
    /// </summary>
    public static bool PrefersSecond(HeardPiece first, HeardPiece second, string secondModel) =>
        first.Sureness < Sure && second.Sureness > first.Sureness
        && Reads(second.Text) == (secondModel == English ? "en" : "sk");

    /// <summary>"en" or "sk" by the common words of each, or "" when they are level. A Slovak letter makes a word Slovak.</summary>
    public static string Reads(string text)
    {
        int english = 0, slovak = 0;
        foreach (Match match in Word().Matches(text.ToLowerInvariant()))
        {
            if (match.Value.AsSpan().IndexOfAny("ľĺŕôäčďňťžšáéíóúý") >= 0) slovak++;
            else if (EnglishWords.Contains(match.Value)) { if (!SlovakWords.Contains(match.Value)) english++; }
            else if (SlovakWords.Contains(match.Value)) slovak++;
        }
        return english > slovak ? "en" : slovak > english ? "sk" : "";
    }

    private static (double[] Levels, double Floor, double Speech) Measure(IReadOnlyList<double> blocks)
    {
        var levels = blocks.Select(block => 10 * Math.Log10(block + 1e-12)).ToArray();
        if (levels.Length == 0) return (levels, 0, 0);
        var floor = SpeechLevels.Percentile(levels, 0.10);
        var loud = blocks.Where((_, at) => levels[at] > floor + 6).ToArray();
        return (levels, floor, loud.Length == 0 ? floor : 10 * Math.Log10(loud.Average() + 1e-12));
    }

    private static readonly HashSet<string> EnglishWords = new((
        "the a an and of to in is it that you i we for on with this be are was have not do so but they at or from as what can there if "
        + "all would one like just about yeah okay ok yes right well know think because will your my he she his her their which has had "
        + "been more when who how").Split(' '), StringComparer.Ordinal);

    private static readonly HashSet<string> SlovakWords = new((
        "a sa na v je že to aj s z do o som sme ste áno ako keď lebo ktorý ktorá ktoré ktorí čo veľmi môže ešte treba bolo boli bol "
        + "bola tiež pre od po za by ale tak si nie k zo pri sú už len").Split(' '), StringComparer.Ordinal);

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Word();
}
