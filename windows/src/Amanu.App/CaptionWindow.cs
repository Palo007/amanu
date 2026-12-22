using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Amanu.Core.Processing;
using Amanu.Core.Recording;
using Microsoft.Win32;
using static Amanu.Core.Localization.Localized;
using Button = System.Windows.Controls.Button;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;

namespace Amanu.App;

/// <summary>
/// The live transcript as captions: a bar of dark glass at the bottom of the
/// screen, over whatever program is in front, for as long as a recording runs. It
/// never takes the focus, so typing goes on where it was.
/// </summary>
/// <remarks>
/// The window is taller than the bar and stays the same size; the bar grows
/// upwards inside it, because resizing a window for every new line of speech
/// flickers. The window is cut to the bar's outline, so the rest of it lets clicks
/// through to what is under it. The bar is dark in both themes because it stands
/// over other programs, not over ours.
///
/// It is transparent through the compositor rather than AllowsTransparency: Windows
/// 10 refuses to keep a window of that kind out of screen sharing (error 8,
/// measured on 19045), and hiding captions from a call's other side matters more.
/// </remarks>
internal sealed class CaptionWindow : Window
{
    private const double StageHeight = 480;
    private const double ShadowRoom = 24;
    private const int MostLines = 400;
    private static readonly TimeSpan QuietAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LingerAfterStop = TimeSpan.FromSeconds(5);

    private readonly AmanuRuntime runtime;
    private readonly Func<RecordingState> recording;
    private readonly string layoutPath;
    private readonly Grid bar = new() { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(ShadowRoom, 0, ShadowRoom, ShadowRoom), Opacity = 0 };
    private readonly Ellipse dot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock time = Words(12, 0xFFFFFFFF, FontWeights.SemiBold);
    private readonly TextBlock note = Words(12, 0xB3FFFFFF);
    private readonly StackPanel tools = new() { Orientation = Orientation.Horizontal, Opacity = 0 };
    private readonly StackPanel lines = new();
    private readonly WheelScrollViewer scroll;
    private readonly Button expand;
    private readonly Button sharing;
    private readonly Dictionary<long, CaptionLine> shown = [];
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private CaptionLayout layout;
    private CaptionLine? newest;
    private DateTime lastSpeech = DateTime.MinValue;
    private DateTime stoppedAt = DateTime.MinValue;
    private bool wasRecording;
    private bool dismissed;
    private bool reviewing;
    private bool allowClose;
    private (Point Cursor, double Left, double Top)? drag;

