using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Amanu.Core.Configuration;
using Amanu.Core.Processing;
using static Amanu.Core.Localization.Localized;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using PasswordBox = System.Windows.Controls.PasswordBox;
using ProgressBar = System.Windows.Controls.ProgressBar;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBox = System.Windows.Controls.TextBox;

namespace Amanu.App;

/// <summary>
/// Everything a new installation is asked, and the first tab of Settings: one
/// form in two places, so the two never drift into disagreeing about what Amanu
/// offers. Every control takes effect the moment it is changed — there is no
/// Save button, because a switch that does nothing until another button is found
/// is a switch that lies about the state it shows.
/// </summary>
/// <remarks>The sections, their order and their words follow the macOS setup form.</remarks>
internal sealed class SetupForm
{
    private readonly AmanuRuntime runtime;
    private readonly bool showsConfigProblems;
    private bool refreshing;

    private readonly TextBlock configProblem = Ui.Status("", Ui.Caution);

    private readonly CheckBox launch = Ui.Switch(T("Start when you sign in", "Запускать при входе в Windows"));
    private readonly TextBlock micStatus = Ui.Status();
    private readonly System.Windows.Controls.Button micSettings;

    private readonly CheckBox cloud = Ui.Switch(T("In the cloud", "В облаке"));
    private readonly Dictionary<string, RadioButton> providerCards = [];
    private readonly Dictionary<string, TextBlock> providerStatus = [];
    private readonly StackPanel keyLine = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
    private readonly PasswordBox cloudKey;
    private readonly TextBlock cloudKeyStatus = Ui.Status();
    private readonly StackPanel keySaved = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock keySavedText = Ui.Status();
    private string? pendingProvider;
    private bool replacingKey;
    /// <summary>True while the key field takes one more Gemini key instead of replacing the first.</summary>
    private bool addingKey;
    private Button addKey = null!;
    private Button removeExtraKeys = null!;

    /// <summary>The Gemini models, first to third, shown while Gemini is the provider and has a key.</summary>
    private readonly StackPanel geminiModels = new() { Margin = new Thickness(0, 10, 0, 0) };
    private readonly ComboBox[] geminiModelPicks = [new() { MinWidth = 180 }, new() { MinWidth = 180 }, new() { MinWidth = 180 }];
    private readonly TextBlock geminiModelsStatus = Ui.Status();
    /// <summary>What Google offered when last asked; null until the answer arrives or when it could not be asked.</summary>
    private IReadOnlyList<string>? geminiOffered;

