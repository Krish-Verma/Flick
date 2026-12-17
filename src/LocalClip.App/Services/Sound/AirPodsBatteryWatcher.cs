using System;
using LocalClip.Core.Sound;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace LocalClip.App.Services.Sound;

/// <summary>
/// Reads AirPods/Beats battery from their Bluetooth LE broadcasts. The watcher is passive
/// (receive only, never transmits), filters to Apple's company ID at the radio stack, and runs
/// only while someone is looking: the Sound quick panel, the Sound page, or a short window
/// after a Bluetooth headset connects. <see cref="SoundModule"/> starts and stops it.
/// </summary>
public sealed class AirPodsBatteryWatcher : IDisposable
{
    /// <summary>A reading older than this is dropped (the case closed or the buds left).</summary>
    public static readonly TimeSpan ReadingLifetime = TimeSpan.FromMinutes(2);

    private readonly object _gate = new();
    private BluetoothLEAdvertisementWatcher? _watcher;
    private AirPodsBattery? _latest;
    private DateTime _latestUtc;
    private short _latestRssi = short.MinValue;
    /// <summary>A weaker broadcast replaces the reading only after this long (several AirPods nearby).</summary>
    private static readonly TimeSpan StrongestHold = TimeSpan.FromSeconds(15);
    private const short RssiTolerance = 6;
    private bool _disposed;

    /// <summary>A new or changed reading (raised on a Windows thread).</summary>
    public event Action? Changed;

    public bool IsRunning { get { lock (_gate) return _watcher != null; } }

    /// <summary>The latest reading, or null when none arrived within <see cref="ReadingLifetime"/>.</summary>
    public AirPodsBattery? Latest
    {
        get
        {
            lock (_gate)
                return _latest != null && DateTime.UtcNow - _latestUtc <= ReadingLifetime ? _latest : null;
        }
    }

    /// <summary>Starts listening. False when Bluetooth is off, missing or the radio refused.</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (_watcher != null) return true;
            try
            {
                var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive };
                var writer = new DataWriter();
                writer.WriteByte(AirPodsAdvertisement.ProximityPairingType);
                watcher.AdvertisementFilter.Advertisement.ManufacturerData.Add(
                    new BluetoothLEManufacturerData(AirPodsAdvertisement.AppleCompanyId, writer.DetachBuffer()));
                watcher.Received += OnReceived;
                watcher.Stopped += OnStopped;
                watcher.Start();
                _watcher = watcher;
                return true;
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException
                or InvalidOperationException or TypeLoadException or PlatformNotSupportedException
                or System.IO.FileNotFoundException or DllNotFoundException or BadImageFormatException
                or NotSupportedException)
            {
                FlickLog.Write("Sound", "AirPods battery listening is unavailable: " + error.Message);
                return false;
            }
        }
    }

    /// <summary>Stops listening. The last reading is kept until it ages out.</summary>
    public void Stop()
    {
        BluetoothLEAdvertisementWatcher? watcher;
        lock (_gate)
        {
            watcher = _watcher;
            _watcher = null;
        }
        if (watcher == null) return;
        watcher.Received -= OnReceived;
        watcher.Stopped -= OnStopped;
        try { watcher.Stop(); }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
    }

    private void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        try
        {
            if (args.RawSignalStrengthInDBm < AirPodsAdvertisement.MinimumRssi) return;
            foreach (var data in args.Advertisement.ManufacturerData)
            {
                if (data.CompanyId != AirPodsAdvertisement.AppleCompanyId || data.Data == null || data.Data.Length < 8) continue;
                var bytes = new byte[data.Data.Length];
                using (var reader = DataReader.FromBuffer(data.Data)) reader.ReadBytes(bytes);
                if (AirPodsAdvertisement.TryParse(bytes) is not { } battery) continue;
                bool changed;
                short rssi = args.RawSignalStrengthInDBm;
                lock (_gate)
                {
                    if (_watcher == null) return;
                    var now = DateTime.UtcNow;
                    // Follow the closest pair: a clearly weaker broadcast (someone else's AirPods)
                    // can't take over until the closest one has been quiet for a while.
                    if (_latest != null && rssi < _latestRssi - RssiTolerance && now - _latestUtc < StrongestHold) return;
                    changed = _latest != battery || now - _latestUtc > ReadingLifetime;
                    _latest = battery;
                    _latestUtc = now;
                    _latestRssi = rssi;
                }
                if (changed) Changed?.Invoke();
                return;
            }
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or ArgumentException
            or InvalidOperationException or ObjectDisposedException)
        {
            // A malformed broadcast or a stopping watcher: ignore it.
        }
    }

    private void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_watcher, sender)) return;
            _watcher = null; // Bluetooth turned off or the radio went away; the module may start it again.
        }
        sender.Received -= OnReceived;
        sender.Stopped -= OnStopped;
        if (args.Error != Windows.Devices.Bluetooth.BluetoothError.Success)
            FlickLog.Write("Sound", "AirPods battery listening stopped: " + args.Error);
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Stop();
        Changed = null;
    }
}
