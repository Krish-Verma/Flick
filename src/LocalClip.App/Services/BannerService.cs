using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Threading;

namespace LocalClip.App.Services;

public enum BannerKind { Info, Warning, Danger }

/// <summary>One line at the top of the content area: an icon, the text and one action.</summary>
public sealed class BannerItem
{
    public BannerItem(string key, BannerKind kind, string text, string actionLabel = "", Action? action = null,
        Action? dismissed = null, bool canDismiss = true)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("A banner needs a key.", nameof(key));
        Key = key;
        Kind = kind;
        Text = text ?? "";
        ActionLabel = actionLabel ?? "";
        Action = action;
        Dismissed = dismissed;
        CanDismiss = canDismiss;
    }

    /// <summary>De-duplication key: posting the same key again replaces the banner in place.</summary>
    public string Key { get; }
    public BannerKind Kind { get; }
    public string Text { get; }
    public string ActionLabel { get; }
    public Action? Action { get; }
    /// <summary>Runs when the user closes the banner (not when code removes it).</summary>
    public Action? Dismissed { get; }
    /// <summary>False for a banner that stays until its condition clears (no close button).</summary>
    public bool CanDismiss { get; }
    public bool HasAction => Action != null && ActionLabel.Length > 0;
    public string KindName => Kind.ToString();
}

/// <summary>
/// Observable banner queue, de-duplicated by key. Danger banners sort ahead of
/// warnings, warnings ahead of info; the shell renders <see cref="Top"/>.
/// All mutation is marshalled to the UI dispatcher, so any thread may post.
/// </summary>
public sealed class BannerService
{
    private readonly Dispatcher? _dispatcher;

    public BannerService(Dispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher;
    }

    public ObservableCollection<BannerItem> Items { get; } = new();
    public BannerItem? Top => Items.Count == 0 ? null : Items[0];
    public event Action? Changed;

    public bool Contains(string key) => Items.Any(item => item.Key == key);

    public void Post(BannerItem banner)
    {
        ArgumentNullException.ThrowIfNull(banner);
        OnUi(() =>
        {
            int existing = IndexOf(banner.Key);
            if (existing >= 0) Items.RemoveAt(existing);
            int index = 0;
            while (index < Items.Count && Items[index].Kind >= banner.Kind) index++;
            Items.Insert(index, banner);
            Changed?.Invoke();
        });
    }

    public void Post(string key, BannerKind kind, string text, string actionLabel = "", Action? action = null,
        Action? dismissed = null) => Post(new BannerItem(key, kind, text, actionLabel, action, dismissed));

    /// <summary>Removes a banner because its condition cleared. Does not run <see cref="BannerItem.Dismissed"/>.</summary>
    public void Remove(string key) => OnUi(() =>
    {
        int index = IndexOf(key);
        if (index < 0) return;
        Items.RemoveAt(index);
        Changed?.Invoke();
    });

    public void RemoveWhere(Func<BannerItem, bool> predicate) => OnUi(() =>
    {
        bool changed = false;
        for (int i = Items.Count - 1; i >= 0; i--)
            if (predicate(Items[i])) { Items.RemoveAt(i); changed = true; }
        if (changed) Changed?.Invoke();
    });

    /// <summary>The user closed the banner. A banner that can't be dismissed stays.</summary>
    public void Dismiss(string key) => OnUi(() =>
    {
        int index = IndexOf(key);
        if (index < 0 || !Items[index].CanDismiss) return;
        var banner = Items[index];
        Items.RemoveAt(index);
        Changed?.Invoke();
        try { banner.Dismissed?.Invoke(); }
        catch (Exception error) { FlickLog.Error("Banner dismiss " + key, error); }
    });

    /// <summary>The user pressed the banner's action. The banner stays unless the action removes it.</summary>
    public void Invoke(string key) => OnUi(() =>
    {
        var banner = Items.FirstOrDefault(item => item.Key == key);
        try { banner?.Action?.Invoke(); }
        catch (Exception error)
        {
            // A banner action must never take the shell down with it.
            FlickLog.Error("Banner action " + key, error);
        }
    });

    private int IndexOf(string key)
    {
        for (int i = 0; i < Items.Count; i++)
            if (Items[i].Key == key) return i;
        return -1;
    }

    private void OnUi(Action action)
    {
        if (_dispatcher == null || _dispatcher.CheckAccess()) { action(); return; }
        if (_dispatcher.HasShutdownStarted) return;
        _ = _dispatcher.BeginInvoke(action);
    }
}