    private readonly CheckBox local = Ui.Switch(T("On this computer", "На этом компьютере"));
    private TextBlock localDetail = Ui.Detail("");
    private readonly Dictionary<string, RadioButton> localCards = [];
    private readonly Dictionary<string, TextBlock> localStatus = [];
    private readonly Dictionary<string, System.Windows.Controls.Button> localDownload = [];
    private readonly ProgressBar downloadBar = new() { Width = 120, Height = 4, Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock downloadStatus = Ui.Status();
    private readonly Dictionary<string, string> downloadErrors = [];

    private readonly ComboBox language = new() { MinWidth = 220 };
    private readonly TextBlock languageNote = Ui.Status();
    private readonly CheckBox live = Ui.Switch(T("Live transcript", "Расшифровка на лету"));
    private readonly TextBlock liveModelStatus = Ui.Status();
    private readonly Dictionary<string, RadioButton> liveCards = [];
    private readonly TextBlock liveGeminiStatus = Ui.Status();
    private readonly CheckBox echoRemoval = Ui.Switch(T("Remove the call’s echo from my microphone", "Убирать эхо звонка из моего микрофона"));
    private readonly ComboBox echoModel = new() { MinWidth = 180 };
    private readonly TextBlock echoDetail = Ui.Detail("");
    private readonly CheckBox echoFilter = Ui.Switch(T("Drop echoed speech from the transcript", "Убирать отражённую речь из расшифровки"));
    private Grid? liveModelRow;

    private readonly TextBlock folderPath = new() { FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock folderDetail = Ui.Detail(FolderAdvice);
    private readonly CheckBox keepAudio = Ui.Switch(T("Keep the audio after transcribing", "Оставлять звук после расшифровки"));

    private readonly CheckBox summaries = Ui.Switch(T("Write summaries", "Писать саммари"));
    private readonly Dictionary<string, RadioButton> summaryCards = [];
    private readonly Dictionary<string, TextBlock> summaryStatus = [];
    private readonly Dictionary<string, (TextBlock Install, Button SignIn)> cliActions = [];
    private readonly ComboBox keyProvider = new() { MinWidth = 150, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly PasswordBox summaryKey;
    private readonly FrameworkElement summaryKeyView;
    private readonly TextBlock summaryKeyStatus = Ui.Status();
    private readonly StackPanel openAiOptions = new();
    private Grid? openAiBaseRow;
    private TextBlock? summaryKeyLink;
    private readonly TextBox openAiBaseUrl;
    private readonly TextBox openAiModel;
    private readonly TextBox ollamaBaseUrl;
    private readonly TextBox ollamaModel;
    private readonly TextBlock summaryAuto = Ui.Status();

    private readonly CheckBox tray = Ui.Switch(T("In the notification area", "В области уведомлений"));
    private readonly CheckBox taskbar = Ui.Switch(T("On the taskbar", "На панели задач"));
    private readonly TextBlock noIconsNote = Ui.Status();
    private readonly CheckBox autoRecord = Ui.Switch(T("Record meetings automatically", "Записывать встречи автоматически"));
    private readonly TextBlock autoRecordDetail = Ui.Detail("");
    private readonly CheckBox analytics = Ui.Switch(T("Send usage statistics", "Отправлять статистику об использовании"));

    public StackPanel View { get; } = new() { Margin = new Thickness(Ui.Gutter, 20, Ui.Gutter, 8) };

    /// <summary>Anything a host shows about the form may have changed — what is left to do.</summary>
    public event EventHandler? StateChanged;

    public SetupForm(AmanuRuntime runtime, bool showsConfigProblems = true)
    {
        this.runtime = runtime;
        this.showsConfigProblems = showsConfigProblems;
        localDownload["nemotron-live"] = Ui.Button(T("Download live model…", "Скачать модель лайва…"), () => _ = DownloadAsync("nemotron-live"));
        micSettings = Ui.Button(T("Open settings", "Открыть параметры"), MicrophoneAccess.OpenSettings);
        (var cloudKeyView, cloudKey) = Ui.Secret(T("paste key", "вставьте ключ"), 260);
        (summaryKeyView, summaryKey) = Ui.Secret(T("API key", "API-ключ"));
        (var openAiBaseView, openAiBaseUrl) = Ui.Field(T("API server URL", "URL API-сервера"));
        (var openAiModelView, openAiModel) = Ui.Field("gpt-5");
        (var ollamaBaseView, ollamaBaseUrl) = Ui.Field("http://127.0.0.1:11434");
        (var ollamaModelView, ollamaModel) = Ui.Field("qwen3:8b");

        configProblem.Margin = new Thickness(0, 0, 0, 16);
        configProblem.Visibility = Visibility.Collapsed;
        View.Children.Add(configProblem);

        View.Children.Add(Ui.Section(T("Access", "Доступ"), Ui.Box(
            Ui.Row(launch,
                Ui.Title(T("Start when you sign in to Windows", "Запускать при входе в Windows")),
                Ui.Detail(T("So a meeting is never missed because nobody opened Amanu.", "Чтобы встреча не пропала из-за того, что Amanu никто не открыл."))),
            Ui.Row(Ui.Symbol(""),
                Ui.Title(T("Microphone", "Микрофон")),
                Ui.Detail(T("Your side of the call. Windows asks for it under Privacy › Microphone.",
                    "Ваша сторона разговора. Windows разрешает его в «Конфиденциальность › Микрофон».")),
                micStatus, micSettings),
            Ui.Row(Ui.Symbol(""),
                Ui.Title(T("Call audio", "Звук звонка")),
                Ui.Detail(runtime.Settings.SystemAudio == "app"
                    ? T("Windows needs no permission for it. Amanu records only the call app’s own sound; in a browser, other tabs of the same browser can be heard too.",
                        "Windows не спрашивает на него разрешения. Amanu записывает только звук самого приложения звонка; в браузере могут попасть и другие его вкладки.")
                    : T("Windows needs no permission for it. Amanu records everything Windows plays during a call, so mute music and notifications then.",
                        "Windows не спрашивает на него разрешения. Во время звонка Amanu записывает всё, что играет Windows, поэтому выключайте тогда музыку и уведомления."))))));

        View.Children.Add(Ui.Section(T("Transcription", "Расшифровка"), Ui.Group(14,
            TranscriptionBox(cloudKeyView),
            LanguageRow(),
            Ui.Box(Ui.Row(live,
                Ui.Title(T("I want a live transcript during meetings", "Показывать расшифровку прямо во время встречи")),
                Ui.Detail(T("Words appear as you speak. The final transcript is still made afterwards, with the engine chosen above.",
                    "Слова появляются по мере речи. Итоговая расшифровка всё равно делается после встречи движком, выбранным выше."))),
                LiveEngineCards(),
                liveModelRow = Ui.Row(Ui.Symbol(""), liveModelStatus, Ui.Detail(""), localDownload["nemotron-live"])),
            EchoBox())));

        View.Children.Add(Ui.Section(T("Files", "Файлы"), Ui.Box(
            Ui.Row(Ui.Symbol(""), folderPath, folderDetail, Ui.Button(T("Choose…", "Выбрать…"), ChooseFolder)),
            Ui.Row(Ui.Symbol(""), Ui.Title(T("Keep the audio after transcribing", "Оставлять звук после расшифровки")),
                Ui.Detail(T("One stereo M4A: your mic on the left, the other side on the right.",
                    "Один стереофайл M4A: ваш микрофон слева, собеседники справа.")), keepAudio))));

        View.Children.Add(Ui.Section(T("Summaries", "Саммари"), SummaryChoices(openAiBaseView, openAiModelView, ollamaBaseView, ollamaModelView), summaries));

        noIconsNote.Margin = new Thickness(0, Ui.HeaderGap, 0, 0);
        View.Children.Add(Ui.Section(T("Where Amanu shows up", "Где видно Amanu"), Ui.Group(0,
            Ui.Box(
                Ui.Row(tray, Ui.Title(T("In the notification area", "В области уведомлений")),
                    Ui.Detail(T("The icon by the clock, with a red dot while a meeting records — and the menu with everything in it.",
                        "Значок у часов, во время встречи на нём красная точка, и меню со всем остальным."))),
                Ui.Row(taskbar, Ui.Title(T("On the taskbar", "На панели задач")),
                    Ui.Detail(T("The Amanu window on the taskbar and in Alt+Tab, like any other program.",
                        "Окно Amanu на панели задач и в Alt+Tab, как у любой программы.")))),
            noIconsNote)));

        var autoBox = Ui.Box(Ui.Row(autoRecord,
            Ui.Title(T("Record meetings automatically", "Записывать встречи автоматически")),
            autoRecordDetail));
        autoBox.Margin = new Thickness(0, 0, 0, Ui.SectionGap);
        View.Children.Add(autoBox);

        var analyticsBox = Ui.Box(Ui.Row(analytics,
            Ui.Title(T("Send usage statistics", "Отправлять статистику об использовании")),
            Ui.Detail(T("Feature usage with a random installation identifier; no meeting content.",
                "Использование функций со случайным идентификатором установки; без содержимого встреч.")),
            Ui.Link(T("What exactly", "Что именно"), "https://github.com/gsamat/amanu/blob/master/docs/analytics.md")));
        View.Children.Add(analyticsBox);

        Wire();
        runtime.SettingsChanged += OnSettingsChanged;
        runtime.DownloadProgressChanged += OnDownloadProgress;
        Refresh();
        _ = DetectToolsAsync();
        _ = LoadGeminiModelsAsync();
    }

    /// <summary>
    /// Asks Google which models the first Gemini key can use, so the pickers offer today's models
    /// rather than a list frozen into this build. Without an answer the pickers keep what is saved.
    /// </summary>
    private async Task LoadGeminiModelsAsync()
    {
        if (runtime.GetSecret(SecretNames.Gemini) is not { Length: > 0 } key) return;
        geminiModelsStatus.Text = T("asking Google which models there are…", "спрашиваю у Google список моделей…");
        geminiOffered = await KeyCheck.GeminiModelsAsync(runtime.Http, key, CancellationToken.None);
        geminiModelsStatus.Text = geminiOffered is null
            ? T("couldn’t get the list from Google; the saved models are shown", "не удалось получить список от Google; показаны сохранённые модели")
            : T($"{geminiOffered.Count} models from Google", $"{geminiOffered.Count} моделей от Google");
        Refresh();
    }

    /// <summary>The three pickers' choices as the order to save: blanks and repeats dropped.</summary>
    private void GeminiModelsPicked()
    {
        if (refreshing) return;
        var picked = geminiModelPicks.Select(pick => pick.SelectedItem is ComboBoxItem { Tag: string model } ? model : "")
            .Where(model => model.Length > 0).Distinct().ToList();
        if (picked.Count == 0) return;
        Change(settings => settings.Transcription.Gemini.Models = picked);
    }

    /// <summary>Fills the pickers from Google's list and the saved order; a saved model Google no longer lists still shows, marked.</summary>
    private void FillGeminiModels()
    {
        var saved = GeminiTranscript.ModelOrder(runtime.Settings.Transcription.Gemini.Models);
        var options = (geminiOffered ?? []).Concat(saved).Distinct().ToArray();
        for (var i = 0; i < geminiModelPicks.Length; i++)
        {
            var pick = geminiModelPicks[i];
            pick.Items.Clear();
            if (i > 0) pick.Items.Add(new ComboBoxItem { Content = T("— none —", "— нет —"), Tag = "" });
            foreach (var model in options)
            {
                var gone = geminiOffered is not null && !geminiOffered.Contains(model);
                pick.Items.Add(new ComboBoxItem { Content = gone ? model + T(" (not listed now)", " (сейчас нет в списке)") : model, Tag = model });
            }
            var chosen = i < saved.Count ? saved[i] : "";
            pick.SelectedItem = pick.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == chosen);
        }
    }

    public void Detach()
    {
        runtime.SettingsChanged -= OnSettingsChanged;
        runtime.DownloadProgressChanged -= OnDownloadProgress;
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => View.Dispatcher.InvokeAsync(Refresh);

    private Window? Owner => Ui.OwnerOf(View);

    // MARK: building

    private Border TranscriptionBox(FrameworkElement cloudKeyView)
    {
        var cloudRow = Ui.Row(cloud, Ui.Title(T("In the cloud", "В облаке")),
            Ui.Detail(T("Audio is uploaded to the provider’s servers. Better on Russian, and tells apart multiple speakers.",
                "Звук уходит на серверы провайдера. Лучше слышит русский и различает нескольких говорящих.")));

        var providers = new (string Id, string Title, string Detail, string Url)[]
        {
            ("assemblyai", "AssemblyAI", T("$0.23 an hour. No limit on meeting length.", "$0,23 за час. Без ограничения на длину встречи."), "https://www.assemblyai.com/dashboard/signup"),
            ("openai", "OpenAI", T("$0.36 an hour. Same key as summaries.", "$0,36 за час. Тот же ключ, что и для саммари."), "https://platform.openai.com/api-keys"),
            ("elevenlabs", "ElevenLabs", T("Scribe v2. $0.44 an hour for a two-channel call.", "Scribe v2. $0,44 за час разговора с двумя каналами."), "https://elevenlabs.io/app/developers/api-keys"),
            ("gemini", "Gemini", T("Gemini 3.8 Flash. Free tier is slow; Google may use free-tier audio.", "Gemini 3.8 Flash. Бесплатный тариф медленный; Google может использовать звук с него."), "https://aistudio.google.com/apikey"),
        };
        foreach (var (id, title, detail, url) in providers)
        {
            var status = Ui.Status();
            providerStatus[id] = status;
            providerCards[id] = Ui.Card(id, title, detail, status, Ui.Link(T("Get a key", "Получить ключ"), url));
            providerCards[id].GroupName = "provider";
        }
        keyLine.Children.Add(cloudKeyView);
        cloudKeyStatus.Margin = new Thickness(10, 0, 0, 0);
        keyLine.Children.Add(cloudKeyStatus);
        keySaved.Children.Add(keySavedText);
        var replace = Ui.Button(T("Replace key…", "Заменить ключ…"), () => { replacingKey = true; addingKey = false; Refresh(); cloudKey.Focus(); });
        replace.Margin = new Thickness(10, 0, 0, 0);
        keySaved.Children.Add(replace);
        addKey = Ui.Button(T("Add another key…", "Добавить ещё ключ…"), () => { replacingKey = true; addingKey = true; Refresh(); cloudKey.Focus(); });
        addKey.Margin = new Thickness(10, 0, 0, 0);
        addKey.ToolTip = T("When one key has used up its daily quota, Amanu asks with the next.",
            "Когда у ключа кончится дневная квота, Amanu спросит со следующим.");
        keySaved.Children.Add(addKey);
        removeExtraKeys = Ui.Button(T("Remove extra keys", "Удалить лишние ключи"), RemoveExtraGeminiKeys);
        removeExtraKeys.Margin = new Thickness(10, 0, 0, 0);
        keySaved.Children.Add(removeExtraKeys);
        var providerOptions = new StackPanel { Margin = new Thickness(16 + Ui.Indent, 0, 16, 14) };
        providerOptions.Children.Add(Ui.Cards([.. providerCards.Values]));
        providerOptions.Children.Add(keyLine);
        providerOptions.Children.Add(keySaved);
        geminiModels.Children.Add(Ui.Detail(T("Models, asked in this order: when one is busy or out of quota, the next one is asked.",
            "Модели, по порядку: когда одна занята или без квоты, спрашивается следующая.")));
        var picksLine = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        for (var i = 0; i < geminiModelPicks.Length; i++)
        {
            picksLine.Children.Add(new TextBlock { Text = $"{i + 1}.", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(i == 0 ? 0 : 12, 0, 6, 0) });
            picksLine.Children.Add(geminiModelPicks[i]);
        }
        geminiModels.Children.Add(picksLine);
        geminiModelsStatus.Margin = new Thickness(0, 4, 0, 0);
        geminiModels.Children.Add(geminiModelsStatus);
        providerOptions.Children.Add(geminiModels);

        localDetail = Ui.Detail(T("Nothing leaves the computer; local transcripts label speakers as me / them.",
            "С компьютера ничего не уходит; локальные расшифровки помечают спикеров как «я»/«они»."));
        var localRow = Ui.Row(local, Ui.Title(T("On this computer", "На этом компьютере")), localDetail);
        var models = new (string Id, string Title, string Detail)[]
        {
            ("parakeet", "Parakeet v3", T("Fastest · about 740 MB", "Самая быстрая · около 740 МБ")),
            ("parakeet-ultra", "Parakeet Ultra", T("25 languages · about 740 MB", "25 языков · около 740 МБ")),
            ("parakeet-sk", "Parakeet v3 Slovak (KInIT)", T("Slovak fine-tune · local file · takes Slovak meetings by itself",
                "Словацкая дообученная модель · локальный файл · сама берёт словацкие встречи")),
            ("whisper", "Whisper large-v3-turbo", T("Best multilingual accuracy · about 890 MB", "Лучшая точность на разных языках · около 890 МБ")),
            ("gigaam", "GigaAM v3", T("Alternative for Russian · about 270 MB", "Альтернатива для русского · около 270 МБ")),
        };
        var shown = TranscriptionSettings.Shown(models.Select(model => model.Id), runtime.Settings.Transcription.LocalEngine);
        foreach (var (id, title, detail) in models.Where(model => shown.Contains(model.Id)))
        {
            var status = Ui.Status();
            localStatus[id] = status;
            var download = Ui.Button(T("Download…", "Скачать…"), () => _ = DownloadAsync(id));
            download.HorizontalAlignment = HorizontalAlignment.Left;
            localDownload[id] = download;
            localCards[id] = Ui.Card(id, title, detail, status, download);
            localCards[id].GroupName = "local";
        }
        var progress = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        progress.Children.Add(downloadBar);
        downloadStatus.Margin = new Thickness(10, 0, 0, 0);
        progress.Children.Add(downloadStatus);
        var localOptions = new StackPanel { Margin = new Thickness(16 + Ui.Indent, 0, 16, 14) };
        localOptions.Children.Add(Ui.Cards([.. localCards.Values]));
        localOptions.Children.Add(progress);

        var cloudBlock = new StackPanel();
        cloudBlock.Children.Add(cloudRow);
        cloudBlock.Children.Add(providerOptions);
        var localBlock = new StackPanel();
        localBlock.Children.Add(localRow);
        localBlock.Children.Add(localOptions);
        return Ui.Box(cloudBlock, localBlock);
    }

    private static ComboBoxItem EchoItem(string model) => new() { Content = EchoChoices.Title(model), Tag = model };

    /// <summary>
    /// The two echo settings, here rather than in Advanced because on a call heard
    /// through speakers they change more of the transcript than the engine does.
    /// They are separate switches because they are separate steps: one cleans the
    /// mic's sound before the engine hears it, the other drops words afterwards.
    /// </summary>
    private Border EchoBox()
    {
        foreach (var model in EchoChoices.Main) echoModel.Items.Add(EchoItem(model));
        System.Windows.Automation.AutomationProperties.SetName(echoModel, T("Echo removal model", "Модель удаления эха"));
        echoModel.VerticalAlignment = VerticalAlignment.Top;
        return Ui.Box(
            Ui.Row(echoRemoval, Ui.Title(T("Remove the call’s echo from my microphone", "Убирать эхо звонка из моего микрофона")),
                echoDetail, echoModel),
            Ui.Row(echoFilter, Ui.Title(T("Drop echoed speech from the transcript", "Убирать отражённую речь из расшифровки")),
                Ui.Detail(T("After transcribing, removes your lines that only repeat what the other side said. Works on the words, so it also catches echo the first switch left.",
                    "После расшифровки убирает ваши реплики, которые только повторяют сказанное другой стороной. Работает со словами, поэтому ловит и эхо, оставшееся после первого переключателя."))));
    }

    private StackPanel LanguageRow()
    {
        language.Items.Add(new ComboBoxItem { Content = T("Detect automatically", "Определять автоматически"), Tag = "" });
        var menu = MeetingLanguages.Menu;
        for (var index = 0; index < menu.Count; index++)
        {
            if (index == MeetingLanguages.Pinned.Count) language.Items.Add(new Separator());
            language.Items.Add(new ComboBoxItem { Content = MeetingLanguages.Names[menu[index]], Tag = menu[index] });
        }
        System.Windows.Automation.AutomationProperties.SetName(language, T("Meetings are mostly in", "Чаще всего встречи на языке"));
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        var label = Ui.Status(T("Meetings are mostly in", "Чаще всего встречи на языке"));
        label.FontSize = 14;
        label.Margin = new Thickness(0, 0, 12, 0);
        line.Children.Add(label);
        line.Children.Add(language);
        var stack = new StackPanel();
        stack.Children.Add(line);
        languageNote.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(languageNote);
        return stack;
    }

    private StackPanel SummaryChoices(FrameworkElement openAiBaseView, FrameworkElement openAiModelView,
        FrameworkElement ollamaBaseView, FrameworkElement ollamaModelView)
    {
        foreach (var id in new[] { "claude-cli", "codex-cli", "api-key", "ollama" }) summaryStatus[id] = Ui.Status();
        summaryCards["claude-cli"] = Ui.Card("claude-cli", "Claude Code",
            T("On the subscription you’re already signed into. No key.", "По подписке, в которую вы уже вошли. Ключ не нужен."),
            summaryStatus["claude-cli"], CliActions("claude-cli", "claude", "https://claude.com/product/claude-code"));
        summaryCards["codex-cli"] = Ui.Card("codex-cli", "Codex",
            T("Same deal, on your OpenAI subscription.", "То же самое, но по подписке OpenAI."),
            summaryStatus["codex-cli"], CliActions("codex-cli", "codex", "https://developers.openai.com/codex/cli/"));

        keyProvider.Items.Add(new ComboBoxItem { Content = "OpenAI", Tag = "openai-api" });
        keyProvider.Items.Add(new ComboBoxItem { Content = "Anthropic", Tag = "anthropic-api" });
        keyProvider.Items.Add(new ComboBoxItem { Content = "OpenAI-compatible", Tag = "openai-compatible" });
        openAiBaseRow = FieldRow(T("Base URL", "URL сервера"), openAiBaseView);
        openAiOptions.Children.Add(openAiBaseRow);
        summaryKeyLink = Ui.Link(T("Get a key", "Получить ключ"), "https://console.anthropic.com/settings/keys");
        openAiOptions.Children.Add(FieldRow(T("Model", "Модель"), openAiModelView));
        summaryCards["api-key"] = Ui.Card("api-key", T("My own key", "Свой ключ"),
            T("Billed per meeting, needs no CLI.", "Оплата за встречу, без CLI."),
            keyProvider, summaryKeyView, openAiOptions, summaryKeyStatus, summaryKeyLink);

        var ollamaFields = new StackPanel();
        ollamaFields.Children.Add(FieldRow(T("Base URL", "URL сервера"), ollamaBaseView));
        ollamaFields.Children.Add(FieldRow(T("Model", "Модель"), ollamaModelView));
        summaryCards["ollama"] = Ui.Card("ollama", "Ollama",
            T("Local by default. A remote URL sends the transcript there.", "По умолчанию локально. Удалённый URL получит расшифровку."),
            ollamaFields, summaryStatus["ollama"], Ui.Link(T("Install Ollama", "Установить Ollama"), "https://ollama.com/download/windows"));

        foreach (var card in summaryCards.Values) card.GroupName = "summary";
        var disclosure = Ui.Detail(T("Claude, Codex and API models receive meeting content. Ollama stays on this computer only with a localhost URL.",
            "Claude, Codex и API-модели получают данные встречи. Ollama остаётся на этом компьютере только с адресом localhost."));
        return Ui.Group(Ui.CardGap,
            summaryAuto,
            Ui.Cards(summaryCards["claude-cli"], summaryCards["codex-cli"], summaryCards["api-key"]),
            summaryCards["ollama"],
            disclosure);
    }

    private static Grid FieldRow(string label, FrameworkElement field)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var text = Ui.Status(label);
        grid.Children.Add(text);
        Grid.SetColumn(field, 1);
        grid.Children.Add(field);
        return grid;
    }

    // MARK: actions

    private void Wire()
    {
        launch.Click += (_, _) => Change(settings => settings.StartAtLogin = launch.IsChecked == true);
        cloud.Click += (_, _) => ChangeTranscription(choice => choice with { Cloud = cloud.IsChecked == true });
        local.Click += (_, _) =>
        {
            ChangeTranscription(choice => choice with { Local = local.IsChecked == true });
            var model = runtime.Settings.Transcription.LocalEngine;
            if (local.IsChecked == true && !runtime.IsLocalModelReady(model)) _ = DownloadAsync(model);
        };
        foreach (var (id, card) in providerCards) card.Click += (_, _) => ProviderPicked(id);
        foreach (var (id, card) in localCards)
            card.Click += (_, _) => ChangeTranscription(choice => choice with { LocalEngine = id });
        cloudKey.KeyDown += (_, args) => { if (args.Key == Key.Enter) _ = SaveCloudKeyAsync(); };
        cloudKey.LostKeyboardFocus += (_, _) => _ = SaveCloudKeyAsync();
        foreach (var pick in geminiModelPicks) pick.SelectionChanged += (_, _) => GeminiModelsPicked();
        language.SelectionChanged += (_, _) =>
        {
            if (refreshing || language.SelectedItem is not ComboBoxItem { Tag: string code }) return;
            Set("transcription.language", code.Length == 0 ? null : JsonValue.Create(code));
        };
        live.Click += (_, _) => Change(settings => settings.LiveTranscription.Enabled = live.IsChecked == true);
        keepAudio.Click += (_, _) => Change(settings => settings.KeepAudio = keepAudio.IsChecked == true);
        echoRemoval.Click += (_, _) => Change(settings => settings.OfflineEchoCancellation = echoRemoval.IsChecked == true);
        echoFilter.Click += (_, _) => Change(settings => settings.TranscriptEchoFilter = echoFilter.IsChecked == true);
        echoModel.SelectionChanged += (_, _) =>
        {
            if (refreshing || echoModel.SelectedItem is not ComboBoxItem { Tag: string model }) return;
            Change(settings => settings.EchoModel = model);
        };

        summaries.Click += (_, _) => Change(settings => settings.Summary.Enabled = summaries.IsChecked == true);
        foreach (var (id, card) in summaryCards)
            card.Click += (_, _) => Change(settings => settings.Summary.Backend = id == "api-key" ? SelectedKeyBackend : id);
        keyProvider.SelectionChanged += (_, _) =>
        {
            if (refreshing) return;
            summaryKey.Clear();
            var selected = SelectedKeyBackend;
            var compatible = keyProvider.SelectedIndex == 2;
            var ownKey = summaryCards["api-key"].IsChecked == true;
            Change(settings =>
            {
                if (selected == "openai-api") settings.Summary.OpenAiCompatible = compatible;
                if (ownKey) settings.Summary.Backend = selected;
            });
        };
        summaryKey.KeyDown += (_, args) => { if (args.Key == Key.Enter) _ = SaveSummaryKeyAsync(); };
        summaryKey.LostKeyboardFocus += (_, _) => _ = SaveSummaryKeyAsync();
        CommitOnLeave(openAiBaseUrl, "summary.openai_base_url", server: true);
        CommitOnLeave(openAiModel, "summary.openai_model");
        CommitOnLeave(ollamaBaseUrl, "summary.ollama_base_url", server: true);
        CommitOnLeave(ollamaModel, "summary.ollama_model");

        tray.Click += (_, _) => Change(settings => settings.TrayIcon = tray.IsChecked == true);
        taskbar.Click += (_, _) => Change(settings => settings.TaskbarIcon = taskbar.IsChecked == true);
        autoRecord.Click += (_, _) => Change(settings => settings.AutoRecord.Enabled = autoRecord.IsChecked == true);
        analytics.Click += (_, _) => Change(settings => settings.Analytics = analytics.IsChecked == true);
    }

    private string SelectedKeyBackend => keyProvider.SelectedIndex == 1 ? "anthropic-api" : "openai-api";

    private void Change(Action<AppSettings> change)
    {
        if (!Ui.TryUpdate(Owner, () => runtime.Update(change))) Refresh();
    }

    private void Set(string path, JsonNode? value)
    {
        if (!Ui.TryUpdate(Owner, () => runtime.SetValue(path, value))) Refresh();
    }

    private void ChangeTranscription(Func<SetupChoice, SetupChoice> change) => Change(settings =>
    {
        var transcription = settings.Transcription;
        change(SetupChoice.Read(transcription.Enabled, transcription.Engine, transcription.Cloud, transcription.LocalEngine))
            .ApplyTo(transcription);
    });

    /// <summary>
    /// A provider with a key is taken up at once. One without a key opens the key
    /// field and leaves the provider in force alone until a key arrives, so a
    /// curious click cannot cost the next meeting its transcript.
    /// </summary>
    private void ProviderPicked(string id)
    {
        var current = runtime.Settings.Transcription.Cloud;
        if (HasKey(id) || !HasKey(current))
        {
            pendingProvider = null;
            ChangeTranscription(choice => choice with { Provider = id });
        }
        else
        {
            pendingProvider = id;
            Refresh();
            cloudKey.Focus();
        }
    }

    private bool HasKey(string name) => !string.IsNullOrWhiteSpace(runtime.GetSecret(name));

    /// <summary>The first empty slot for one more Gemini key, or null when all of them are used.</summary>
    private UIElement LiveEngineCards()
    {
        liveCards["local"] = Ui.Card("local", T("On this PC", "На этом ПК"),
            T("A separate local model, about 750 MB to download. Nothing is sent to the cloud.",
              "Отдельная локальная модель, около 750 МБ для скачивания. Звук не уходит в облако."));
        liveCards["gemini"] = Ui.Card("gemini", "Gemini Live",
            T("Sends the audio to Google while you talk, with your Gemini key. It knows you from the others, but not one caller from another.",
              "Отправляет звук в Google по ходу встречи по вашему ключу Gemini. Отличает вас от остальных, но не собеседников друг от друга."),
            liveGeminiStatus);
        foreach (var (id, card) in liveCards)
        {
            card.GroupName = "live-engine";
            card.Click += (_, _) => Change(settings => settings.LiveTranscription.Engine = id);
        }
        return Ui.Cards([.. liveCards.Values]);
    }

    private string? FreeGeminiSlot => SecretNames.GeminiExtras.FirstOrDefault(slot => !HasKey(slot));

    /// <summary>Keeps the first Gemini key and deletes the others; the first is replaced, not removed, with Replace key.</summary>
    private void RemoveExtraGeminiKeys()
    {
        try
        {
            foreach (var slot in SecretNames.GeminiExtras.Where(HasKey)) runtime.SetSecret(slot, null);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            cloudKeyStatus.Text = T("couldn’t remove the keys: ", "не удалось удалить ключи: ") + exception.Message;
        }
        Refresh();
    }

    private string ShownProvider => pendingProvider ?? runtime.Settings.Transcription.Cloud;

    private async Task SaveCloudKeyAsync()
    {
        var key = cloudKey.Password.Trim();
        if (key.Length == 0) return;
        var provider = ShownProvider;
        var slot = provider;
        if (addingKey && provider == SecretNames.Gemini)
        {
            if (SecretNames.GeminiKeys(runtime.GetSecret).Contains(key))
            {
                cloudKeyStatus.Text = T("this key is already saved", "этот ключ уже сохранён");
                cloudKeyStatus.SetResourceReference(TextBlock.ForegroundProperty, Ui.Caution);
                return;
            }
            slot = FreeGeminiSlot ?? provider;
        }
        var saved = await CheckAndSaveAsync(slot, key, cloudKeyStatus, provider);
        if (!saved) return;
        cloudKey.Clear();
        replacingKey = false;
        addingKey = false;
        if (provider == SecretNames.Gemini && geminiOffered is null) _ = LoadGeminiModelsAsync();
        if (pendingProvider == provider)
        {
            pendingProvider = null;
            ChangeTranscription(choice => choice with { Provider = provider });
        }
        Refresh();
    }

    private string SummaryKeySlot => SelectedKeyBackend == "anthropic-api" ? SecretNames.Anthropic
        : keyProvider.SelectedIndex == 2 ? SecretNames.OpenAiCompatible : SecretNames.OpenAi;

    private async Task SaveSummaryKeyAsync()
    {
        var key = summaryKey.Password.Trim();
        if (key.Length == 0) return;
        var slot = SummaryKeySlot;
        bool saved;
        if (slot == SecretNames.OpenAiCompatible)
        {
            // A compatible server has no one place to check a key against.
            runtime.SetSecret(slot, key);
            summaryKeyStatus.Text = T("saved", "сохранён");
            saved = true;
        }
        else saved = await CheckAndSaveAsync(slot, key, summaryKeyStatus);
        if (saved) summaryKey.Clear();
        Refresh();
    }

    /// <param name="checkAs">The service the key is checked against, when the slot is not named after it ("gemini-2").</param>
    private async Task<bool> CheckAndSaveAsync(string slot, string key, TextBlock status, string? checkAs = null)
    {
        status.Text = T("checking…", "проверяю…");
        status.SetResourceReference(TextBlock.ForegroundProperty, Ui.Secondary);
        var (verdict, message) = await KeyCheck.CheckAsync(runtime.Http, checkAs ?? slot, key, CancellationToken.None);
        status.Text = message;
        if (verdict == KeyVerdict.Refused)
        {
            status.SetResourceReference(TextBlock.ForegroundProperty, Ui.Critical);
            return false;
        }
        try
        {
            runtime.SetSecret(slot, key);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            status.Text = T("couldn’t save the key: ", "не удалось сохранить ключ: ") + exception.Message;
            status.SetResourceReference(TextBlock.ForegroundProperty, Ui.Critical);
            return false;
        }
        status.SetResourceReference(TextBlock.ForegroundProperty, verdict == KeyVerdict.Works ? Ui.Good : Ui.Secondary);
        return true;
    }

    /// <summary>Said wherever a server address is typed: here and in Advanced.</summary>
    internal static void RefuseServer(Window? owner) =>
        Ui.ShowError(owner, T("This address can’t be used", "Этот адрес не подходит"),
            T("Anything not on this computer must be reached over https, because it will see the meeting.",
              "Всё, что не на этом компьютере, должно быть по https: этот сервер увидит содержимое встречи."));

    private void CommitOnLeave(TextBox box, string path, bool server = false)
    {
        void Commit()
        {
            if (refreshing) return;
            var text = box.Text.Trim();
            var value = runtime.GetValue(path);
            // The field shows nothing when the value is the default; leaving it so changes nothing.
            var stored = value is null || JsonNode.DeepEquals(value, runtime.DefaultFor(path)) ? "" : value.ToString();
            if (text == stored) return;
            if (server && text.Length > 0 && !KeyRouting.AcceptableServer(text))
            {
                RefuseServer(Owner);
                box.Text = stored;
                return;
            }
            Set(path, text.Length == 0 ? null : JsonValue.Create(text));
        }
        box.LostKeyboardFocus += (_, _) => Commit();
        box.KeyDown += (_, args) => { if (args.Key == Key.Enter) Commit(); };
    }

    private void ChooseFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = T("Where recordings go", "Куда складывать записи"),
            InitialDirectory = runtime.Settings.RecordingsDirectory,
        };
        if (dialog.ShowDialog(Owner) != true) return;
        Change(settings => settings.RecordingsDirectory = dialog.FolderName);
        // A recording running now finishes in the folder it started in, and that is
        // worth saying before somebody goes looking for it in the new one.
        folderDetail.Text = runtime.State.IsRecording
            ? T("The recording in progress stays in the old folder; the next one goes here.",
                "Идущая запись останется в старой папке, следующая ляжет сюда.")
            : FolderAdvice;
    }