    /// <param name="recording">What the recorder is doing; given only to draw the bar for a picture without one.</param>
    public CaptionWindow(AmanuRuntime runtime, Func<RecordingState>? recording = null)
    {
        this.runtime = runtime;
        this.recording = recording ?? (() => runtime.State);
        layoutPath = System.IO.Path.Combine(runtime.DataDirectory, "captions.json");
        layout = CaptionLayout.Load(layoutPath);
        Title = T("Amanu live captions", "Субтитры Amanu");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI");
        UseLayoutRounding = true;

        expand = Tool("\uE70E", T("Show everything said so far", "Показать всё сказанное"), () => Change(layout with { Expanded = !layout.Expanded }));
        sharing = Tool("\uED1A", "", () => Change(layout with { Private = !layout.Private }));
        tools.Children.Add(Tool("\uE8E7", T("Smaller text", "Мельче"), () => Resize(-2)));
        tools.Children.Add(Tool("\uE8E8", T("Larger text", "Крупнее"), () => Resize(2)));
        tools.Children.Add(sharing);
        tools.Children.Add(expand);
        tools.Children.Add(Tool("\uE8BB", T("Hide the captions for this recording", "Скрыть субтитры до конца записи"), Dismiss));

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        note.Margin = new Thickness(10, 0, 0, 0);
        left.Children.Add(dot);
        left.Children.Add(time);
        left.Children.Add(note);
        var header = new DockPanel { Margin = new Thickness(18, 6, 8, 6), MinHeight = 28 };
        DockPanel.SetDock(tools, Dock.Right);
        header.Children.Add(tools);
        header.Children.Add(left);

        scroll = new WheelScrollViewer
        {
            Content = lines,
            Margin = new Thickness(18, 0, 10, 14),
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Visibility = Visibility.Collapsed,
        };
        var content = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        content.Children.Add(header);
        content.Children.Add(scroll);

        var round = new CornerRadius(20);
        // The shadow is a plate of its own: an effect on the bar itself would draw the words into a bitmap and blur them.
        bar.Children.Add(new Border
        {
            CornerRadius = round,
            Background = Look.Solid(0xFF0B0D14),
            Opacity = 0.55,
            Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 3, Direction = 270, Opacity = 0.6 },
        });
        bar.Children.Add(new Border
        {
            CornerRadius = round,
            BorderThickness = new Thickness(1),
            BorderBrush = Look.Down(0x59FFFFFF, 0x1AFFFFFF),
            Child = content,
        }.Brush(Border.BackgroundProperty, Look.CaptionGlass));
        bar.Children.Add(Edge(HorizontalAlignment.Left, -1));
        bar.Children.Add(Edge(HorizontalAlignment.Right, 1));
        bar.Cursor = Cursors.SizeAll;
        bar.MouseLeftButtonDown += StartDrag;
        bar.MouseMove += Drag;
        bar.MouseLeftButtonUp += (_, _) => EndDrag();
        bar.LostMouseCapture += (_, _) => EndDrag();
        bar.MouseEnter += (_, _) => Look.Fade(tools, 1);
        bar.MouseLeave += (_, _) => Look.Fade(tools, 0);
        bar.SizeChanged += (_, _) => CutToBar();
        SizeChanged += (_, _) => CutToBar();
        DpiChanged += (_, _) => CutToBar();
        Content = bar;

