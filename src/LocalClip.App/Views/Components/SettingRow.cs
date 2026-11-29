using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Size = System.Windows.Size;

namespace LocalClip.App.Views.Components;

/// <summary>
/// One row of a Settings card (spec 5.4): the setting's name in Body strong and one
/// Caption help line on the left, the control (this row's Content) right-aligned, at
/// least 64 high. An invalid value shows <see cref="Error"/> in Danger in place of the
/// help line, so the row never grows a second explanation. <see cref="Detail"/> is an
/// optional full-width area under the row (lists, advanced fields).
///
/// The template lives in Flick.Controls.xaml (implicit style). Every row draws a 1 px
/// divider above itself; <see cref="SettingsCardPanel"/> hides it on the first visible row.
/// The control picks up the row's name and help as its automation name and help text.
/// </summary>
public class SettingRow : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SettingRow), new PropertyMetadata("", OnTextChanged));
    public static readonly DependencyProperty HelpProperty = DependencyProperty.Register(
        nameof(Help), typeof(string), typeof(SettingRow), new PropertyMetadata("", OnTextChanged));
    public static readonly DependencyProperty ErrorProperty = DependencyProperty.Register(
        nameof(Error), typeof(string), typeof(SettingRow), new PropertyMetadata("", OnErrorChanged));
    public static readonly DependencyProperty DetailProperty = DependencyProperty.Register(
        nameof(Detail), typeof(object), typeof(SettingRow), new PropertyMetadata(null, OnDetailChanged));
    public static readonly DependencyProperty ShowDividerProperty = DependencyProperty.Register(
        nameof(ShowDivider), typeof(bool), typeof(SettingRow), new PropertyMetadata(true));

    private static readonly DependencyPropertyKey HasErrorKey = DependencyProperty.RegisterReadOnly(
        nameof(HasError), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));
    public static readonly DependencyProperty HasErrorProperty = HasErrorKey.DependencyProperty;
    private static readonly DependencyPropertyKey HasDetailKey = DependencyProperty.RegisterReadOnly(
        nameof(HasDetail), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));
    public static readonly DependencyProperty HasDetailProperty = HasDetailKey.DependencyProperty;

    static SettingRow()
    {
        FocusableProperty.OverrideMetadata(typeof(SettingRow), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(SettingRow), new FrameworkPropertyMetadata(false));
    }

    /// <summary>The setting's name (Body strong).</summary>
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    /// <summary>One help line (Caption, Text3). Empty hides it.</summary>
    public string Help { get => (string)GetValue(HelpProperty); set => SetValue(HelpProperty, value); }
    /// <summary>An inline Danger message for an invalid value. Empty shows the help line again.</summary>
    public string Error { get => (string)GetValue(ErrorProperty); set => SetValue(ErrorProperty, value); }
    /// <summary>Optional full-width content under the row.</summary>
    public object? Detail { get => GetValue(DetailProperty); set => SetValue(DetailProperty, value); }
    /// <summary>Set by the card panel: false on the first visible row.</summary>
    public bool ShowDivider { get => (bool)GetValue(ShowDividerProperty); set => SetValue(ShowDividerProperty, value); }
    public bool HasError => (bool)GetValue(HasErrorProperty);
    public bool HasDetail => (bool)GetValue(HasDetailProperty);
    private DependencyObject? _namedControl;

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        Describe();
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((SettingRow)d).Describe();

    private static void OnErrorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var row = (SettingRow)d;
        row.SetValue(HasErrorKey, !string.IsNullOrEmpty(e.NewValue as string));
        row.Describe();
    }

    private static void OnDetailChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((SettingRow)d).SetValue(HasDetailKey, e.NewValue != null);

    /// <summary>The control is announced with the row's name, and the help or error as its help text.</summary>
    private void Describe()
    {
        if (Content is not DependencyObject control) return;
        // A name the page set itself wins; otherwise the row's title names the control.
        bool namedByPage = !ReferenceEquals(_namedControl, control) &&
            control.ReadLocalValue(AutomationProperties.NameProperty) != DependencyProperty.UnsetValue;
        if (!namedByPage)
        {
            _namedControl = control;
            AutomationProperties.SetName(control, Title ?? "");
        }
        AutomationProperties.SetHelpText(control, HasError ? Error : Help ?? "");
    }
}

/// <summary>
/// The stack of rows inside a Settings card. Hides the divider of the first visible
/// <see cref="SettingRow"/> so the card's own outline is the only line at the top.
/// The divider is drawn over the row's padding, so toggling it never changes layout.
/// </summary>
public class SettingsCardPanel : StackPanel
{
    protected override Size MeasureOverride(Size constraint)
    {
        bool first = true;
        foreach (UIElement child in InternalChildren)
        {
            if (child is not SettingRow row) { if (child.Visibility == Visibility.Visible) first = false; continue; }
            bool show = !first;
            if (row.ShowDivider != show) row.ShowDivider = show;
            if (row.Visibility == Visibility.Visible) first = false;
        }
        return base.MeasureOverride(constraint);
    }
}
