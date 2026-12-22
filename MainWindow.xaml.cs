using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using NAudio.CoreAudioApi;

namespace Mixer;

public partial class MainWindow : Window
{
    public ObservableCollection<DeviceItem> Inputs { get; } = [];
    public ObservableCollection<DeviceItem> Outputs { get; } = [];
    readonly Config config = Config.Load();
    readonly Engine engine;
    readonly DeviceWatcher watcher = new();
    readonly List<(Meter View, Channel Channel)> meters = [];
    readonly DispatcherTimer frame = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly Stopwatch time = Stopwatch.StartNew();
    bool dirty, polling, loaded;
    ObservableCollection<Profile> profiles = [];
    ObservableCollection<Voice> voices = [];
    readonly System.Media.SoundPlayer player = new();
    Strip Me => config.Strips[0]; // the voice page and profiles control the first input

    public MainWindow()
    {
        engine = new Engine(config);
        var (ins, outs) = Engine.ListDevices();
        if (config.Strips.All(s => s.DeviceId == null) && config.Buses.All(b => b.DeviceId == null))
        {
            // First run: show live meters, but play nothing until the user picks an output.
            config.Strips[0].DeviceId = Engine.DefaultDevice(DataFlow.Capture);
            if (Engine.DefaultDevice(DataFlow.Render) is { } d) config.Strips[2].DeviceId = Engine.LoopPrefix + d;
        }
        Merge(Inputs, ins, config.Strips); Merge(Outputs, outs, config.Buses);
        InitializeComponent();
        BufferBox.SelectedIndex = config.BufferMs switch { <= 15 => 0, <= 30 => 1, _ => 2 };
        StripList.ItemsSource = config.Strips; BusList.ItemsSource = config.Buses;
        VoicePage.DataContext = Me;
        VoiceMeter.DataContext = Me; meters.Add((VoiceMeter, Me));
        HearBox.DataContext = config.Buses[0]; HearBox.SetBinding(Selector.SelectedValueProperty, new Binding(nameof(Channel.DeviceId)) { Mode = BindingMode.TwoWay });
        ParamGroups.ItemsSource = Me.P.All.GroupBy(p => p.Group).ToList();
        ProfileBox.ItemsSource = profiles = new(config.Profiles);
        voices = new(Mixer.Voice.BuiltIn.Concat(config.CustomVoices));
        var view = new ListCollectionView(voices); view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Mixer.Voice.Group)));
        VoiceList.ItemsSource = view;
        VoiceList.SelectedItem = voices.FirstOrDefault(v => v.Name == Me.VoiceName) ?? voices[0];
        AdvancedToggle.IsChecked = config.Advanced;
        ShowPages(false); ShowCable(); FillEcho();
        ProfileBox.SelectedItem = config.Profiles.FirstOrDefault(p => p.Name == config.ActiveProfile) ?? config.Profiles.FirstOrDefault(p => p.Matches(Me));
        Me.PropertyChanged += (_, _) => Dispatcher.BeginInvoke(ShowProfileState);
        ShowProfileState();
        loaded = true;

        foreach (Channel c in config.Strips.Concat<Channel>(config.Buses))
            c.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(Channel.Status) or nameof(Bus.Recording)) return;
                dirty = true;
                if (e.PropertyName == nameof(Channel.DeviceId))
                {
                    c.DeviceName = (c is Strip ? Inputs : Outputs).FirstOrDefault(d => d.Id == c.DeviceId)?.Name;
                    engine.UpdateRoutes();
                    Task.Run(engine.Sync);
                }
                else if (e.PropertyName == nameof(Strip.Solo)) engine.UpdateRoutes();
            };
        foreach (var s in config.Strips.SelectMany(s => s.Sends))
            s.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(Send.On)) return;
                dirty = true;
                engine.UpdateRoutes();
                Hint(s.On && s.Blocked ? s.Tip : null);
                ShowCable();
            };
        Hint(null);
        frame.Tick += (_, _) =>
        {
            double dt = time.Elapsed.TotalSeconds; time.Restart();
            foreach (var (v, c) in meters) v.Update(c.TakePeaks(), dt);
        };
        poll.Tick += async (_, _) => await Poll();
        frame.Start(); poll.Start();
        Task.Run(engine.Sync);
    }

    async Task Poll()
    {
        if (dirty) { dirty = false; config.Save(); }
        if (polling) return;
        polling = true;
        try
        {
            await Task.Run(engine.Sync); // reopens anything that failed or was unplugged
            if (!watcher.TakeChanged()) return;
            var (ins, outs) = await Task.Run(Engine.ListDevices);
            Merge(Inputs, ins, config.Strips); Merge(Outputs, outs, config.Buses);
            ShowCable(); FillEcho();
        }
        catch (System.Runtime.InteropServices.COMException) { } // Windows audio is restarting; try again next tick
        finally { polling = false; }
    }

    // Edits the list in place: replacing it, or dropping a device in use, would clear the user's selection.
    static void Merge(ObservableCollection<DeviceItem> list, List<DeviceItem> now, IEnumerable<Channel> users)
    {
        foreach (var c in users)
        {
            if (string.IsNullOrEmpty(c.DeviceId)) continue;
            var hit = now.FirstOrDefault(d => d.Id == c.DeviceId);
            if (hit != null) c.DeviceName = hit.Name;
            else now.Add(new(c.DeviceId, c.DeviceName ?? "Disconnected device"));
        }
        for (int i = list.Count - 1; i >= 0; i--) if (now.All(d => d.Id != list[i].Id)) list.RemoveAt(i);
        foreach (var d in now) if (list.All(x => x.Id != d.Id)) list.Add(d);
    }

    void Hint(string? text) => Message.Text = text ?? (config.Buses.All(b => b.DeviceId == null)
        ? "Press Test my voice to hear how you sound."
        : "");

    void ShowProfileState()
    {
        SaveProfileButton.IsEnabled = ProfileBox.SelectedItem is Profile p && !p.Matches(Me);
        DeleteProfileButton.IsEnabled = ProfileBox.SelectedItem != null && profiles.Count > 1;
    }

    void NewProfile(object s, RoutedEventArgs e)
    {
        if (Ask("Name this mic profile", profiles.Select(x => x.Name)) is not { } name) return;
        var p = new Profile { Name = name }; p.ReadFrom(Me);
        config.Profiles.Add(p); profiles.Add(p); ProfileBox.SelectedItem = p;
    }

    void DeleteProfile(object s, RoutedEventArgs e)
    {
        if (ProfileBox.SelectedItem is not Profile p || MessageBox.Show(this, $"Delete the profile {p.Name}?", "VoxDeck", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        config.Profiles.Remove(p); profiles.Remove(p); config.ActiveProfile = null; dirty = true;
        ProfileBox.SelectedIndex = 0;
    }

    // ---- voice changer

    void VoicePicked(object s, SelectionChangedEventArgs e)
    {
        if (VoiceList.SelectedItem is not Voice v) return;
        if (loaded)
        {
            Me.P.Apply(v.Settings, p => p.IsVoice);
            Me.VoiceName = v.Name; dirty = true;
        }
        DeleteVoiceButton.IsEnabled = v.Custom;
        VoiceHint.Text = v.Name == Mixer.Voice.Off ? "Off. Pick a voice to change how you sound."
            : $"You sound like: {v.Name}. It learns your own pitch in the first few seconds you talk.";
    }

    void NewVoice(object s, RoutedEventArgs e)
    {
        if (Ask("Name this voice", voices.Select(x => x.Name)) is not { } name) return;
        var v = new Voice { Name = name, Settings = Me.P.Read(p => p.IsVoice && p.Value != p.Default) };
        config.CustomVoices.Add(v); voices.Add(v); VoiceList.SelectedItem = v;
    }

    void DeleteVoice(object s, RoutedEventArgs e)
    {
        if (VoiceList.SelectedItem is not Voice { Custom: true } v || MessageBox.Show(this, $"Delete the voice {v.Name}?", "VoxDeck", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        VoiceList.SelectedItem = voices[0]; config.CustomVoices.Remove(v); voices.Remove(v); dirty = true;
    }

    string? Ask(string title, IEnumerable<string> taken)
    {
        var box = new TextBox { MaxLength = 24, Width = 260 };
        var ok = new Button { Content = "Save", IsDefault = true, IsEnabled = false, Margin = new(8, 0, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 14, 0, 0), Children = { cancel, ok } };
        var w = new Window { Title = title, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Background, Foreground = Foreground, Content = new StackPanel { Margin = new(18), Children = { box, row } } };
        var used = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        box.TextChanged += (_, _) => { ok.IsEnabled = box.Text.Trim() is { Length: > 0 } t && !used.Contains(t); };
        ok.Click += (_, _) => w.DialogResult = true;
        box.Loaded += (_, _) => box.Focus();
        return w.ShowDialog() == true ? box.Text.Trim() : null;
    }

    // ---- simple and advanced views

    void AdvancedClicked(object s, RoutedEventArgs e) { if (!loaded) return; config.Advanced = AdvancedToggle.IsChecked == true; dirty = true; ShowPages(false); }
    // Two buttons acting as tabs: whichever changed decides, and the pair is then set to match.
    bool switching;
    void ShowVoice(object s, RoutedEventArgs e) { if (!switching) ShowPages(false); }
    void ShowMixer(object s, RoutedEventArgs e) { if (!switching) ShowPages(true); }
    void ShowPages(bool mixer)
    {
        static Visibility V(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        bool a = config.Advanced; mixer &= a;
        AdvancedToggle.Content = a ? "Hide advanced" : "Show advanced";
        PageTabs.Visibility = ProfileTools.Visibility = AdvancedTools.Visibility = VoiceTools.Visibility = ParamGroups.Visibility = EchoSource.Visibility = V(a);
        VoicePage.Visibility = V(!mixer); MixerPage.Visibility = V(mixer);
        switching = true; VoiceTab.IsChecked = !mixer; MixerTab.IsChecked = mixer; switching = false;
    }

    void ResetParam(object s, MouseButtonEventArgs e) { if (((Slider)s).DataContext is Param p) p.Value = p.Default; e.Handled = true; }
    void PassWheel(object s, MouseWheelEventArgs e) { RightScroll.ScrollToVerticalOffset(RightScroll.VerticalOffset - e.Delta); e.Handled = true; }

    // ---- virtual mic, echo source, voice test

    DeviceItem? Cable => Outputs.FirstOrDefault(d => d.Name.Contains("VB-Audio") && d.Name.StartsWith("CABLE Input")) ?? Outputs.FirstOrDefault(d => d.Name.Contains("VB-Audio"));

    void ShowCable()
    {
        bool has = Cable != null;
        showingCable = true;
        CableToggle.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        CableGet.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        CableToggle.IsChecked = has && config.Buses[2].DeviceId == Cable!.Id && Me.Sends[2].On;
        CableText.Text = has ? "Turn this on, then choose CABLE Output as the microphone in your app." : "Other apps need a virtual mic to hear this. Install VB-Cable and restart your PC.";
        showingCable = false;
    }

    bool showingCable;
    void CableClicked(object s, RoutedEventArgs e)
    {
        if (showingCable) return;
        bool on = CableToggle.IsChecked == true;
        if (on) config.Buses[2].DeviceId = Cable?.Id;
        Me.Sends[2].On = on;
        ShowCable();
    }
    void GetCable(object s, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });

    void FillEcho()
    {
        List<DeviceItem> all = [new("", "Windows default output"), .. Outputs.Where(d => d.Id != null)];
        if (EchoBox.ItemsSource is List<DeviceItem> now && now.SequenceEqual(all)) return;
        bool was = loaded; loaded = false;
        EchoBox.ItemsSource = all; EchoBox.SelectedValue = all.Any(d => d.Id == config.EchoDeviceId) ? config.EchoDeviceId : "";
        loaded = was;
    }
    void EchoChanged(object s, SelectionChangedEventArgs e)
    {
        if (!loaded || EchoBox.SelectedValue is not string id) return;
        config.EchoDeviceId = id == "" ? null : id; dirty = true;
        Task.Run(engine.Sync);
    }

    static string TestPath => Path.Combine(Path.GetTempPath(), "voxdeck-test.wav");
    void StartTest(object s, RoutedEventArgs e)
    {
        try { player.Stop(); Engine.StartTap(Me, TestPath); Hint("Recording you now. Press again to stop and listen."); TestButton.Content = "Stop and listen"; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Hint("Couldn't record: " + x.Message); TestButton.IsChecked = false; }
    }
    void StopTest(object s, RoutedEventArgs e)
    {
        TestButton.Content = "Test my voice";
        if (Engine.StopTap(Me) is not { } file) return;
        using (var r = new NAudio.Wave.WaveFileReader(file)) if (r.Length == 0) { Hint("No sound came from the microphone."); return; }
        player.SoundLocation = file; player.Load(); player.Play();
        Hint("Playing your voice back.");
    }

    void ProfileChanged(object s, SelectionChangedEventArgs e)
    {
        if (!loaded || ProfileBox.SelectedItem is not Profile p) return; // at startup the saved knobs win over the profile
        p.ApplyTo(Me);
        config.ActiveProfile = p.Name; dirty = true;
        ShowProfileState();
        Hint($"{p.Name} is on for {Me.Name}");
    }

    void SaveProfile(object s, RoutedEventArgs e)
    {
        if (ProfileBox.SelectedItem is not Profile p) return;
        p.ReadFrom(Me);
        config.ActiveProfile = p.Name; dirty = true;
        ShowProfileState();
        Hint($"Saved to {p.Name}");
    }

    void MeterLoaded(object s, RoutedEventArgs e)
    {
        var m = (Meter)s;
        if (m.DataContext is Channel c && meters.All(x => x.View != m)) meters.Add((m, c));
    }

    void ResetFader(object s, MouseButtonEventArgs e) { ((Slider)s).Value = 0; e.Handled = true; }
    void WheelFader(object s, MouseWheelEventArgs e) { ((Slider)s).Value += Math.Sign(e.Delta); e.Handled = true; }

    void BufferChanged(object s, SelectionChangedEventArgs e)
    {
        int ms = int.Parse((string)((ComboBoxItem)BufferBox.SelectedItem).Tag);
        if (ms == config.BufferMs) return;
        config.BufferMs = ms; dirty = true;
        Task.Run(engine.Sync);
    }

    void ToggleRecord(object s, RoutedEventArgs e)
    {
        var b = (Bus)((ToggleButton)s).DataContext;
        if (((ToggleButton)s).IsChecked == b.Recording) return; // the button is only catching up with the engine
        try
        {
            if (b.Recording) Hint("Saved " + Path.GetFileName(engine.StopRecording(b)) + " in Music\\VoxDeck Recordings");
            else { engine.StartRecording(b); Hint($"Recording {b.Name}"); }
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Hint("Couldn't record: " + x.Message); }
        ((ToggleButton)s).GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateTarget();
    }

    void OpenRecordings(object s, RoutedEventArgs e)
    {
        Directory.CreateDirectory(Engine.RecordingFolder);
        Process.Start(new ProcessStartInfo(Engine.RecordingFolder) { UseShellExecute = true });
    }
    void OpenAppVolume(object s, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true });

    protected override void OnClosed(EventArgs e)
    {
        frame.Stop(); poll.Stop(); player.Stop();
        Engine.StopTap(Me);
        config.Save();
        watcher.Dispose();
        engine.Dispose();
        base.OnClosed(e);
    }
}