        runtime.StateChanged += (_, _) => Dispatcher.InvokeAsync(Refresh);
        runtime.SettingsChanged += (_, _) => Dispatcher.InvokeAsync(Refresh);
        runtime.LiveStatusChanged += (_, _) => Dispatcher.InvokeAsync(Refresh);
        runtime.LiveLineReady += (_, line) => Dispatcher.InvokeAsync(() => Append(line));
        clock.Tick += (_, _) => Refresh();
        SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
        Closed += (_, _) =>
        {
            clock.Stop();
            SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        };
        ApplyLayout();
    }

    /// <summary>Whether there are captions to come back to: hidden by hand, or left from the last recording.</summary>
    public bool CanReopen => !IsVisible && shown.Count > 0;

    /// <summary>Brings back captions that were hidden, or opens the last recording's to read.</summary>
    public void Reopen()
    {
        dismissed = false;
        reviewing = !recording().IsRecording;
        ApplyLayout();
        Refresh();
    }

    public void AllowClose()
    {
        allowClose = true;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!allowClose)
        {
            e.Cancel = true;
            Dismiss();
        }
        base.OnClosing(e);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        // Never the active window, and not among the windows Alt+Tab offers.
        SetWindowLongPtr(handle, ExtendedStyle, GetWindowLongPtr(handle, ExtendedStyle) | NoActivate | ToolWindow);
        // An empty blur region is how the compositor is asked to honour the window's own transparency.
        if (HwndSource.FromHwnd(handle)?.CompositionTarget is { } target) target.BackgroundColor = Colors.Transparent;
        var region = CreateRectRgn(0, 0, -1, -1);
        var blur = new BlurBehind { Flags = 3, Enable = true, Region = region };
        _ = DwmEnableBlurBehindWindow(handle, ref blur);
        DeleteObject(region);
        CutToBar();
        ApplyPrivacy();
    }

    /// <summary>The window's outline is the bar and its shadow; outside it there is no window to click.</summary>
    private void CutToBar()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0 || bar.ActualHeight <= 0) return;
        var scale = VisualTreeHelper.GetDpi(this);
        var top = Height - ShadowRoom - bar.ActualHeight - ShadowRoom;
        // Windows owns the region from here on.
        _ = SetWindowRgn(handle, CreateRectRgn(0, (int)Math.Max(0, top * scale.DpiScaleY),
            (int)Math.Ceiling(Width * scale.DpiScaleX), (int)Math.Ceiling(Height * scale.DpiScaleY)), true);
    }

    internal void Refresh()
    {
        var state = recording();
        if (!wasRecording && state.IsRecording)
        {
            shown.Clear();
            lines.Children.Clear();
            newest = null;
            lastSpeech = DateTime.MinValue;
            dismissed = reviewing = false;
            ApplyLayout();
        }
        if (wasRecording && !state.IsRecording) stoppedAt = DateTime.UtcNow;
        wasRecording = state.IsRecording;

        var settings = runtime.Settings;
        var enabled = settings.LiveTranscription.Enabled && settings.Transcription.Enabled;
        // The last words are recognized after the recording stops, so the bar stays a moment for them.
        var lingering = shown.Count > 0 && (DateTime.UtcNow - stoppedAt < LingerAfterStop || IsVisible && bar.IsMouseOver);
        ShowBar(reviewing || enabled && !dismissed && (state.IsRecording || lingering));

        dot.Fill = !state.IsRecording ? Look.Solid(0x80FFFFFF) : state.IsPaused ? Look.Solid(0xFFFFB84D) : Look.Solid(0xFFFF5A6A);
        time.Text = state is { IsRecording: true, StartedAt: { } started } ? RecordingDisplay.Clock(DateTimeOffset.Now - started) : "";
        time.Visibility = time.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        note.Text = Note(state);
        ShowLines(state);
    }

    private string Note(RecordingState state)
    {
        if (!state.IsRecording) return T("Recording ended", "Запись окончена");
        if (state.IsPaused) return T("Paused", "Пауза");
        var status = runtime.LiveStatus;
        if (status.Length > 0 && status != T("live", "в реальном времени") && status != T("ready", "готово")) return status;
        return Quiet ? T("Waiting for speech…", "Ожидание речи…") : "";
    }

    private bool Quiet => DateTime.UtcNow - lastSpeech > QuietAfter;

    /// <summary>In a silence the bar folds to one thin line; the next word opens it again.</summary>
    private void ShowLines(RecordingState state)
    {
        var folded = shown.Count == 0 || !Reading && state.IsRecording && Quiet && !bar.IsMouseOver;
        scroll.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Open to its full height, to read back rather than to follow.</summary>
    private bool Reading => layout.Expanded || reviewing;

    internal void Append(LiveLine line)
    {
        if (string.IsNullOrWhiteSpace(line.Text) && !shown.ContainsKey(line.Id)) return;
        var following = !Reading || scroll.VerticalOffset >= scroll.ScrollableHeight - 24;
        if (!shown.TryGetValue(line.Id, out var caption))
        {
            caption = new CaptionLine(line.Speaker, sameSpeaker: newest?.Speaker == line.Speaker, layout.FontSize);
            if (newest is not null) newest.Current = false;
            newest = caption;
            shown[line.Id] = caption;
            lines.Children.Add(caption);
            if (lines.Children.Count > MostLines)
            {
                var oldest = shown.First();
                lines.Children.Remove(oldest.Value);
                shown.Remove(oldest.Key);
            }
        }
        caption.Text = line.Text;
        lastSpeech = DateTime.UtcNow;
        Refresh();
        // Someone who scrolled up to read is left where they are.
        if (following) scroll.ScrollToEnd();
    }

    private void ShowBar(bool visible)
    {
        if (visible == clock.IsEnabled) return;
        if (visible)
        {
            clock.Start();
            Show();
            Look.Fade(bar, 1);
        }
        else
        {
            clock.Stop();
            Hide();
            bar.BeginAnimation(OpacityProperty, null);
            bar.Opacity = 0;
        }
    }

    private void Dismiss()
    {
        dismissed = true;
        reviewing = false;
        Refresh();
    }

    private void Resize(double by) => Change(layout with { FontSize = Math.Clamp(layout.FontSize + by, CaptionLayout.MinFont, CaptionLayout.MaxFont) });

    private void Change(CaptionLayout changed)
    {
        layout = changed;
        // Folding a bar opened from the main window is also done reading it.
        if (!layout.Expanded) reviewing = reviewing && !recording().IsRecording;
        layout.Save(layoutPath);
        ApplyLayout();
    }

    private void ApplyLayout()
    {
        var (center, bottom, width) = layout.Place(SystemParameters.WorkArea, Desktop);
        Width = width + 2 * ShadowRoom;
        Height = StageHeight;
        Left = center - Width / 2;
        Top = bottom - Height + ShadowRoom;
        foreach (var caption in shown.Values) caption.Size = layout.FontSize;
        // Three lines to follow a conversation; the whole stage to read it back.
        scroll.MaxHeight = Reading ? StageHeight - 2 * ShadowRoom - 60 : Math.Ceiling(layout.FontSize * CaptionLine.Leading) * 3 + 8;
        scroll.VerticalScrollBarVisibility = Reading ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        scroll.ScrollToEnd();
        Label(expand, layout.Expanded ? "\uE70D" : "\uE70E", layout.Expanded
            ? T("Show only the latest words", "Показывать только последние слова")
            : T("Show everything said so far", "Показать всё сказанное"));
        Label(sharing, layout.Private ? "\uED1A" : "\uE7B3", layout.Private
            ? T("Hidden from screen sharing and screenshots. Click to let others see it.", "Не видно при показе экрана и на снимках. Нажмите, чтобы было видно.")
            : T("Visible in screen sharing. Click to hide it from others.", "Видно при показе экрана. Нажмите, чтобы скрыть."));
        ApplyPrivacy();
    }

    private static void Label(Button button, string glyph, string name)
    {
        button.Content = glyph;
        button.ToolTip = name;
        System.Windows.Automation.AutomationProperties.SetName(button, name);
    }

    private void ApplyPrivacy()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != 0) SetWindowDisplayAffinity(handle, layout.Private ? ExcludeFromCapture : 0u);
    }

    private static Rect Desktop => new(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
        SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);

    private void OnDisplaysChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(ApplyLayout);

    // MARK: moving and widening

    private void StartDrag(object sender, MouseButtonEventArgs args)
    {
        if (args.ClickCount == 2)
        {
            Change(layout with { Center = null, Bottom = null });
            return;
        }
        drag = (PointToScreen(args.GetPosition(this)), Left, Top);
        bar.CaptureMouse();
    }

    private void Drag(object sender, MouseEventArgs args)
    {
        if (drag is not { } from) return;
        // The cursor is in pixels and the window in units, which differ on a scaled screen.
        var scale = VisualTreeHelper.GetDpi(this);
        var now = PointToScreen(args.GetPosition(this));
        Left = from.Left + (now.X - from.Cursor.X) / scale.DpiScaleX;
        Top = from.Top + (now.Y - from.Cursor.Y) / scale.DpiScaleY;
    }

    private void EndDrag()
    {
        if (drag is not { } from) return;
        drag = null;
        bar.ReleaseMouseCapture();
        if (Math.Abs(Left - from.Left) < 1 && Math.Abs(Top - from.Top) < 1) return;
        Change(layout with { Center = Left + Width / 2, Bottom = Top + Height - ShadowRoom });
    }

    /// <summary>A side of the bar; pulling it widens the bar about its middle, so centred captions stay centred.</summary>
    private Thumb Edge(HorizontalAlignment side, int direction)
    {
        var edge = new Thumb
        {
            Width = 8,
            HorizontalAlignment = side,
            Cursor = Cursors.SizeWE,
            Focusable = false,
            Template = new ControlTemplate(typeof(Thumb)) { VisualTree = TransparentPlate() },
        };
        edge.DragDelta += (_, args) =>
        {
            var width = Math.Clamp(Width - 2 * ShadowRoom + 2 * direction * args.HorizontalChange, CaptionLayout.MinWidth, CaptionLayout.MaxWidth);
            var middle = Left + Width / 2;
            Width = width + 2 * ShadowRoom;
            Left = middle - Width / 2;
        };
        edge.DragCompleted += (_, _) => Change(layout with { Width = Width - 2 * ShadowRoom });
        return edge;
    }

    private static FrameworkElementFactory TransparentPlate()
    {
        var plate = new FrameworkElementFactory(typeof(Border));
        plate.SetValue(Border.BackgroundProperty, System.Windows.Media.Brushes.Transparent);
        return plate;
    }

    private static Button Tool(string glyph, string name, Action onClick)
    {
        var button = Look.Icon(glyph, name, onClick, "CaptionButton");
        button.Focusable = false;
        return button;
    }

    /// <summary>"Me" and "Them": the transcript's own labels, with a capital because here they stand alone.</summary>
    internal static string Named(string speaker)
    {
        var label = SpeakerLabels.Display(speaker);
        return label.Length == 0 ? label : char.ToUpper(label[0], Culture) + label[1..];
    }

    private static TextBlock Words(double size, uint colour, FontWeight? weight = null) => new()
    {
        FontSize = size,
        FontWeight = weight ?? FontWeights.Normal,
        Foreground = Look.Solid(colour),
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private const int ExtendedStyle = -20;
    private const nint NoActivate = 0x08000000;
    private const nint ToolWindow = 0x00000080;
    private const uint ExcludeFromCapture = 0x11;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    [StructLayout(LayoutKind.Sequential)]
    private struct BlurBehind
    {
        public int Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Enable;
        public nint Region;
        [MarshalAs(UnmanagedType.Bool)] public bool OnMaximized;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmEnableBlurBehindWindow(nint window, ref BlurBehind blur);

    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint window, nint region, bool redraw);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);

    /// <summary>One turn: who, in their colour, and what they said. Turns before the current one step back.</summary>
    private sealed class CaptionLine : Grid
    {
        public const double Leading = 1.36;
        private readonly TextBlock who;
        private readonly TextBlock words = Words(19, 0xFFFFFFFF);

        public CaptionLine(string speaker, bool sameSpeaker, double size)
        {
            Speaker = speaker;
            Margin = new Thickness(0, 2, 8, 2);
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 62 });
            ColumnDefinitions.Add(new ColumnDefinition());
            who = Words(12, speaker == SpeakerLabels.Me ? 0xFF5AD7E8 : 0xFFB3A7FF, FontWeights.SemiBold);
            // Said once per turn: a name on every line of one person's speech is noise.
            who.Text = sameSpeaker ? "" : Named(speaker);
            who.VerticalAlignment = VerticalAlignment.Top;
            who.Margin = new Thickness(0, 0, 12, 0);
            words.TextWrapping = TextWrapping.Wrap;
            words.TextTrimming = TextTrimming.None;
            words.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            SetColumn(words, 1);
            Children.Add(who);
            Children.Add(words);
            Size = size;
        }

        public string Speaker { get; }
        public string Text { set => words.Text = value; }
        public bool Current { set => Look.Fade(this, value ? 1 : 0.6); }

        public double Size
        {
            set
            {
                words.FontSize = value;
                words.LineHeight = Math.Ceiling(value * Leading);
                // The name's baseline sits on the first line's.
                who.Padding = new Thickness(0, Math.Max(0, words.LineHeight * 0.76 - 12), 0, 0);
            }
        }
    }
}
