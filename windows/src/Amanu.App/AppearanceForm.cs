using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Amanu.Core.Configuration;
using static Amanu.Core.Localization.Localized;
using Application = System.Windows.Application;
using CheckBox = System.Windows.Controls.CheckBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBox = System.Windows.Controls.TextBox;

namespace Amanu.App;

/// <summary>
/// The Appearance tab: a small picture of every theme to choose by looking, and,
/// under "My colors", the three glows to mix. Every change shows at once on all
/// open windows.
/// </summary>
internal sealed class AppearanceForm
{
    private static readonly TimeSpan SaveAfter = TimeSpan.FromMilliseconds(400);
    private readonly AmanuRuntime runtime;
    private readonly Dictionary<string, RadioButton> cards = [];
    private readonly Border customPicture = new() { CornerRadius = new CornerRadius(10) };
    private readonly FrameworkElement mixer;
    private readonly CheckBox light = Ui.Switch(T("Light background", "Светлый фон"));
    private readonly Glow[] glows;
    // Sliders move many times a second: the windows follow each step, the file only the last.
    private readonly DispatcherTimer save = new() { Interval = SaveAfter };
    private AppearanceSettings draft;
    private bool refreshing;

    public StackPanel View { get; } = new() { Margin = new Thickness(Ui.Gutter, 20, Ui.Gutter, 8) };

    public AppearanceForm(AmanuRuntime runtime)
    {
        this.runtime = runtime;
        draft = Copy(runtime.Settings.Appearance);

        var themes = new UniformGrid { Columns = 3, Margin = new Thickness(-Ui.CardGap / 2) };
        foreach (var id in AppearanceSettings.Themes) themes.Children.Add(Card(id));
        View.Children.Add(Ui.Section(T("Theme", "Тема"), themes));

        glows =
        [
            new Glow(T("Top left", "Слева сверху"), Mixed),
            new Glow(T("Right", "Справа"), Mixed),
            new Glow(T("Bottom", "Снизу"), Mixed),
        ];
        light.Click += (_, _) => Mixed();
        var shuffle = Ui.Button(T("Surprise me", "Наугад"), Shuffle);
        mixer = Ui.Section(T("My colors", "Мои цвета"), Ui.Box(
            [.. glows.Select(glow => glow.View),
             Ui.Row(light, Ui.Title(T("Light background", "Светлый фон")), Ui.Detail(T("Dark words on pale colors.", "Тёмные слова на бледных цветах."))),
             Ui.Row(null, Ui.Title(T("Three colors that go together", "Три цвета, которые сочетаются")),
                 Ui.Detail(T("If a color would make the words hard to read, Amanu softens it.", "Если на цвете трудно читать слова, Amanu его смягчает.")), shuffle)]));
        View.Children.Add(mixer);

        save.Tick += (_, _) => Save();
        runtime.SettingsChanged += OnSettingsChanged;
        Refresh();
    }