    private static string FolderAdvice => T("Outside Documents, so OneDrive doesn’t copy meetings anywhere by itself.",
        "Вне «Документов» — OneDrive не унесёт встречи в облако сам.");

    private async Task DownloadAsync(string model)
    {
        downloadErrors.Remove(model);
        downloadBar.Visibility = Visibility.Visible;
        downloadBar.Value = 0;
        downloadStatus.Text = T("preparing download…", "готовлюсь скачивать…");
        localDownload[model].IsEnabled = false;
        try
        {
            await runtime.EnsureLocalModelAsync(model);
            downloadStatus.Text = "";
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or TaskCanceledException)
        {
            downloadErrors[model] = T("download failed: ", "не удалось скачать: ") + exception.Message;
            downloadStatus.Text = downloadErrors[model];
        }
        finally
        {
            downloadBar.Visibility = Visibility.Collapsed;
            Refresh();
        }
    }

    private void OnDownloadProgress(object? sender, DownloadProgress progress) => View.Dispatcher.InvokeAsync(() =>
    {
        downloadBar.Visibility = Visibility.Visible;
        downloadBar.Value = progress.Percentage;
        var name = EngineResolver.DisplayName(progress.Item.Replace("Model ", "", StringComparison.Ordinal));
        downloadStatus.Text = $"{name}: {Ui.Megabytes(progress.Received)} / {Ui.Megabytes(progress.Total)}";
    });

