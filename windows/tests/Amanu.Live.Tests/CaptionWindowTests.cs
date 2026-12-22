using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Amanu.App;
using Amanu.Core.Configuration;
using Amanu.Core.Processing;
using Amanu.Core.Recording;
using Amanu.Core.Sessions;
using Xunit;

namespace Amanu.Live.Tests;

public sealed class CaptionWindowTests
{
    private static readonly RecordingState Recording = new(true, false, DateTimeOffset.Now, null, SessionTrigger.Manual, null);

    [Fact]
    public void The_bar_comes_up_with_a_recording_at_the_bottom_of_the_screen_without_taking_the_focus() => WithBar((window, set, _) =>
    {
        Assert.False(window.IsVisible);
        set(Recording);
        Assert.True(window.IsVisible);
        Assert.True(window.Topmost);
        Assert.False(window.IsActive);
        var handle = new WindowInteropHelper(window).Handle;
        Assert.Equal(0x08000080, GetWindowLongPtr(handle, -20) & 0x08000080); // No activation, no Alt+Tab.
        Assert.True(GetWindowDisplayAffinity(handle, out var affinity));
        Assert.Equal(0x11u, affinity); // Not in screen sharing.
        var area = SystemParameters.WorkArea;
        Assert.Equal(area.Left + area.Width / 2, window.Left + window.Width / 2, 1.0);
        window.UpdateLayout();
        var bar = (FrameworkElement)window.Content;
        var bottom = window.Top + bar.TranslatePoint(new Point(0, bar.ActualHeight), window).Y;
        Assert.InRange(bottom, area.Bottom - CaptionLayout.Gap - 1, area.Bottom);
    });

    [Fact]
    public void Captions_update_in_place_survive_the_stop_and_start_afresh_with_the_next_recording() => WithBar((window, set, _) =>
    {
        set(Recording);
        window.Append(Line(1, "Hel"));
        window.Append(Line(1, "Hello there"));
        window.Append(Line(2, "Hi"));
        Assert.Equal(2, Lines(window).Children.Count);
        set(RecordingState.Ready);
        Assert.True(window.IsVisible); // The last words are still on their way.
        window.Append(Line(3, "Bye"));
        Assert.Equal(3, Lines(window).Children.Count);
        set(Recording);
        Assert.Empty(Lines(window).Children);
    });

    [Fact]
    public void Hidden_captions_stay_hidden_while_speech_goes_on_and_can_be_brought_back() => WithBar((window, set, _) =>
    {
        set(Recording);
        window.Append(Line(1, "Hello"));
        window.Close(); // The person's close only hides.
        Assert.False(window.IsVisible);
        window.Append(Line(2, "Still talking"));
        Assert.False(window.IsVisible);
        Assert.True(window.CanReopen);
        window.Reopen();
        Assert.True(window.IsVisible);
        Assert.Equal(2, Lines(window).Children.Count);
    });

    [Fact]
    public void Switching_live_captions_off_takes_the_bar_away_during_a_recording() => WithBar((window, set, runtime) =>
    {
        set(Recording);
        Assert.True(window.IsVisible);
        runtime.Update(settings => settings.LiveTranscription.Enabled = false);
        window.Refresh();
        Assert.False(window.IsVisible);
    });

    private static LiveLine Line(long id, string text) => new(id, TimeSpan.Zero, SpeakerLabels.Me, text, false, 0);

    private static StackPanel Lines(CaptionWindow window) =>
        (StackPanel)typeof(CaptionWindow).GetField("lines", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    private static void WithBar(Action<CaptionWindow, Action<RecordingState>, AmanuRuntime> test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "amanu-caption-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var settings = AppSettings.CreateConservative(root);
                settings.RecordingsDirectory = Path.Combine(root, "recordings");
                settings.Transcription.Enabled = settings.LiveTranscription.Enabled = true;
                File.WriteAllText(Path.Combine(root, "config.json"), System.Text.Json.JsonSerializer.Serialize(settings, AppSettings.JsonOptions));
                var store = new AppSettingsStore(Path.Combine(root, "config.json"), root);
                var runtime = (AmanuRuntime)typeof(AmanuRuntime).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
                    .Invoke([store, store.Load(), root]);
                var state = RecordingState.Ready;
                var window = new CaptionWindow(runtime, () => state);
                try { test(window, next => { state = next; window.Refresh(); }, runtime); }
                finally
                {
                    window.AllowClose();
                    runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
            catch (Exception exception) { error = exception; }
            finally { Directory.Delete(root, true); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "The caption bar test did not finish.");
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);

    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
}
