using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalClip.Core.Rules;
using LocalClip.Core.Sharing;

namespace LocalClip.App.Views.Settings;

/// <summary>
/// Settings → Sharing (spec 5.4): the default Discord size (presets or a custom 1–250 MB),
/// "Prepare share file automatically", "Copy after export", and the webhook under Advanced.
/// The webhook URL is protected with DPAPI before it reaches the settings file.
/// </summary>
public partial class SharingPage : SettingsPage
{
    public SharingPage() => InitializeComponent();

    public override string PageKey => SettingsPageDefaults.Sharing;

    protected override string RestoreDefaultsMessage =>
        "Restore the default sharing settings? The webhook is removed. Exported files aren't affected.";

    /// <summary>DPAPI protection, swappable so tests never need the Windows data protection API.</summary>
    public Func<string, string> ProtectSecret { get; set; } = DiscordWebhookClient.ProtectSecret;
    public Func<string, string> UnprotectSecret { get; set; } = DiscordWebhookClient.UnprotectSecret;

    public const string UnreadableWebhook = "Saved webhook can't be read on this PC. Paste it again.";
    // The stored webhook couldn't be decrypted (another PC or user). It is kept until the box is edited.
    private bool _webhookUnreadable;
    private bool _webhookEdited;

    protected override void Populate()
    {
        int size = ShareExportTargets.IsValid(S.DiscordTargetSizeMb) ? S.DiscordTargetSizeMb : ShareExportTargets.DefaultMb;
        CmbShareSize.SelectedIndex = SettingsPresentation.ShareSizeIndex(size);
        TxtShareCustomMb.Text = size.ToString();
        ShareCustomPanel.Visibility = CmbShareSize.SelectedIndex == ShareExportTargets.Presets.Count ? Visibility.Visible : Visibility.Collapsed;
        CmbAutoPrepare.SelectedIndex = S.AutoPrepareShareFile == "Never" ? 1 : 0;
        ChkCopyAfterExport.IsChecked = S.CopyAfterExport;
        ChkEnableWebhook.IsChecked = S.EnableDiscordWebhook;
        TxtWebhookChannel.Text = S.DiscordWebhookChannelName;
        string url = "";
        _webhookUnreadable = false;
        try { url = string.IsNullOrEmpty(S.MaskedWebhookUrl) ? "" : UnprotectSecret(S.MaskedWebhookUrl); }
        catch (Exception) { url = ""; _webhookUnreadable = true; }
        // DiscordWebhookClient.UnprotectSecret returns "" instead of throwing when DPAPI can't
        // read the value (another PC or user): a saved webhook that reads as empty is unreadable.
        if (!string.IsNullOrEmpty(S.MaskedWebhookUrl) && url.Length == 0) _webhookUnreadable = true;
        if (TxtWebhookUrl.Password != url) TxtWebhookUrl.Password = url;
        _webhookEdited = false;
        foreach (var row in new[] { RowShareSize, RowAutoPrepare, RowEnableWebhook, RowWebhookUrl, RowWebhookChannel })
            row.Error = "";
        if (_webhookUnreadable) RowWebhookUrl.Error = UnreadableWebhook;
    }