    public void Detach()
    {
        if (save.IsEnabled) Save();
        runtime.SettingsChanged -= OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => View.Dispatcher.InvokeAsync(() =>
    {
        // What is being dragged now is newer than what was saved.
        if (save.IsEnabled) return;
        draft = Copy(runtime.Settings.Appearance);
        Refresh();
    });

    internal void Choose(string id)
    {
        // The first own mix starts from the theme that is on, so there is something to change.
        if (id == "custom" && draft.Colors.Count == 0)
        {
            var from = Theme.From(draft, Look.SystemIsDark());
            draft.Colors = [Theme.Hex(from.First), Theme.Hex(from.Second), Theme.Hex(from.Third)];
            draft.CustomLight = !from.Dark;
        }
        draft.Theme = id;
        Refresh();
        Save();
        // The sliders open below the pictures, out of sight in a small window; wait until they have a place.
        if (id == "custom") View.Dispatcher.InvokeAsync(mixer.BringIntoView, DispatcherPriority.Background);
    }

    private void Shuffle()
    {
        // Neighbouring hues with one from across the wheel: far enough apart to be seen, close enough to agree.
        var hue = Random.Shared.NextDouble() * 360;
        double[] turns = [0, 35 + Random.Shared.NextDouble() * 40, 160 + Random.Shared.NextDouble() * 60];
        for (var index = 0; index < glows.Length; index++)
            glows[index].Set(Theme.FromHsv((hue + turns[index]) % 360, 0.55 + Random.Shared.NextDouble() * 0.35, 0.85));
        Mixed();
    }

    /// <summary>A slider, a field or the light switch moved.</summary>
    private void Mixed()
    {
        if (refreshing) return;
        draft.Theme = "custom";
        draft.Colors = [.. glows.Select(glow => Theme.Hex(glow.Colour))];
        draft.CustomLight = light.IsChecked == true;
        ShowDraft();
        save.Stop();
        save.Start();
    }

    private void ShowDraft()
    {
        customPicture.Background = Look.Paint(Theme.Mix(draft), 96);
        if (Application.Current is { } app) Look.Show(app, Copy(draft));
    }

    private void Save()
    {
        save.Stop();
        var saved = Copy(draft);
        if (Ui.TryUpdate(Ui.OwnerOf(View), () => runtime.Update(settings => settings.Appearance = saved))) return;
        draft = Copy(runtime.Settings.Appearance);
        Refresh();
    }

    private void Refresh()
    {
        refreshing = true;
        try
        {
            foreach (var (id, card) in cards) card.IsChecked = id == draft.Theme;
            mixer.Visibility = draft.Theme == "custom" ? Visibility.Visible : Visibility.Collapsed;
            var colours = Theme.Colors(draft);
            for (var index = 0; index < glows.Length; index++) glows[index].Set(colours[index]);
            light.IsChecked = draft.CustomLight;
        }
        finally { refreshing = false; }
        ShowDraft();
    }

    private RadioButton Card(string id)
    {
        var picture = new Grid { Height = 72 };
        if (id == "auto")
        {
            // Both of the looks it moves between, side by side.
            picture.ColumnDefinitions.Add(new ColumnDefinition());
            picture.ColumnDefinitions.Add(new ColumnDefinition());
            var night = new Border { CornerRadius = new CornerRadius(0, 10, 10, 0), Background = Look.Paint(Theme.Aurora, 96) };
            Grid.SetColumn(night, 1);
            picture.Children.Add(new Border { CornerRadius = new CornerRadius(10, 0, 0, 10), Background = Look.Paint(Theme.Daylight, 96) });
            picture.Children.Add(night);
        }
        else if (id == "custom") picture.Children.Add(customPicture);
        else picture.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = Look.Paint(Theme.Ready.First(theme => theme.Id == id), 96) });
        // A scrap of glass and the record button, so it reads as a small Amanu.
        var glass = new Border
        {
            Width = 74, Height = 40, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1),
            Background = Look.Solid(0x33FFFFFF), BorderBrush = Look.Down(0x80FFFFFF, 0x26FFFFFF),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = new System.Windows.Shapes.Ellipse { Width = 16, Height = 16, Fill = Look.Down(0xFFFF7A86, 0xFFE02D4F) },
        };
        Grid.SetColumnSpan(glass, 2);
        picture.Children.Add(glass);

        var content = new StackPanel();
        content.Children.Add(picture);
        content.Children.Add(new TextBlock { Text = Theme.NameOf(id), FontSize = 13, Margin = new Thickness(4, 8, 4, 2) }
            .Brush(TextBlock.ForegroundProperty, Ui.Primary));
        var card = new ClickRadioButton { Content = content, Tag = id, GroupName = "theme", Margin = new Thickness(Ui.CardGap / 2) };
        card.SetResourceReference(FrameworkElement.StyleProperty, "ThemeCard");
        System.Windows.Automation.AutomationProperties.SetName(card, Theme.NameOf(id));
        card.Click += (_, _) => Choose(id);
        cards[id] = card;
        return card;
    }

    private static AppearanceSettings Copy(AppearanceSettings settings) =>
        new() { Theme = settings.Theme, Colors = [.. settings.Colors], CustomLight = settings.CustomLight };

    /// <summary>One of the three colours: which colour, how strong, and its code for pasting an exact one.</summary>
    private sealed class Glow
    {
        private readonly Action changed;
        private readonly Border swatch = new() { Width = 40, Height = 40, CornerRadius = new CornerRadius(20), BorderThickness = new Thickness(1) };
        private readonly Slider hue = new() { Maximum = 359, SmallChange = 2, LargeChange = 15 };
        private readonly Slider strength = new() { Maximum = 1, SmallChange = 0.02, LargeChange = 0.1 };
        private readonly TextBox code = new() { Width = 96, MaxLength = 7, VerticalAlignment = VerticalAlignment.Center };
        private double brightness = 0.85;
        private bool setting;

        public Glow(string name, Action changed)
        {
            this.changed = changed;
            swatch.SetResourceReference(Border.BorderBrushProperty, Look.GlassEdge);
            Style(hue, T($"{name}: color", $"{name}: цвет"));
            Style(strength, T($"{name}: strength", $"{name}: насыщенность"));
            System.Windows.Automation.AutomationProperties.SetName(code, T($"{name}: color code", $"{name}: код цвета"));
            var rainbow = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0) };
            for (var step = 0; step <= 6; step++) rainbow.GradientStops.Add(new GradientStop(Theme.FromHsv(step * 60 % 360, 0.75, 0.95), step / 6.0));
            hue.Background = rainbow;

            hue.ValueChanged += (_, _) =>
            {
                if (setting) return;
                // On a grey or a black the colour slider would seem to do nothing.
                if (strength.Value < 0.1) { setting = true; strength.Value = 0.6; setting = false; }
                Moved();
            };
            strength.ValueChanged += (_, _) => { if (!setting) Moved(); };
            code.LostKeyboardFocus += (_, _) => Typed();
            code.KeyDown += (_, args) => { if (args.Key == Key.Enter) Typed(); };

            var sliders = new Grid();
            sliders.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            sliders.ColumnDefinitions.Add(new ColumnDefinition());
            sliders.RowDefinitions.Add(new RowDefinition());
            sliders.RowDefinitions.Add(new RowDefinition());
            foreach (var (row, words, slider) in new[] { (0, T("Color", "Цвет"), hue), (1, T("Strength", "Сила"), strength) })
            {
                var label = Ui.Detail(words);
                label.Margin = new Thickness(0, 0, 12, 0);
                label.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetRow(label, row);
                Grid.SetRow(slider, row);
                Grid.SetColumn(slider, 1);
                sliders.Children.Add(label);
                sliders.Children.Add(slider);
            }
            var words2 = new StackPanel();
            words2.Children.Add(Ui.Title(name));
            words2.Children.Add(sliders);
            var grid = new Grid { Margin = new Thickness(16, 12, 16, 12) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Ui.Indent) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            swatch.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetColumn(words2, 1);
            Grid.SetColumn(code, 2);
            code.Margin = new Thickness(16, 0, 0, 0);
            grid.Children.Add(swatch);
            grid.Children.Add(words2);
            grid.Children.Add(code);
            View = grid;
        }

        public Grid View { get; }

        public System.Windows.Media.Color Colour { get; private set; }

        public void Set(System.Windows.Media.Color colour)
        {
            var (turn, saturation, value) = Theme.ToHsv(colour);
            setting = true;
            // A grey has no hue of its own; the slider stays where it was.
            if (saturation > 0) hue.Value = turn;
            strength.Value = saturation;
            brightness = value;
            setting = false;
            Show(colour);
        }

        private void Moved()
        {
            brightness = Math.Max(brightness, 0.6);
            Show(Theme.FromHsv(hue.Value, strength.Value, brightness));
            changed();
        }

        private void Typed()
        {
            if (Theme.TryParse(code.Text) is { } own && own != Colour)
            {
                Set(own);
                changed();
            }
            else code.Text = Theme.Hex(Colour);
        }

        private void Show(System.Windows.Media.Color colour)
        {
            Colour = colour;
            swatch.Background = new SolidColorBrush(colour);
            strength.Background = new LinearGradientBrush(Theme.FromHsv(hue.Value, 0, Math.Max(brightness, 0.6)), Theme.FromHsv(hue.Value, 1, Math.Max(brightness, 0.6)), 0);
            code.Text = Theme.Hex(colour);
        }

        private static void Style(Slider slider, string name)
        {
            slider.SetResourceReference(FrameworkElement.StyleProperty, "ColorSlider");
            System.Windows.Automation.AutomationProperties.SetName(slider, name);
        }
    }
}