    /// <summary>
    /// What a CLI card offers next: installing it while it is missing, signing in
    /// once it is here without an account — "not installed" was the wrong thing
    /// to say to someone whose claude only needed a sign-in — and nothing once it
    /// answers.
    /// </summary>
    private StackPanel CliActions(string id, string tool, string installUrl)
    {
        var install = Ui.Link(T("Install it", "Установить"), installUrl);
        var signIn = Ui.Button(T("Sign in…", "Войти…"), () => _ = SignInAsync(id, tool));
        signIn.HorizontalAlignment = HorizontalAlignment.Left;
        signIn.Visibility = Visibility.Collapsed;
        cliActions[id] = (install, signIn);
        var panel = new StackPanel();
        panel.Children.Add(install);
        panel.Children.Add(signIn);
        return panel;
    }

    private async Task SignInAsync(string id, string tool)
    {
        var signIn = cliActions[id].SignIn;
        signIn.IsEnabled = false;
        summaryStatus[id].Text = T("finish signing in in the browser…", "завершите вход в браузере…");
        try
        {
            await CliProbe.SignInAsync(tool);
            await ShowToolAsync(id, tool);
        }
        finally
        {
            signIn.IsEnabled = true;
        }
    }

    private async Task ShowToolAsync(string id, string tool)
    {
        var status = await CliProbe.ProbeAsync(tool);
        summaryStatus[id].Text = status.Text;
        var (install, signIn) = cliActions[id];
        install.Visibility = status.State == CliState.Missing ? Visibility.Visible : Visibility.Collapsed;
        signIn.Visibility = status.State == CliState.SignedOut ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task DetectToolsAsync()
    {
        var claude = ShowToolAsync("claude-cli", "claude");
        var codex = ShowToolAsync("codex-cli", "codex");
        await claude;
        await codex;
        summaryStatus["ollama"].Text = await OllamaStatusAsync();
    }

    private async Task<string> OllamaStatusAsync()
    {
        var url = runtime.Settings.Summary.OllamaBaseUrl.TrimEnd('/');
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var response = await runtime.Http.GetAsync(url + "/api/tags", timeout.Token);
            var remote = Uri.TryCreate(url, UriKind.Absolute, out var uri) && !KeyRouting.IsLocal(uri);
            return T("running", "работает") + (remote ? T(" · remote", " · удалённо") : "");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return T("not running here", "здесь не запущена");
        }
    }

