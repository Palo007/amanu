using System.Text.RegularExpressions;

namespace Amanu.Core.Processing;

/// <summary>
/// When a Slovak meeting goes to the KInIT Slovak Parakeet in place of the chosen
/// local model. It does so only where that model is on this computer, and never
/// for a session somebody asked to re-transcribe with a named engine: that choice
/// is kept as it was asked.
/// </summary>
public static partial class SlovakRouting
{
    public const string Engine = "parakeet-sk";

    /// <summary>
    /// The model to use from the start, or null. A meeting set to Slovak needs no
    /// guess, so it goes to the Slovak model before anything is heard.
    /// </summary>
    public static string? Before(string? local, bool sessionChoice, string? language, Func<string, bool> ready) =>
        MaySwitch(local, sessionChoice, ready) && Code(language) == "sk" ? Engine : null;

    /// <summary>
    /// Whether a sample of the recording is heard by the chosen model first, to see
    /// if it is Slovak. Only a meeting left on "Detect automatically" is checked:
    /// one set to another language is that language.
    /// </summary>
    public static bool Detects(string? local, bool sessionChoice, string? language, Func<string, bool> ready) =>
        MaySwitch(local, sessionChoice, ready) && MeetingLanguages.Expected(language).Count == 0;

    /// <summary>
    /// The parts of a track heard to tell its language, as 100 ms block ranges
    /// [From, To). A short track is heard whole. A long one gives <paramref name="pieces"/>
    /// pieces of <paramref name="pieceBlocks"/> blocks, spread over its speech, so a
    /// meeting that opens with English small talk is still heard in its main language.
    /// </summary>
    public static IReadOnlyList<(int From, int To)> SampleRanges(
        IReadOnlyList<(int From, int To)> speech, int totalBlocks, int pieces = 3, int pieceBlocks = 300)
    {
        if (totalBlocks <= 0) return [];
        if (totalBlocks <= pieces * pieceBlocks) return [(0, totalBlocks)];
        var spoken = speech.Sum(range => Math.Max(0, Math.Min(range.To, totalBlocks) - range.From));
        var ranges = new List<(int From, int To)>();
        for (var piece = 0; piece < pieces; piece++)
        {
            // The block at this share of the speech (or of the track, when no speech was measured).
            var share = (piece + 0.5) / pieces;
            var at = spoken == 0 ? (int)(share * totalBlocks) : BlockAt(speech, (int)(share * spoken));
            var from = Math.Clamp(at - pieceBlocks / 2, 0, totalBlocks - pieceBlocks);
            var to = from + pieceBlocks;
            if (ranges.Count > 0 && from <= ranges[^1].To) ranges[^1] = (ranges[^1].From, Math.Max(ranges[^1].To, to));
            else ranges.Add((from, to));
        }
        return ranges;
    }

    private static int BlockAt(IReadOnlyList<(int From, int To)> speech, int index)
    {
        foreach (var (from, to) in speech)
        {
            if (index < to - from) return from + index;
            index -= to - from;
        }
        return speech[^1].To - 1;
    }

    private static bool MaySwitch(string? local, bool sessionChoice, Func<string, bool> ready) =>
        !sessionChoice && local is not null
        && !local.Equals(Engine, StringComparison.OrdinalIgnoreCase)
        && ready(Engine);

    private static string? Code(string? language) => language?.Trim().ToLowerInvariant();

    // Words that are Slovak and not Czech or Polish: the two languages a Slovak
    // guess is most often confused with. Words the three share ("je", "to", "na")
    // say nothing and are left out.
    private static readonly HashSet<string> SlovakWords = new(StringComparer.Ordinal)
    {
        "som", "sme", "ste", "áno", "aj", "ako", "keď", "lebo", "teda", "ktorý", "ktorá", "ktoré", "ktorí",
        "čo", "veľmi", "môže", "môžeme", "môžem", "ešte", "treba", "všetko", "niečo", "preto",
        "bolo", "boli", "bol", "bola", "tiež", "mne", "sa",
        "potrebujeme", "chcem", "chceme", "viem", "vieme", "neviem", "hej", "proste", "vlastne",
    };

    private static readonly HashSet<string> OtherWords = new(StringComparer.Ordinal)
    {
        // Czech
        "jsem", "jsme", "jste", "jsou", "ano", "jako", "když", "protože", "který", "která", "které", "co",
        "jen", "velmi", "může", "ještě", "teď", "třeba", "všechno", "něco", "proto", "ne", "bylo", "byl",
        "taky", "tady", "není", "bych", "vlastně", "prostě", "jo",
        // Polish
        "się", "jest", "że", "jak", "tylko", "bardzo", "może", "jeszcze", "wszystko", "dlaczego",
    };

    /// <summary>
    /// Whether text reads as Slovak. It counts words found only in Slovak, and
    /// words with the letters only Slovak has (ľ ĺ ŕ ô ä), against the same for
    /// Czech and Polish. A short text says too little and is never Slovak.
    /// </summary>
    public static bool LooksSlovak(IEnumerable<string> texts)
    {
        int words = 0, slovak = 0, other = 0;
        foreach (var text in texts)
        {
            foreach (Match match in Word().Matches(text.ToLowerInvariant()))
            {
                var word = match.Value;
                words++;
                if (SlovakWords.Contains(word) || word.AsSpan().IndexOfAny("ľĺŕôä") >= 0) slovak++;
                else if (OtherWords.Contains(word) || word.AsSpan().IndexOfAny("řůěłąęśźżćń") >= 0) other++;
            }
        }
        return words >= 20 && slovak >= Math.Max(3, words * 0.05) && slovak > other * 2;
    }

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Word();
}
