using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using Amanu.Core.Processing;
using Amanu.Core.Recording;
using Amanu.Core.Sessions;
using static Amanu.Core.Localization.Localized;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace Amanu.App;

/// <summary>
/// The main window: am I being recorded, is it hearing both sides, and what
/// became of the last meetings. It has the tray menu's controls. Closing it hides
/// it: the recorder keeps running, and the tray icon or opening Amanu again
/// brings it back.
/// </summary>
/// <remarks>
/// It draws its own title bar, so the glass runs to the top edge. Narrow, it is
/// one column with the recent meetings below; pulled wide, they move beside the
/// recorder. The live transcript has a window of its own, <see cref="CaptionWindow"/>.
/// </remarks>
internal sealed class StatusWindow : Window
{
    private const double TwoColumns = 720;
    private const double RecorderWidth = 372;
    private const int RecentInOneColumn = 4;
    private const int RecentInTwoColumns = 12;

    private readonly AmanuRuntime runtime;
    private readonly CaptionWindow captions;
    private readonly Func<RecordingState> recording;
    private readonly Ellipse dot = new() { Width = 8, Height = 8, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock state = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock time = new() { FontSize = 46, FontWeight = FontWeights.Light, HorizontalAlignment = HorizontalAlignment.Center, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI Light, Segoe UI") };
    private readonly SoundWave wave = new() { Height = 56 };
    private readonly TextBlock decision = Ui.Status();
    private readonly TextBlock processingLine = Ui.Status();
    private readonly System.Windows.Controls.ProgressBar processingBar = Ui.ProcessingBar();
    private readonly ProcessingDetails processingDetails = new();
    private readonly Border processingCard;
    private readonly TextBlock problemLine = Ui.Status("", Ui.Caution);
    private readonly Button record;
    private readonly Button pause;
    private readonly CheckBox autoRecord = Ui.Switch(T("Record meetings automatically", "Записывать встречи автоматически"));
    private readonly CheckBox live = Ui.Switch(T("Live captions", "Субтитры на лету"));
    private readonly TextBlock liveStatus = Ui.Detail("");
    private readonly TextBlock liveReveal = new() { FontSize = 12, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Run liveRevealText = new();
    private readonly StackPanel recorder = new();
    private readonly StackPanel recent = new();
    private readonly Border recentCard;
    private readonly Grid columns = new() { Margin = new Thickness(16, 4, 16, 16) };
    private readonly Grid root = new();
    private readonly Button maximize;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer frames = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer processingFade = new() { Interval = TimeSpan.FromSeconds(8) };
    private IReadOnlyList<SessionListItem> sessions = [];
    private bool? wide;
    private bool operationPending;
    private bool loadingRecent;
    private bool recentStale;
    private bool allowClose;

    /// <param name="recording">What the recorder is doing; given only to draw the window for a picture without one.</param>
    public StatusWindow(AmanuRuntime runtime, CaptionWindow captions, Func<RecordingState>? recording = null)
    {
        this.recording = recording ?? (() => runtime.State);
        this.runtime = runtime;
        this.captions = captions;
        Title = "Amanu";
#if DEBUG
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AMANU_TEST_DATA")))
            Title = "Amanu — Live transcript test";
#endif
        MinWidth = 360;
        MinHeight = 420;
        Ui.FitToWorkArea(this, 408, 760);
        // It can be pulled wide or maximized; only its first size is held to the work area.
        MaxHeight = double.PositiveInfinity;
        Icon = App.WindowIcon;
        AllowDrop = true;
        Look.Dress(this);
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 44,
            ResizeBorderThickness = new Thickness(6),
            // One line of the system frame keeps the window's shadow.
            GlassFrameThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        record = Look.Icon("\uE720", T("Start recording", "Начать запись"), () => _ = ToggleRecordingAsync(), "OrbButton");
        pause = Look.Icon("\uE769", T("Pause", "Пауза"), () => _ = TogglePauseAsync(), "RoundButton");
        maximize = Look.Icon("\uE922", T("Maximize", "Развернуть"), () =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);

        problemLine.Margin = new Thickness(4, 0, 4, 10);
        recorder.Children.Add(problemLine);
        recorder.Children.Add(Look.Card(Recorder(), new Thickness(18, 14, 18, 16)));

        var processing = new StackPanel();
        processing.Children.Add(processingLine);
        processingBar.Margin = new Thickness(0, 8, 0, 2);
        processing.Children.Add(processingBar);
        processing.Children.Add(processingDetails.View);
        processingCard = Look.Card(processing, new Thickness(16, 12, 16, 12));
        processingCard.Margin = new Thickness(0, 10, 0, 0);
        processingCard.Visibility = Visibility.Collapsed;
        recorder.Children.Add(processingCard);

        var switches = new StackPanel();
        switches.Children.Add(Ui.Row(null, Ui.Title(T("Record meetings automatically", "Записывать встречи автоматически")), null, autoRecord));
        switches.Children.Add(new Border { Height = 1, Margin = new Thickness(16, 0, 16, 0) }.Brush(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush"));
        var captionRow = Ui.Row(null, Ui.Title(T("Live captions", "Субтитры на лету")), liveStatus, live);
        var reveal = new Hyperlink(liveRevealText);
        reveal.Click += (_, _) => { captions.Reopen(); Refresh(); };
        liveReveal.Inlines.Add(reveal);
        ((StackPanel)liveStatus.Parent).Children.Add(liveReveal);
        switches.Children.Add(captionRow);
        var switchCard = Look.Card(switches, new Thickness(0, 2, 0, 2));
        switchCard.Margin = new Thickness(0, 10, 0, 0);
        recorder.Children.Add(switchCard);

        var actions = new UniformGrid { Rows = 1, Margin = new Thickness(-4, 10, -4, 0) };
        actions.Children.Add(Tile("\uE8E5", T("Import", "Импорт"), T("Import a recording. You can also drop a file here.", "Импортировать запись. Файл можно и перетащить сюда."),
            () => _ = App.ImportAsync(this)));
        actions.Children.Add(Tile("\uE8B7", T("Folder", "Папка"), T("Open recordings folder", "Открыть папку записей"), () =>
        {
            runtime.TrackArtifact("recordings_root");
            AmanuRuntime.Open(runtime.Settings.RecordingsDirectory);
        }));
        actions.Children.Add(Tile("\uE8FD", T("Recordings", "Записи"), T("Manage recordings…", "Управление записями…"), App.ShowRecordings));
        recorder.Children.Add(actions);

        var recentPanel = new StackPanel();
        var recentHeading = Ui.Heading(T("Recent meetings", "Последние встречи"));
        recentHeading.Margin = new Thickness(12, 4, 12, 6);
        recentPanel.Children.Add(recentHeading);
        recentPanel.Children.Add(recent);
        recentCard = Look.Card(recentPanel, new Thickness(6, 10, 6, 8));
        recentCard.VerticalAlignment = VerticalAlignment.Top;

        columns.Children.Add(recorder);
        columns.Children.Add(recentCard);
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.Children.Add(TitleBar());
        var page = Ui.Scroll(columns);
        // The scroll bar takes its own width; the margin gives it back, so the cards stay in the middle.
        page.ScrollChanged += (_, _) =>
        {
            var right = page.ComputedVerticalScrollBarVisibility == Visibility.Visible ? 2 : 16;
            if (columns.Margin.Right != right) columns.Margin = new Thickness(16, 4, right, 16);
        };
        Grid.SetRow(page, 1);
        root.Children.Add(page);
        Content = root;
        SizeChanged += (_, args) => Arrange(args.NewSize.Width);
        Arrange(Width);

        autoRecord.Click += (_, _) =>
        {
            if (!Ui.TryUpdate(this, () => runtime.SetAutoRecord(autoRecord.IsChecked == true))) Refresh();
        };
        live.Click += (_, _) =>
        {
            Ui.TryUpdate(this, () => runtime.Update(settings => settings.LiveTranscription.Enabled = live.IsChecked == true));
            Refresh();
        };
        runtime.StateChanged += (_, _) => Dispatcher.InvokeAsync(Refresh);
        runtime.SettingsChanged += (_, _) => Dispatcher.InvokeAsync(Refresh);
        runtime.ProcessingStatusChanged += (_, status) => Dispatcher.InvokeAsync(() => ShowProcessing(status));
        runtime.LiveStatusChanged += (_, _) => Dispatcher.InvokeAsync(Refresh);
        runtime.SessionsChanged += (_, _) => Dispatcher.InvokeAsync(LoadRecentAsync);
        // With no tray icon there is no balloon to show, so what it would have
        // said is said here instead.
        runtime.NotificationRequested += (_, notice) => Dispatcher.InvokeAsync(() =>
        {
            if (runtime.Settings.TrayIcon || notice.Kind == NotificationKind.Information) return;
            processingFade.Stop();
            processingCard.Visibility = Visibility.Visible;
            processingLine.Text = $"{notice.Title}: {notice.Message}";
            processingLine.SetResourceReference(TextBlock.ForegroundProperty, notice.Kind == NotificationKind.Error ? Ui.Critical : Ui.Caution);
        });
        clock.Tick += (_, _) => Refresh();
        clock.Start();
        frames.Tick += (_, _) =>
        {
            var (microphone, call) = runtime.Sound.Take();
            wave.Push(microphone, call);
        };
        // The list is read from disk, so it is read only for a window someone is looking at.
        IsVisibleChanged += (_, _) =>
        {
            Refresh();
            if (IsVisible) _ = LoadRecentAsync();
        };
        StateChanged += (_, _) =>
        {
            // A maximized window reaches past the screen by its own border.
            root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            maximize.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
            Refresh();
        };
        processingFade.Tick += (_, _) =>
        {
            processingFade.Stop();
            processingCard.Visibility = Visibility.Collapsed;
        };
        Drop += OnDrop;
        DragOver += (_, args) =>
        {
            args.Effects = args.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
        };
        Refresh();
    }

    private Grid TitleBar()
    {
        var bar = new Grid { Height = 44 };
        var name = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 0, 0), IsHitTestVisible = false };
        name.Children.Add(new System.Windows.Controls.Image { Source = App.WindowIcon, Width = 18, Height = 18, Margin = new Thickness(0, 0, 9, 0) });
        name.Children.Add(new TextBlock { Text = "Amanu", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }
            .Brush(TextBlock.ForegroundProperty, Ui.Primary));
        bar.Children.Add(name);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var palette = Look.Icon("\uE790", T("Theme and colors…", "Тема и цвета…"), () => App.ShowSettings(1));
        palette.FontSize = 15;
        buttons.Children.Add(palette);
        var settings = Look.Icon("\uE713", T("Settings…", "Настройки…"), () => App.ShowSettings(0));
        settings.FontSize = 15;
        settings.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(settings);
        buttons.Children.Add(Look.Icon("\uE921", T("Minimize", "Свернуть"), () => WindowState = WindowState.Minimized));
        buttons.Children.Add(maximize);
        buttons.Children.Add(Look.Icon("\uE8BB", T("Close. Amanu keeps running by the clock.", "Закрыть. Amanu продолжит работать у часов."), Close));
        foreach (UIElement button in buttons.Children) WindowChrome.SetIsHitTestVisibleInChrome(button, true);
        bar.Children.Add(buttons);
        return bar;
    }

    private StackPanel Recorder()
    {
        var stack = new StackPanel();
        var heading = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        heading.Children.Add(dot);
        heading.Children.Add(state);
        stack.Children.Add(heading);
        time.Brush(TextBlock.ForegroundProperty, Ui.Primary);
        // Digits of one width, or the clock shifts sideways every second.
        System.Windows.Documents.Typography.SetNumeralAlignment(time, FontNumeralAlignment.Tabular);
        stack.Children.Add(time);

        var picture = new Grid { Margin = new Thickness(0, 2, 0, 14) };
        picture.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        picture.ColumnDefinitions.Add(new ColumnDefinition());
        var sides = new Grid { Margin = new Thickness(0, 0, 10, 0) };
        sides.RowDefinitions.Add(new RowDefinition());
        sides.RowDefinitions.Add(new RowDefinition());
        var me = new TextBlock { Text = CaptionWindow.Named(SpeakerLabels.Me), FontSize = 11, VerticalAlignment = VerticalAlignment.Center }.Brush(TextBlock.ForegroundProperty, Look.Me);
        var them = new TextBlock { Text = CaptionWindow.Named(SpeakerLabels.Them), FontSize = 11, VerticalAlignment = VerticalAlignment.Center }.Brush(TextBlock.ForegroundProperty, Look.Them);
        Grid.SetRow(them, 1);
        sides.Children.Add(me);
        sides.Children.Add(them);
        picture.Children.Add(sides);
        Grid.SetColumn(wave, 1);
        picture.Children.Add(wave);
        stack.Children.Add(picture);

        // Pause stands to the right, with as much room to the left, so the record button is always in the middle.
        var buttons = new Grid { Width = 220, HorizontalAlignment = HorizontalAlignment.Center };
        pause.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Children.Add(record);
        buttons.Children.Add(pause);
        stack.Children.Add(buttons);
        decision.TextAlignment = TextAlignment.Center;
        decision.Margin = new Thickness(0, 12, 0, 0);
        stack.Children.Add(decision);
        return stack;
    }

    private static Border Tile(string glyph, string text, string hint, Action action)
    {
        var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var symbol = Ui.Symbol(glyph);
        symbol.Brush(TextBlock.ForegroundProperty, Ui.Primary);
        symbol.HorizontalAlignment = HorizontalAlignment.Center;
        content.Children.Add(symbol);
        content.Children.Add(new TextBlock { Text = text, FontSize = 12, Margin = new Thickness(0, 5, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
        var button = new Button { Content = content, ToolTip = hint, Padding = new Thickness(4, 10, 4, 10) };
        button.SetResourceReference(StyleProperty, "GlassRow");
        System.Windows.Automation.AutomationProperties.SetName(button, hint);
        button.Click += (_, _) => action();
        var card = Look.Card(button, new Thickness(2));
        card.CornerRadius = new CornerRadius(14);
        card.Margin = new Thickness(4, 0, 4, 0);
        return card;
    }

    /// <summary>One column or two, by the width there is.</summary>
    private void Arrange(double width)
    {
        var two = width >= TwoColumns;
        if (wide == two) return;
        wide = two;
        columns.ColumnDefinitions.Clear();
        columns.RowDefinitions.Clear();
        if (two)
        {
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(RecorderWidth) });
            columns.ColumnDefinitions.Add(new ColumnDefinition());
        }
        else
        {
            columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        Grid.SetColumn(recentCard, two ? 1 : 0);
        Grid.SetRow(recentCard, two ? 0 : 1);
        recentCard.Margin = two ? new Thickness(14, 0, 0, 0) : new Thickness(0, 10, 0, 0);
        ShowRecent();
    }

    private async Task LoadRecentAsync()
    {
        if (!IsVisible) return;
        if (loadingRecent) { recentStale = true; return; }
        loadingRecent = true;
        try
        {
            do
            {
                recentStale = false;
                sessions = await runtime.LoadSessionsAsync();
            } while (recentStale);
            ShowRecent();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The folder is on a drive that is away; the list stays as it was, and Recordings says why.
        }
        finally { loadingRecent = false; }
    }

    internal void ShowRecent(IReadOnlyList<SessionListItem> items)
    {
        sessions = items;
        ShowRecent();
    }

    private void ShowRecent()
    {
        recent.Children.Clear();
        foreach (var item in sessions.Where(item => item.Transcript != ProcessingStep.Recording).Take(wide == true ? RecentInTwoColumns : RecentInOneColumn))
            recent.Children.Add(RecentRow(item));
        if (recent.Children.Count > 0) return;
        var empty = Ui.Detail(T("Your meetings will show up here.", "Здесь появятся ваши встречи."));
        empty.Margin = new Thickness(12, 0, 12, 8);
        recent.Children.Add(empty);
    }

    private static Button RecentRow(SessionListItem item)
    {
        var (step, colour) = item switch
        {
            { Transcript: ProcessingStep.Failed } or { Summary: ProcessingStep.Failed } => (T("failed", "не удалось"), Ui.Critical),
            { Summary: ProcessingStep.Done } => (T("summary", "саммари"), Ui.Good),
            { Transcript: ProcessingStep.Done } => (T("transcript", "расшифровка"), Look.Me),
            { Transcript: ProcessingStep.Off } => (T("audio", "звук"), Ui.Secondary),
            { Transcript: ProcessingStep.Deferred } => (T("waiting", "ждёт"), Ui.Caution),
            _ => (T("in progress", "в работе"), Ui.Secondary),
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var words = new StackPanel();
        var title = Ui.Title(item.Title);
        title.FontSize = 13;
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        words.Children.Add(title);
        var start = item.StartedAt.ToLocalTime();
        var day = start.Date == DateTime.Today ? T("Today", "Сегодня")
            : start.Date == DateTime.Today.AddDays(-1) ? T("Yesterday", "Вчера") : start.ToString("d MMM", Culture);
        var length = item.DurationSeconds > 0 ? $" · {Math.Max(1, (int)Math.Round(item.DurationSeconds / 60.0))} {T("min", "мин")}" : "";
        words.Children.Add(Ui.Detail($"{day}, {start:HH:mm}{length}"));
        grid.Children.Add(words);
        var status = Ui.Status(step, colour);
        status.FontSize = 11;
        status.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(status, 1);
        grid.Children.Add(status);
        var row = new Button { Content = grid, ToolTip = item.Problem };
        row.SetResourceReference(StyleProperty, "GlassRow");
        System.Windows.Automation.AutomationProperties.SetName(row, $"{item.Title}, {day} {start:HH:mm}, {step}");
        row.Click += (_, _) => App.ShowRecording(item.Directory);
        return row;
    }

    public void Reveal()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void AllowClose() => allowClose = true;

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!allowClose)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    public async Task ToggleRecordingAsync()
    {
        if (operationPending) return;
        operationPending = true;
        Refresh();
        try
        {
            if (runtime.State.IsRecording) await runtime.StopManualAsync();
            else await runtime.StartManualAsync();
        }
        catch (Exception exception)
        {
            Ui.ShowError(IsVisible ? this : null, T("Couldn’t change the recording", "Не удалось изменить запись"), exception.Message);
        }
        finally
        {
            operationPending = false;
            Refresh();
        }
    }

    public async Task TogglePauseAsync()
    {
        if (!runtime.State.IsRecording || operationPending) return;
        try { await runtime.TogglePauseAsync(); }
        catch (Exception exception) { Ui.ShowError(this, T("Couldn’t pause", "Не удалось поставить на паузу"), exception.Message); }
        finally { Refresh(); }
    }

    internal void Refresh()
    {
        var current = recording();
        var settings = runtime.Settings;
        ShowInTaskbar = settings.TaskbarIcon;
        var elapsed = current.StartedAt is { } started ? DateTimeOffset.Now - started : TimeSpan.Zero;
        var display = RecordingDisplay.From(current, elapsed);
        state.Text = display.Heading.Length > 0 ? char.ToUpper(display.Heading[0], Culture) + display.Heading[1..] : "";
        time.Text = current.IsRecording ? display.Elapsed : "0:00";
        time.Opacity = current.IsRecording ? 1 : 0.35;
        var color = current.IsPaused ? Ui.Caution : current.IsRecording ? Ui.Critical : Ui.Good;
        dot.SetResourceReference(Shape.FillProperty, color);
        state.SetResourceReference(TextBlock.ForegroundProperty, current.IsRecording ? color : Ui.Secondary);
        Say(record, current.IsRecording ? "\uE73B" : "\uE720", display.RecordAction);
        record.IsEnabled = !operationPending;
        Say(pause, current.IsPaused ? "\uE768" : "\uE769", display.PauseAction);
        pause.IsEnabled = display.CanPause && !operationPending;
        pause.Visibility = current.IsRecording ? Visibility.Visible : Visibility.Hidden;
        autoRecord.IsChecked = settings.AutoRecord.Enabled;
        decision.Text = current.IsRecording
            ? current.Trigger == SessionTrigger.Manual
                ? T("recording by hand · microphone and call audio", "запись вручную · микрофон и звук звонка")
                : T($"{current.ProcessFamily} holds the microphone", $"{current.ProcessFamily} держит микрофон")
            : settings.AutoRecord.Enabled ? runtime.AutoRecord.LastDecision : T("auto-record is off", "автозапись выключена");
        decision.Visibility = decision.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        live.IsChecked = settings.LiveTranscription.Enabled;
        live.IsEnabled = settings.Transcription.Enabled;
        var recognition = runtime.LiveStatus;
        liveStatus.Text = !settings.Transcription.Enabled
            ? T("Turn on transcription in Settings first.", "Сначала включите расшифровку в настройках.")
            : settings.LiveTranscription.Enabled && recognition.Length > 0 && recognition != T("ready", "готово") && recognition != T("live", "в реальном времени")
                ? recognition
                : T("At the bottom of the screen while recording", "Внизу экрана во время записи");
        liveRevealText.Text = current.IsRecording ? T("Show them again", "Показать снова") : T("Read the last captions", "Прочитать последние субтитры");
        liveReveal.Visibility = captions.CanReopen && (!current.IsRecording || settings.LiveTranscription.Enabled) ? Visibility.Visible : Visibility.Collapsed;

        var problems = runtime.ConfigProblems;
        problemLine.Text = problems.Count > 0 ? problems[0].Headline : "";
        problemLine.Visibility = problems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // The picture moves only while there is sound to draw and someone to see it.
        var drawing = current is { IsRecording: true, IsPaused: false } && IsVisible && WindowState != WindowState.Minimized;
        if (drawing && !frames.IsEnabled)
        {
            runtime.Sound.Take();
            frames.Start();
        }
        else if (!drawing) frames.Stop();
        if (!current.IsRecording) wave.Clear();
    }

    private static void Say(Button button, string glyph, string name)
    {
        button.Content = glyph;
        button.ToolTip = name;
        System.Windows.Automation.AutomationProperties.SetName(button, name);
    }

    internal void Hear(double microphone, double call) => wave.Push(microphone, call);

    internal void ShowProcessing(ProcessingStatus status)
    {
        processingFade.Stop();
        processingCard.Visibility = Visibility.Visible;
        processingLine.Text = status.Stage switch
        {
            "queued" => T("waiting to be processed", "ждёт обработки"),
            "transcribing" or "speakers" or "summary" => status.Message.ToLower(Culture),
            "complete" => T("processed · see Recordings", "обработано · результат в «Записях»"),
            "failed" => T("couldn’t process: ", "не удалось обработать: ") + status.Message,
            "deferred" => T("waiting: ", "ждёт: ") + status.Message,
            _ => status.Message,
        };
        processingLine.SetResourceReference(TextBlock.ForegroundProperty, status.Stage == "failed" ? Ui.Critical : Ui.Secondary);
        Ui.ShowProgress(processingBar, status);
        processingDetails.Show(status);
        if (status.Stage is "complete" or "deferred") processingFade.Start();
    }

    private async void OnDrop(object sender, DragEventArgs args)
    {
        if (args.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        foreach (var file in files.Where(File.Exists))
        {
            try { await runtime.ImportAsync(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Ui.ShowError(this, T("Couldn’t import the file", "Не удалось импортировать файл"), exception.Message);
            }
        }
    }
}
