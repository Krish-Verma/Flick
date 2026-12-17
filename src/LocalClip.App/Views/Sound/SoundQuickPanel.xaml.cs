using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using System.Windows.Shell;
using LocalClip.App.Services;
using LocalClip.App.Services.Sound;
using LocalClip.Core.Sound;

namespace LocalClip.App.Views.Sound;

/// <summary>
/// The Sound quick panel that opens from a left-click on Flick's tray icon: output devices,
/// output and microphone levels, paired Bluetooth headphones with Connect and AirPods battery,
/// and per-app volume. It is a viewer of the <see cref="SoundModule"/> while open and is closed
/// and released as soon as it loses focus, so it costs nothing while hidden.
/// </summary>
public partial class SoundQuickPanel : Window
{
    public const string ViewerKey = "quick-panel";
    public const int MaximumApps = 6;
    private readonly SoundModule _module;
    private readonly LatestValueSender _output;
    private readonly LatestValueSender _input;
    private bool _presenting;
    private bool _closing;

    public SoundQuickPanel(SoundModule module)
    {
        _module = module ?? throw new ArgumentNullException(nameof(module));
        InitializeComponent();
        _output = new LatestValueSender(value => _module.SetVolumeAsync(SoundFlow.Output, value));
        _input = new LatestValueSender(value => _module.SetVolumeAsync(SoundFlow.Input, value));
        bool acrylic = FlickBackdropService.CanUseAcrylic;
        if (acrylic)
        {
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(-1),
                UseAeroCaptionButtons = false, CornerRadius = new CornerRadius(0)
            });
        }
        else AllowsTransparency = true;
        SourceInitialized += (_, _) =>
        {
            if (!(acrylic && FlickBackdropService.TryApplyAcrylic(this)))
            {
                if (!acrylic)
                {
                    Background = System.Windows.Media.Brushes.Transparent;
                    PanelRoot.CornerRadius = (CornerRadius)FindResource("Flick.Radius.Card");
                }
                else
                {
                    Background = (Brush)FindResource("Flick.Brush.SurfaceSolid");
                }
                PanelRoot.Background = (Brush)FindResource("Flick.Brush.SurfaceSolid");
                PanelRoot.BorderBrush = (Brush)FindResource("Flick.Brush.BorderStrong");
                PanelRoot.BorderThickness = new Thickness(1);
            }
        };
        // A first guess before the content is measured; Loaded places it exactly before the first frame.
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 12;
        Top = area.Bottom - 520 - 12;
        Loaded += (_, _) => PlaceNearTray();
        SizeChanged += (_, _) => PlaceNearTray();
        Deactivated += (_, _) => CloseSoon();
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; CloseSoon(); } };
        _module.Changed += OnSnapshot;
        _module.Notice += OnNotice;
        _module.AddViewer(ViewerKey);
        Present(_module.Snapshot);
    }

    /// <summary>"Sound settings": open Flick at Settings → Sound.</summary>
    public event Action? SettingsRequested;

    /// <summary>Opens Windows Settings at a page. The shell supplies it.</summary>
    public Action<string>? OpenWindowsSettings { get; init; }

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        _module.Changed -= OnSnapshot;
        _module.Notice -= OnNotice;
        _module.RemoveViewer(ViewerKey);
        base.OnClosed(e);
    }

    private void CloseSoon()
    {
        if (_closing) return;
        _closing = true;
        // After the click that deactivated us has been handled.
        Dispatcher.BeginInvoke(new Action(Close));
    }

    /// <summary>Above the taskbar's tray corner of the primary work area (or below it for a top taskbar).</summary>
    private void PlaceNearTray()
    {
        var area = SystemParameters.WorkArea;
        MaxHeight = Math.Max(260, Math.Min(640, area.Height - 24));
        double screenHeight = SystemParameters.PrimaryScreenHeight;
        double screenWidth = SystemParameters.PrimaryScreenWidth;
        const double gap = 12;
        double left = area.Left > 0 && area.Right >= screenWidth ? area.Left + gap : area.Right - ActualWidth - gap;
        double top = area.Top > 0 && area.Bottom >= screenHeight ? area.Top + gap : area.Bottom - ActualHeight - gap;
        Left = Math.Max(area.Left + gap, Math.Min(left, area.Right - ActualWidth - gap));
        Top = Math.Max(area.Top + gap, Math.Min(top, area.Bottom - ActualHeight - gap));
    }

    private void OnSnapshot()
    {
        if (!_closing) Present(_module.Snapshot);
    }

    private void OnNotice(string message)
    {
        if (!_closing) TxtStatus.Text = message;
    }

    private void Present(SoundSnapshot snapshot)
    {
        _presenting = true;
        try
        {
            PresentOutputs(snapshot);
            PresentLevel(snapshot.Output, SldOutput, TxtOutput, IcoOutputMute, BtnOutputMute, "Flick.Icon.Geometry.Speaker", "output", _output);
            PresentLevel(snapshot.Input, SldInput, TxtInput, IcoInputMute, BtnInputMute, "Flick.Icon.Geometry.Mic", "microphone", _input);
            TxtInputName.Text = snapshot.DefaultInput?.Name ?? "No microphone";
            PresentBluetooth(snapshot);
            PresentApps(snapshot);
        }
        finally { _presenting = false; }
    }

    private void PresentOutputs(SoundSnapshot snapshot)
    {
        OutputList.Children.Clear();
        if (snapshot.Outputs.Count == 0)
        {
            OutputList.Children.Add(new TextBlock { Text = "No output devices", Style = (Style)FindResource("Flick.Text.Caption") });
            return;
        }
        foreach (var device in snapshot.Outputs)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var check = new ContentControl
            {
                Style = (Style)FindResource("Flick.Icon"), Content = FindResource("Flick.Icon.Geometry.Check"),
                Width = 14, Height = 14, Visibility = device.IsDefault ? Visibility.Visible : Visibility.Hidden,
                Foreground = (Brush)FindResource("Flick.Brush.Accent"),
            };
            var name = new TextBlock
            {
                Text = device.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)FindResource(device.IsDefault ? "Flick.Text.BodyStrong" : "Flick.Text.Body"),
            };
            Grid.SetColumn(name, 1);
            row.Children.Add(check);
            row.Children.Add(name);
            var button = new Button
            {
                Style = (Style)FindResource("Flick.Button.Subtle"), Content = row, Tag = device,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(0, 0, 0, 2),
            };
            System.Windows.Automation.AutomationProperties.SetName(button,
                device.Name + (device.IsDefault ? ", current output" : ""));
            button.Click += Output_Click;
            OutputList.Children.Add(button);
        }
    }

    private void PresentLevel(EndpointLevel? level, Slider slider, TextBlock text, ContentControl icon, Button mute,
        string iconKey, string noun, LatestValueSender sender)
    {
        slider.IsEnabled = mute.IsEnabled = level != null;
        if (level is not { } value) { slider.Opacity = 0.55; text.Text = ""; return; }
        if (!sender.IsSending) slider.Value = SoundDeviceModel.Percent(value.Volume);
        slider.Opacity = value.Muted ? 0.55 : 1;
        text.Text = value.Muted ? "Muted" : SoundDeviceModel.Percent(value.Volume) + "%";
        icon.Content = FindResource(value.Muted ? "Flick.Icon.Geometry.Mute" : iconKey);
        System.Windows.Automation.AutomationProperties.SetName(mute, (value.Muted ? "Unmute " : "Mute ") + noun);
    }

    private void PresentBluetooth(SoundSnapshot snapshot)
    {
        BluetoothList.Children.Clear();
        if (snapshot.Bluetooth.Count == 0)
        {
            BluetoothList.Children.Add(new TextBlock
            {
                Text = "No Bluetooth headphones paired", Style = (Style)FindResource("Flick.Text.Caption"), Margin = new Thickness(0, 0, 0, 4)
            });
            return;
        }
        var owner = snapshot.BatteryOwner;
        foreach (var device in snapshot.Bluetooth)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = new ContentControl
            {
                Style = (Style)FindResource("Flick.Icon"),
                Content = FindResource(device.IsConnected ? "Flick.Icon.Geometry.Headphones" : "Flick.Icon.Geometry.Bluetooth"),
                Margin = new Thickness(2, 0, 10, 0),
                Foreground = (Brush)FindResource(device.IsConnected ? "Flick.Brush.Accent" : "Flick.Brush.Text3"),
            };
            string detail = device.IsConnected ? "Connected" : "Not connected";
            if (owner != null && owner.ContainerId == device.ContainerId && snapshot.Battery is { } battery)
                detail = AirPodsAdvertisement.Describe(battery);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = device.Name, Style = (Style)FindResource("Flick.Text.Body"), TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock { Text = detail, Style = (Style)FindResource("Flick.Text.Caption"), TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(text, 1);
            bool busy = _module.IsConnecting(device.ContainerId);
            if (busy) detail = device.IsConnected ? "Disconnecting…" : "Connecting…";
            ((TextBlock)text.Children[1]).Text = detail;
            var button = new Button
            {
                Content = device.IsConnected ? "Disconnect" : "Connect", Tag = device, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0), IsEnabled = !busy,
            };
            if (device.IsConnected) button.Style = (Style)FindResource("Flick.Button.Subtle");
            System.Windows.Automation.AutomationProperties.SetName(button, (device.IsConnected ? "Disconnect " : "Connect ") + device.Name);
            button.Click += Connection_Click;
            Grid.SetColumn(button, 2);
            grid.Children.Add(icon);
            grid.Children.Add(text);
            grid.Children.Add(button);
            BluetoothList.Children.Add(grid);
        }
        if (snapshot.Battery is { } nearby && owner == null)
            BluetoothList.Children.Add(new TextBlock
            {
                Text = nearby.Model + " nearby · " + AirPodsAdvertisement.Describe(nearby), Style = (Style)FindResource("Flick.Text.Caption")
            });
    }

    private void PresentApps(SoundSnapshot snapshot)
    {
        var apps = snapshot.Apps.Where(app => !app.IsSystemSounds).Take(MaximumApps).ToList();
        // Same apps as on screen: update in place, so a slider being dragged isn't replaced.
        var rows = AppsList.Children.OfType<Grid>().ToList();
        if (rows.Count == apps.Count && rows.Count > 0 &&
            rows.Select(row => (row.Tag as AudioAppSession)?.ProcessId).SequenceEqual(apps.Select(app => (int?)app.ProcessId)))
        {
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].Tag = apps[i];
                if (rows[i].Children[0] is TextBlock title)
                {
                    title.Text = apps[i].Name;
                    title.Opacity = apps[i].Muted ? 0.6 : 1;
                }
                if (rows[i].Children[1] is Slider slider)
                {
                    if (!slider.IsMouseCaptureWithin && !slider.IsKeyboardFocusWithin)
                        slider.Value = SoundDeviceModel.Percent(apps[i].Volume);
                    slider.Opacity = apps[i].Muted ? 0.55 : 1;
                }
            }
            return;
        }
        AppsList.Children.Clear();
        TxtAppsHeading.Visibility = AppsList.Visibility = apps.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var app in apps)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 4), Tag = app };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var name = new TextBlock
            {
                Text = app.Name, Style = (Style)FindResource("Flick.Text.Body"), TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center, Opacity = app.Muted ? 0.6 : 1,
            };
            var slider = new Slider
            {
                Style = (Style)FindResource("Flick.Slider"), Minimum = 0, Maximum = 100, Value = SoundDeviceModel.Percent(app.Volume),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Tag = app,
                Opacity = app.Muted ? 0.55 : 1,
            };
            System.Windows.Automation.AutomationProperties.SetName(slider, app.Name + " volume");
            var sender = new LatestValueSender(value => _module.SetAppVolumeAsync((grid.Tag as AudioAppSession) ?? app, value));
            slider.ValueChanged += (_, e) => { if (!_presenting) sender.Post((float)(e.NewValue / 100d)); };
            Grid.SetColumn(slider, 1);
            grid.Children.Add(name);
            grid.Children.Add(slider);
            AppsList.Children.Add(grid);
        }
    }

    private async void Output_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SoundEndpoint device } || device.IsDefault) return;
        var result = await _module.SetDefaultAsync(device.Id);
        if (!_closing) TxtStatus.Text = result.Succeeded ? "Output: " + device.Name : result.Message;
    }

    private void Output_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_presenting) return;
        TxtOutput.Text = (int)Math.Round(e.NewValue) + "%";
        _output.Post((float)(e.NewValue / 100d));
    }

    private void Input_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_presenting) return;
        TxtInput.Text = (int)Math.Round(e.NewValue) + "%";
        _input.Post((float)(e.NewValue / 100d));
    }

    private async void OutputMute_Click(object sender, RoutedEventArgs e)
    {
        if (_module.Snapshot.Output is { } level) await _module.SetMuteAsync(SoundFlow.Output, !level.Muted);
    }

    private async void InputMute_Click(object sender, RoutedEventArgs e)
    {
        if (_module.Snapshot.Input is { } level) await _module.SetMuteAsync(SoundFlow.Input, !level.Muted);
    }

    private async void Connection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BluetoothAudioDevice device }) return;
        var result = await _module.SetConnectionAsync(device, !device.IsConnected);
        if (_closing) return;
        TxtStatus.Text = result.Succeeded ? result.Message + " " + device.Name : result.Message;
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        SettingsRequested?.Invoke();
        CloseSoon();
    }

    private void Pair_Click(object sender, RoutedEventArgs e)
    {
        OpenWindowsSettings?.Invoke("ms-settings:bluetooth");
        CloseSoon();
    }
}