    private void ShareSize_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Loading || CmbShareSize.SelectedIndex < 0) return;
        bool custom = CmbShareSize.SelectedIndex == ShareExportTargets.Presets.Count;
        ShareCustomPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (custom)
        {
            TxtShareCustomMb.Focus();
            TxtShareCustomMb.SelectAll();
            return; // The typed value applies when the box is left.
        }
        RowShareSize.Error = "";
        int size = ShareExportTargets.Presets[CmbShareSize.SelectedIndex];
        if (size != S.DiscordTargetSizeMb) Apply(settings => settings.DiscordTargetSizeMb = size, RowShareSize);
    }

    private void CustomSize_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        SetCustomSize(TxtShareCustomMb.Text);
        e.Handled = true;
    }

    private void CustomSize_Commit(object sender, RoutedEventArgs e) => SetCustomSize(TxtShareCustomMb.Text);

    /// <summary>A typed size: outside 1–250 MB shows inline and nothing changes.</summary>
    public bool SetCustomSize(string text)
    {
        if (Loading) return false;
        string? error = SettingsPresentation.CustomShareSizeError(text, out int size);
        if (error != null) { RowShareSize.Error = error; return false; }
        RowShareSize.Error = "";
        return size == S.DiscordTargetSizeMb || Apply(settings => settings.DiscordTargetSizeMb = size, RowShareSize);
    }

    private void AutoPrepare_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Loading || CmbAutoPrepare.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        if (mode != S.AutoPrepareShareFile) Apply(settings => settings.AutoPrepareShareFile = mode, RowAutoPrepare);
    }

    private void CopyAfterExport_Changed(object sender, RoutedEventArgs e)
    {
        bool copy = ChkCopyAfterExport.IsChecked == true;
        if (copy != S.CopyAfterExport) Apply(settings => settings.CopyAfterExport = copy, RowCopyAfterExport);
    }

    private void EnableWebhook_Changed(object sender, RoutedEventArgs e)
    {
        if (Loading) return;
        bool enable = ChkEnableWebhook.IsChecked == true;
        if (enable == S.EnableDiscordWebhook) return;
        if (enable && _webhookUnreadable)
        {
            Reload();
            RowEnableWebhook.Error = UnreadableWebhook;
            return;
        }
        if (enable && string.IsNullOrEmpty(S.MaskedWebhookUrl))
        {
            Reload();
            RowEnableWebhook.Error = "Enter the webhook URL below first.";
            return;
        }
        Apply(settings => settings.EnableDiscordWebhook = enable, RowEnableWebhook);
    }

    private void WebhookChannel_Commit(object sender, RoutedEventArgs e)
    {
        string channel = TxtWebhookChannel.Text.Trim();
        if (channel != S.DiscordWebhookChannelName) Apply(settings => settings.DiscordWebhookChannelName = channel, RowWebhookChannel);
    }

    private void WebhookUrl_Commit(object sender, RoutedEventArgs e)
    {
        // An unreadable saved webhook is never cleared just because the box was left empty.
        if (_webhookUnreadable && !_webhookEdited) return;
        SetWebhookUrl(TxtWebhookUrl.Password);
    }

    private void WebhookUrl_Changed(object sender, RoutedEventArgs e)
    {
        if (!Loading) _webhookEdited = true;
    }

    /// <summary>
    /// A valid webhook is protected once (outside the change, which runs twice) and saved.
    /// Clearing it also turns posting off. An invalid URL shows inline and nothing changes.
    /// </summary>
    public bool SetWebhookUrl(string url)
    {
        if (Loading) return false;
        url = (url ?? "").Trim();
        RowWebhookUrl.Error = "";
        if (url.Length == 0)
        {
            if (string.IsNullOrEmpty(S.MaskedWebhookUrl)) return true;
            return Apply(settings => { settings.MaskedWebhookUrl = ""; settings.EnableDiscordWebhook = false; }, RowWebhookUrl) && Refresh();
        }
        if (!DiscordWebhookClient.ValidateWebhookUrl(url, out _))
        {
            RowWebhookUrl.Error = "Enter a valid Discord webhook URL.";
            return false;
        }
        string current = "";
        try { current = string.IsNullOrEmpty(S.MaskedWebhookUrl) ? "" : UnprotectSecret(S.MaskedWebhookUrl); } catch (Exception) { current = "\0"; }
        if (current == url) return true;
        string protectedUrl;
        try { protectedUrl = ProtectSecret(url); }
        catch (Exception error) { RowWebhookUrl.Error = "Couldn't store the webhook securely. " + error.Message; return false; }
        bool applied = Apply(settings => settings.MaskedWebhookUrl = protectedUrl, RowWebhookUrl);
        if (applied) { _webhookUnreadable = false; _webhookEdited = false; }
        return applied;
    }

    private bool Refresh()
    {
        Reload();
        return true;
    }
}
