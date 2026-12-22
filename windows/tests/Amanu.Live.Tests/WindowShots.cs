using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Amanu.App;
using Amanu.Core.Configuration;
using Amanu.Core.Processing;
using Amanu.Core.Recording;
using Amanu.Core.Sessions;
using Xunit;

namespace Amanu.Live.Tests;

/// <summary>
/// Renders the windows to PNG in both themes, to be looked at. It asserts nothing
/// and runs only when AMANU_SHOTS names a folder; see docs/testing/window-shots.md
/// for why the macOS app has the same. Run it alone: it starts the one Application
/// a process may have.
/// </summary>
public sealed class WindowShots
{
    [Fact]
    public void Render()
    {
        if (Environment.GetEnvironmentVariable("AMANU_SHOTS") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        Exception? failure = null;
        var thread = new Thread(() => { try { Shoot(folder); } catch (Exception exception) { failure = exception; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(90)), "The pictures did not finish.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void Shoot(string folder)
    {
        // Never the app's own App: constructing it runs its startup, which opens the
        // person's real settings, or rings the Amanu they have running.
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Amanu;component/Styles.xaml") });
        var root = Path.Combine(Path.GetTempPath(), "amanu-shots", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var settings = AppSettings.CreateConservative(root);
        settings.RecordingsDirectory = Path.Combine(root, "recordings");
        settings.Transcription.Engine = "auto";
        settings.LiveTranscription.Enabled = settings.Transcription.Enabled = true;
        File.WriteAllText(Path.Combine(root, "config.json"), System.Text.Json.JsonSerializer.Serialize(settings, AppSettings.JsonOptions));
        var store = new AppSettingsStore(Path.Combine(root, "config.json"), root);
        var runtime = (AmanuRuntime)typeof(AmanuRuntime).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([store, store.Load(), root]);
        var recording = new RecordingState(true, false, DateTimeOffset.Now.AddSeconds(-754), root, SessionTrigger.Manual, null);
        foreach (var dark in new[] { true, false })
        {
            Look.Show(app, new AppearanceSettings { Theme = dark ? "dark" : "light" });
            var theme = dark ? "dark" : "light";

            var now = RecordingState.Ready;
            var captions = new CaptionWindow(runtime, () => now);
            var main = new StatusWindow(runtime, captions, () => now);
            main.Show();
            main.ShowRecent(Meetings());
            Save(main, folder, $"main-idle-{theme}");
            now = recording;
            main.Refresh();
            for (var index = 0; index < 80; index++)
                main.Hear(Math.Abs(Math.Sin(index / 5.0)) * (index % 23 < 14 ? 0.9 : 0.05), Math.Abs(Math.Cos(index / 7.0)) * (index % 31 < 16 ? 0.05 : 0.8));
            main.ShowProcessing(new ProcessingStatus(root, "transcribing", "Transcribing · part 3 of 8", true, 0.4));
            Save(main, folder, $"main-recording-{theme}");
            main.Width = 900;
            main.ShowRecent(Meetings());
            Save(main, folder, $"main-wide-{theme}");
            main.AllowClose();
            main.Close();

            if (dark)
            {
                captions.Refresh();
                Save(captions, folder, "captions-waiting", Brushes.SteelBlue);
                foreach (var line in Lines()) captions.Append(line);
                Save(captions, folder, "captions-talking", Brushes.White);
                typeof(CaptionWindow).GetMethod("Change", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(captions, [new CaptionLayout { Expanded = true }]);
                Save(captions, folder, "captions-open", Brushes.SteelBlue);
                Photograph(captions, folder);
                File.Delete(Path.Combine(root, "captions.json"));
            }
            captions.AllowClose();

            foreach (var (name, window) in new (string, Window)[]
            {
                ("recordings", new RecordingsWindow(runtime)), ("settings", new SettingsWindow(runtime)), ("setup", new SetupWindow(runtime)), ("about", new AboutWindow()),
            })
            {
                window.Show();
                Save(window, folder, $"{name}-{theme}");
                window.Close();
            }
        }
        // One pair of windows through every theme, the way a person sees them change.
        var state = recording;
        var bar = new CaptionWindow(runtime, () => state);
        var home = new StatusWindow(runtime, bar, () => state);
        var look = new SettingsWindow(runtime);
        home.Show();
        home.ShowRecent(Meetings());
        look.ShowTab(1);
        look.Show();
        var form = (AppearanceForm)typeof(SettingsWindow).GetField("appearance", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(look)!;
        foreach (var id in AppearanceSettings.Themes)
        {
            form.Choose(id);
            home.Refresh();
            for (var index = 0; index < 60; index++) home.Hear(Math.Abs(Math.Sin(index / 5.0)) * 0.8, Math.Abs(Math.Cos(index / 7.0)) * 0.6);
            Save(home, folder, $"theme-{id}");
            if (id == "custom") look.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (id is "dusk" or "mint" or "custom") Save(look, folder, $"appearance-{id}");
        }
        look.Close();
        home.AllowClose();
        home.Close();
        bar.AllowClose();
        runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
        app.Shutdown();
        Directory.Delete(root, true);
    }

    /// <summary>
    /// The bar as the screen shows it, which a rendering cannot tell: over a
    /// backdrop of this test's own, so nothing else on the screen is in the picture.
    /// </summary>
    private static void Photograph(CaptionWindow captions, string folder)
    {
        var back = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowActivated = false, ShowInTaskbar = false, Topmost = true,
            Left = captions.Left, Top = captions.Top + 100, Width = captions.Width, Height = captions.Height - 100,
            Background = new LinearGradientBrush(Colors.Orange, Colors.SeaGreen, 0),
        };
        back.Show();
        var change = typeof(CaptionWindow).GetMethod("Change", BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (var hidden in new[] { false, true })
        {
            change.Invoke(captions, [new CaptionLayout { Private = hidden }]);
            captions.Topmost = false;
            captions.Topmost = true;
            Wait();
            var scale = VisualTreeHelper.GetDpi(back);
            using var picture = new System.Drawing.Bitmap((int)(back.Width * scale.DpiScaleX), (int)(back.Height * scale.DpiScaleY));
            using (var drawing = System.Drawing.Graphics.FromImage(picture))
                drawing.CopyFromScreen((int)(back.Left * scale.DpiScaleX), (int)(back.Top * scale.DpiScaleY), 0, 0, picture.Size);
            picture.Save(Path.Combine(folder, hidden ? "screen-captions-private.png" : "screen-captions.png"));
        }
        back.Close();
    }

    private static IEnumerable<LiveLine> Lines()
    {
        yield return new(1, TimeSpan.Zero, SpeakerLabels.Them, "Good morning everyone, shall we start with the release plan?", true, 0);
        yield return new(2, TimeSpan.Zero, SpeakerLabels.Me, "Yes. The installer is ready, and the tests passed last night.", true, 0);
        yield return new(3, TimeSpan.Zero, SpeakerLabels.Them, "Great. Then the only open point is the translation, which needs one more day because two screens changed on Friday.", true, 0);
        yield return new(4, TimeSpan.Zero, SpeakerLabels.Them, "Can you send me the list before lunch?", false, 0);
    }

    private static SessionListItem[] Meetings()
    {
        SessionListItem One(string title, double hoursAgo, int minutes, ProcessingStep transcript, ProcessingStep summary) => new(@"C:\none", title,
            DateTimeOffset.Now.AddHours(-hoursAgo), minutes * 60, "manual", "parakeet", transcript, ProcessingStep.Done, summary, 0, true);
        return
        [
            One("Weekly planning", 1, 42, ProcessingStep.Done, ProcessingStep.Pending),
            One("Design review with the mobile team about the new onboarding", 4, 61, ProcessingStep.Done, ProcessingStep.Done),
            One("Slack huddle", 26, 12, ProcessingStep.Failed, ProcessingStep.Pending),
            One("Customer call", 30, 33, ProcessingStep.Done, ProcessingStep.Done),
            One("Retrospective", 75, 55, ProcessingStep.Done, ProcessingStep.Done),
            One("Interview", 99, 47, ProcessingStep.Done, ProcessingStep.Done),
        ];
    }

    /// <summary>Lets layout, loading and the fades finish before looking.</summary>
    private static void Wait()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Save(Window window, string folder, string name, Brush? behind = null)
    {
        Wait();
        var visual = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        var size = new Size(window.ActualWidth, window.ActualHeight);
        var picture = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        if (behind is not null)
        {
            var ground = new DrawingVisual();
            using (var drawing = ground.RenderOpen()) drawing.DrawRectangle(behind, null, new Rect(size));
            picture.Render(ground);
        }
        picture.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(picture));
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(file);
    }
}
