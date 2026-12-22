using static Amanu.Core.Localization.Localized;

namespace Amanu.Core.Configuration;

/// <summary>
/// How the setup form offers the echo_model setting: two models under plain
/// names. The other values stay valid in config.json, because the quality suite
/// compares echo removers against each other; see windows/ECHO_REMOVAL.md for
/// what each of them does.
/// </summary>
public static class EchoChoices
{
    /// <summary>In the order the menu lists them: the most accurate, which is the default, then the quick one.</summary>
    public static readonly IReadOnlyList<string> Main = ["solve-gate-cut", "solve-floor"];

    /// <summary>What the menu calls the model. One that only config.json can choose goes by its own name.</summary>
    public static string Title(string model) => model switch
    {
        "solve-gate-cut" => T("Best", "Лучшая"),
        "solve-floor" => T("Fast", "Быстрая"),
        _ => model,
    };

    /// <summary>What the menu lists: the two models, and the configured one after them when it is neither, so the menu never hides what runs.</summary>
    public static IReadOnlyList<string> Offered(string? configured) =>
        configured is null || Main.Contains(configured) ? Main : [.. Main, configured];

    /// <summary>What choosing the model means for the transcript, with the name the transcript records it by.</summary>
    public static string Describe(string model) => model switch
    {
        "solve-gate-cut" => T("Best gets the most of your words right, in quiet and in noise. Transcripts call it solve-gate-cut.",
            "«Лучшая» точнее всего передаёт ваши слова, и в тишине, и в шуме. В расшифровке она называется solve-gate-cut."),
        "solve-floor" => T("Fast removes echo about 5 times quicker than Best, for a slow computer, but gets more of your words wrong. Transcripts call it solve-floor.",
            "«Быстрая» убирает эхо примерно в 5 раз быстрее «Лучшей», для медленного компьютера, но чаще ошибается в ваших словах. В расшифровке она называется solve-floor."),
        _ => T($"{model} was set in config.json. It is kept for comparing echo removers; windows/ECHO_REMOVAL.md says what it does.",
            $"{model} задана в config.json. Она нужна для сравнения эхоподавителей; что она делает, написано в windows/ECHO_REMOVAL.md."),
    };
}
