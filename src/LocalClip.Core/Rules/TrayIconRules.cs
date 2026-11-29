namespace LocalClip.Core.Rules;

public enum TrayIconState { Off, On, Fault }

/// <summary>Spec 5.6: grey logo when off, a red dot while replay runs, an amber badge on a fault.</summary>
public static class TrayIconRules
{
    public static TrayIconState For(string captureStatus) => captureStatus switch
    {
        "Faulted" => TrayIconState.Fault,
        "Starting" or "Buffering" or "Armed" or "Stopping" => TrayIconState.On,
        _ => TrayIconState.Off
    };
}
