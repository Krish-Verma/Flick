using System;
using System.Windows.Controls;
using LocalClip.Core.Rules;
using Brush = System.Windows.Media.Brush;

namespace LocalClip.App.Views.Components;

/// <summary>
/// Two bars for game and microphone peak levels (spec 5.1 mini meters). A bar is Success
/// while it carries signal and Text3 when quiet. Heights are set directly; there is no
/// animation and no timer. Callers coalesce updates (the helper sends 10 per second).
/// </summary>
public partial class LevelMeter : UserControl
{
    private const double MinBar = 2, MaxBar = 14, SignalFill = 0.08;
    private bool? _gameSignal, _micSignal;

    public LevelMeter() => InitializeComponent();

    /// <summary>Peak levels in dBFS (negative infinity or NaN for no signal).</summary>
    public void SetLevels(float gameDb, float micDb)
    {
        Apply(GameBar, ShellPresentation.MeterFill(gameDb), ref _gameSignal);
        Apply(MicBar, ShellPresentation.MeterFill(micDb), ref _micSignal);
    }

    public void Reset() => SetLevels(float.NegativeInfinity, float.NegativeInfinity);

    private void Apply(Border bar, double fill, ref bool? signal)
    {
        double height = Math.Round(MinBar + (MaxBar - MinBar) * fill);
        if (Math.Abs(bar.Height - height) > 0.5) bar.Height = height;
        bool live = fill >= SignalFill;
        if (signal == live) return;
        signal = live;
        bar.Background = (Brush)FindResource(live ? "Flick.Brush.Success" : "Flick.Brush.Text3");
    }
}