    // MARK: refresh

    /// <summary>Everything redrawn from the settings, the keys and the disk — never from what the controls last said.</summary>
    public void Refresh()
    {
        refreshing = true;
        try
        {
            var settings = runtime.Settings;
            var problems = runtime.ConfigProblems;
            configProblem.Visibility = showsConfigProblems && problems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            configProblem.Text = string.Join(Environment.NewLine, problems.Select(problem => problem.Explanation));

            launch.IsChecked = settings.StartAtLogin;
            var mic = MicrophoneAccess.Read();
            micStatus.Text = mic switch
            {
                MicrophoneAccess.State.Allowed => T("allowed", "разрешено"),
                MicrophoneAccess.State.DeniedForDesktopApps => T("off for desktop apps", "выключено для классических приложений"),
                MicrophoneAccess.State.DeniedForEveryone => T("off", "выключено"),
                _ => "",
            };
            micStatus.SetResourceReference(TextBlock.ForegroundProperty, mic is MicrophoneAccess.State.Allowed or MicrophoneAccess.State.Unknown ? Ui.Good : Ui.Critical);
            micSettings.Visibility = mic is MicrophoneAccess.State.Allowed ? Visibility.Collapsed : Visibility.Visible;

            var choice = SetupChoice.Read(settings.Transcription.Enabled, settings.Transcription.Engine, settings.Transcription.Cloud, settings.Transcription.LocalEngine);
            cloud.IsChecked = choice.Cloud;
            local.IsChecked = choice.Local;
            local.IsEnabled = runtime.LocalRuntimePresent;
            localDetail.Text = runtime.LocalRuntimePresent
                ? T("Nothing leaves the computer; local transcripts label speakers as me / them.", "С компьютера ничего не уходит; локальные расшифровки помечают спикеров как «я»/«они».")
                : T("This build of Amanu has no local transcription engine.", "В этой сборке Amanu нет локального движка расшифровки.");
            var shown = ShownProvider;
            foreach (var (id, card) in providerCards)
            {
                card.IsChecked = id == shown;
                providerStatus[id].Text = HasKey(id) ? T("key saved", "ключ сохранён") : T("no key yet", "ключа ещё нет");
                providerStatus[id].SetResourceReference(TextBlock.ForegroundProperty,
                    !HasKey(id) && id == shown && choice.Cloud ? Ui.Caution : HasKey(id) ? Ui.Good : Ui.Secondary);
            }
            var shownHasKey = HasKey(shown);
            keyLine.Visibility = !shownHasKey || replacingKey ? Visibility.Visible : Visibility.Collapsed;
            keySaved.Visibility = keyLine.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            var geminiKeys = shown == SecretNames.Gemini ? SecretNames.GeminiKeys(runtime.GetSecret).Count : 0;
            keySavedText.Text = geminiKeys > 1
                ? T($"{geminiKeys} Gemini keys are kept in Windows Credential Manager; when one runs out for the day, the next is used.",
                    $"{geminiKeys} ключа Gemini хранятся в диспетчере учётных данных Windows; когда у одного кончится дневная квота, берётся следующий.")
                : T($"The {EngineResolver.DisplayName(shown)} key is kept in Windows Credential Manager.",
                    $"Ключ {EngineResolver.DisplayName(shown)} хранится в диспетчере учётных данных Windows.");
            addKey.Visibility = shown == SecretNames.Gemini && FreeGeminiSlot is not null ? Visibility.Visible : Visibility.Collapsed;
            removeExtraKeys.Visibility = geminiKeys > 1 ? Visibility.Visible : Visibility.Collapsed;
            geminiModels.Visibility = shown == SecretNames.Gemini && geminiKeys > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (geminiModels.Visibility == Visibility.Visible) FillGeminiModels();
            if (pendingProvider is not null && cloudKeyStatus.Text.Length == 0)
                cloudKeyStatus.Text = T($"paste a key to switch to {EngineResolver.DisplayName(pendingProvider)}",
                    $"вставьте ключ, чтобы перейти на {EngineResolver.DisplayName(pendingProvider)}");

            foreach (var (id, card) in localCards)
            {
                card.IsChecked = id == choice.LocalEngine;
                var bytes = runtime.LocalModelBytes(id);
                var ready = runtime.IsLocalModelReady(id);
                // A model with no public file (Parakeet Slovak) is copied in by hand, so it gets no button.
                var downloadable = ModelCatalog.Models[id].Url is not null;
                localStatus[id].Text = ready && bytes is { } size ? (downloadable ? T("downloaded · ", "скачана · ") : T("installed · ", "установлена · ")) + Ui.Megabytes(size)
                    : downloadErrors.GetValueOrDefault(id) ?? (!runtime.LocalRuntimePresent ? T("unavailable", "недоступна")
                        : downloadable ? "" : T("not installed: run Install-SlovakModel.cmd from the setup guide", "не установлена: запустите Install-SlovakModel.cmd из инструкции"));
                localStatus[id].SetResourceReference(TextBlock.ForegroundProperty, ready ? Ui.Good : downloadErrors.ContainsKey(id) ? Ui.Critical : Ui.Secondary);
                localDownload[id].Visibility = ready || !downloadable || !runtime.LocalRuntimePresent ? Visibility.Collapsed : Visibility.Visible;
                localDownload[id].IsEnabled = downloadBar.Visibility != Visibility.Visible;
            }

            echoRemoval.IsChecked = settings.OfflineEchoCancellation;
            echoFilter.IsChecked = settings.TranscriptEchoFilter;
            echoModel.IsEnabled = settings.OfflineEchoCancellation;
            var echo = AppSettings.EchoModels.Contains(settings.EchoModel) ? settings.EchoModel : runtime.DefaultFor("echo_model")?.ToString();
            // A model that only config.json can choose is listed while it is the one in use.
            var offered = EchoChoices.Offered(echo);
            foreach (var model in offered.Except(echoModel.Items.OfType<ComboBoxItem>().Select(item => (string)item.Tag)).ToArray())
                echoModel.Items.Add(EchoItem(model));
            echoModel.SelectedItem = echoModel.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == echo);
            foreach (var item in echoModel.Items.OfType<ComboBoxItem>().Where(item => !offered.Contains((string)item.Tag)).ToArray())
                echoModel.Items.Remove(item);
            echoDetail.Text = T("On a call heard through speakers, cleans the other side’s voice out of a copy of your mic before transcribing. The recording itself is not changed.",
                    "На звонке через колонки убирает голос другой стороны из копии вашего микрофона перед расшифровкой. Сама запись не меняется.")
                + (settings.OfflineEchoCancellation && echo is not null ? " " + EchoChoices.Describe(echo) : "");

            var code = settings.Transcription.Language ?? "";
            language.SelectedItem = language.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == code)
                ?? AddLanguage(code);
            var expected = MeetingLanguages.Expected(settings.Transcription.Language);
            languageNote.Text = expected.Count switch
            {
                0 => T("The engines detect the language from the audio, whatever it is. With Parakeet Slovak downloaded, a local model first hears about 90 s of each track; a Slovak meeting then goes to Parakeet Slovak, any other to the chosen model. The best choice for Parakeet.",
                       "Движки определяют язык по звуку, какой бы он ни был. Если скачана Parakeet Slovak, локальная модель сначала слушает около 90 с каждой дорожки; словацкая встреча затем идёт в Parakeet Slovak, любая другая — в выбранную модель. Лучший выбор для Parakeet."),
                1 => T("Only English is expected, so every engine is told so outright. Parakeet takes it only as a hint about the alphabet.",
                       "Ожидается только английский, и движки получают его напрямую. Parakeet берёт его лишь как подсказку об алфавите."),
                _ => T($"{MeetingLanguages.Names[expected[0]]} and English are expected. Only AssemblyAI and Gemini are told so; Parakeet, Whisper, GigaAM and OpenAI get no language and detect it themselves.",
                       $"Ожидаются {MeetingLanguages.Names[expected[0]]} и английский. Это сообщается только AssemblyAI и Gemini; Parakeet, Whisper, GigaAM и OpenAI язык не получают и определяют его сами."),
            };
            // Slovak is the one language that also changes the local model, and it does so with no check.
            if (expected.Count > 1 && expected[0] == "sk" && runtime.IsLocalModelReady(SlovakRouting.Engine))
                languageNote.Text += " " + T("Parakeet Slovak transcribes every meeting, an English one too, with no check. If some meetings are in English, choose Detect automatically.",
                    "Parakeet Slovak расшифровывает каждую встречу, и английскую тоже, без проверки. Если часть встреч на английском, выберите «Определять автоматически».");
            live.IsChecked = settings.LiveTranscription.Enabled;
            live.IsEnabled = choice.Enabled;
            var liveReady = runtime.IsLocalModelReady("nemotron-live");
            liveModelStatus.Text = liveReady ? T("live model downloaded", "модель лайва скачана")
                : downloadErrors.GetValueOrDefault("nemotron-live") ?? T("live model not downloaded", "модель лайва не скачана");
            localDownload["nemotron-live"].Visibility = liveReady ? Visibility.Collapsed : Visibility.Visible;
            localDownload["nemotron-live"].IsEnabled = !runtime.IsLocalModelDownloading("nemotron-live");
            var geminiLive = settings.LiveTranscription.Engine == "gemini";
            foreach (var (id, card) in liveCards)
            {
                card.IsChecked = settings.LiveTranscription.Engine == id;
                card.IsEnabled = choice.Enabled;
            }
            if (liveModelRow is not null) liveModelRow.Visibility = geminiLive ? Visibility.Collapsed : Visibility.Visible;
            var liveKeys = SecretNames.GeminiKeys(runtime.GetSecret).Count;
            liveGeminiStatus.Text = liveKeys switch
            {
                0 => T("needs a Gemini key: add one under Transcription", "нужен ключ Gemini: добавьте его в разделе «Расшифровка»"),
                1 => T("uses your Gemini key", "использует ваш ключ Gemini"),
                _ => T($"uses your {liveKeys} Gemini keys in turn", $"использует ваши ключи Gemini по очереди ({liveKeys})"),
            };

