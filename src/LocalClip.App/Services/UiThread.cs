using System;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace LocalClip.App.Services;

/// <summary>
/// <c>await UiThread.Of(element)</c> continues on the element's dispatcher: inline when already
/// there, otherwise posted. An await resumes on a pool thread when the caller had no
/// SynchronizationContext, and UI work after it would throw there (and crash an async void).
/// </summary>
public readonly struct UiThread : INotifyCompletion
{
    private readonly Dispatcher _dispatcher;

    private UiThread(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public static UiThread Of(DispatcherObject owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return new UiThread(owner.Dispatcher);
    }

    public static UiThread On(Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        return new UiThread(dispatcher);
    }

    public UiThread GetAwaiter() => this;
    public bool IsCompleted => _dispatcher.CheckAccess();
    public void OnCompleted(Action continuation) => _dispatcher.BeginInvoke(continuation);
    public void GetResult() { }
}