            folderPath.Text = settings.RecordingsDirectory;
            keepAudio.IsChecked = settings.KeepAudio;

            summaries.IsChecked = settings.Summary.Enabled;
            var backend = settings.Summary.Backend;
            var chosen = backend is "anthropic-api" or "openai-api" ? "api-key" : backend;
            foreach (var (id, item) in summaryCards)
            {
                item.IsChecked = id == chosen;
                item.IsEnabled = settings.Summary.Enabled;
            }
            // "auto" is no card: it is the whole row, in order. Said, so that no
            // card being picked does not read as summaries going nowhere.
            summaryAuto.Text = backend switch
            {
                "auto" => T("No card chosen: the first that works of Claude Code, an Anthropic key, Codex, an OpenAI key and Ollama writes the summary. Pick a card to keep to one.",
                    "Карточка не выбрана: саммари пишет первое, что работает, из Claude Code, ключа Anthropic, Codex, ключа OpenAI и Ollama. Выберите карточку, чтобы держаться одного."),
                "none" => T("Summaries are skipped (backend none in Advanced).", "Саммари пропускаются (в «Дополнительно» выбрано none)."),
                _ => "",
            };
            summaryAuto.Visibility = summaryAuto.Text.Length > 0 && settings.Summary.Enabled ? Visibility.Visible : Visibility.Collapsed;
            if (backend is "anthropic-api" or "openai-api")
                keyProvider.SelectedIndex = backend == "anthropic-api" ? 1 : settings.Summary.UsesCompatibleOpenAi ? 2 : 0;
            else keyProvider.SelectedIndex = keyProvider.SelectedIndex < 0 ? 1 : keyProvider.SelectedIndex;
            var openAi = SelectedKeyBackend == "openai-api";
            openAiOptions.Visibility = openAi ? Visibility.Visible : Visibility.Collapsed;
            if (openAiBaseRow is not null) openAiBaseRow.Visibility = keyProvider.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            if (summaryKeyLink is not null)
            {
                summaryKeyLink.Visibility = keyProvider.SelectedIndex == 2 ? Visibility.Collapsed : Visibility.Visible;
                if (summaryKeyLink.Inlines.OfType<System.Windows.Documents.Hyperlink>().FirstOrDefault() is { } keyLink)
                    keyLink.NavigateUri = new Uri(openAi ? "https://platform.openai.com/api-keys" : "https://console.anthropic.com/settings/keys");
            }
            summaryKeyStatus.Text = HasKey(SummaryKeySlot) ? T("key saved", "ключ сохранён") : T("no key yet", "ключа ещё нет");
            summaryKeyStatus.SetResourceReference(TextBlock.ForegroundProperty, HasKey(SummaryKeySlot) ? Ui.Good : Ui.Secondary);
            if (!openAiBaseUrl.IsKeyboardFocused) openAiBaseUrl.Text = settings.Summary.OpenAiBaseUrl == new SummarySettings().OpenAiBaseUrl ? "" : settings.Summary.OpenAiBaseUrl;
            if (!openAiModel.IsKeyboardFocused) openAiModel.Text = settings.Summary.OpenAiModel == new SummarySettings().OpenAiModel ? "" : settings.Summary.OpenAiModel;
            if (!ollamaBaseUrl.IsKeyboardFocused) ollamaBaseUrl.Text = settings.Summary.OllamaBaseUrl == new SummarySettings().OllamaBaseUrl ? "" : settings.Summary.OllamaBaseUrl;
            if (!ollamaModel.IsKeyboardFocused) ollamaModel.Text = settings.Summary.OllamaModel == new SummarySettings().OllamaModel ? "" : settings.Summary.OllamaModel;

            tray.IsChecked = settings.TrayIcon;
            taskbar.IsChecked = settings.TaskbarIcon;
            noIconsNote.Text = settings.TrayIcon || settings.TaskbarIcon ? ""
                : T("Amanu keeps recording with no icon anywhere. To bring the window back, open Amanu again from the Start menu.",
                    "Amanu продолжит записывать, но её нигде не будет видно. Чтобы вернуть окно, откройте Amanu ещё раз из меню «Пуск».");
            noIconsNote.Visibility = noIconsNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            autoRecord.IsChecked = settings.AutoRecord.Enabled;
            autoRecordDetail.Text = T($"And stop when it lets go. A call shorter than {settings.AutoRecord.MinimumDurationSeconds} seconds is thrown away.",
                $"Звонки короче {settings.AutoRecord.MinimumDurationSeconds} секунд игнорируются.");
            analytics.IsChecked = settings.Analytics;
        }
        finally
        {
            refreshing = false;
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private ComboBoxItem AddLanguage(string code)
    {
        var item = new ComboBoxItem { Content = code, Tag = code };
        language.Items.Add(item);
        return item;
    }

    /// <summary>What still stands between this computer and a transcribed, summarized meeting.</summary>
    public IReadOnlyList<string> Outstanding()
    {
        var settings = runtime.Settings;
        var left = new List<string>();
        if (MicrophoneAccess.Read() is MicrophoneAccess.State.DeniedForDesktopApps or MicrophoneAccess.State.DeniedForEveryone)
            left.Add(T("the microphone", "микрофон"));
        if (settings.Transcription.Enabled)
        {
            var plan = EngineResolver.Plan(settings.Transcription.Engine, settings.Transcription.Cloud, settings.Transcription.LocalEngine,
                HasKey, runtime.IsLocalModelReady);
            if (!plan.Usable) left.Add(T("a transcription key or model", "ключ или модель для расшифровки"));
        }
        if (settings.Summary.Enabled && settings.Summary.Backend != "none" && runtime.LanguageModels.For(EgressPurpose.Summary).Count == 0)
            left.Add(T("a model for summaries", "модель для саммари"));
        return left;
    }
}
