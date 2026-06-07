using Axon.Core;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Axon.Perception;

/// <summary>
/// Watches Windows' DEFAULT audio devices and raises debounced events when they change — the glue that makes
/// Axon FOLLOW the user's headset: connect Bluetooth headphones and the always-on wake mic hops onto the
/// headset's microphone (<see cref="DefaultCaptureChanged"/>) while earcons re-target the headphones
/// (<see cref="DefaultRenderChanged"/>). Session captures and TTS players already re-resolve per use, so they
/// self-heal; the LONG-LIVED consumers subscribe here. Debounced (~600ms): a device connect fires a burst of
/// role/property notifications, and consumers restart audio plumbing — once per change is plenty. Callbacks
/// arrive on COM threads; consumers' entry points are thread-safe.
/// </summary>
public sealed class AudioDeviceWatcher : IDisposable
{
    private readonly MMDeviceEnumerator _enumerator;
    private readonly NotificationClient _client;
    private readonly System.Threading.Timer _captureDebounce;
    private readonly System.Threading.Timer _renderDebounce;
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(600);
    private bool _disposed;

    /// <summary>The default CAPTURE (mic) device changed — e.g. a headset connected/disconnected.</summary>
    public event Action? DefaultCaptureChanged;

    /// <summary>The default RENDER (output) device changed.</summary>
    public event Action? DefaultRenderChanged;

    public AudioDeviceWatcher()
    {
        _captureDebounce = new System.Threading.Timer(_ => Raise(DefaultCaptureChanged, "capture"), null, Timeout.Infinite, Timeout.Infinite);
        _renderDebounce = new System.Threading.Timer(_ => Raise(DefaultRenderChanged, "render"), null, Timeout.Infinite, Timeout.Infinite);
        _enumerator = new MMDeviceEnumerator();
        _client = new NotificationClient(this);
        _enumerator.RegisterEndpointNotificationCallback(_client);
        Logger.Log("[Audio] device watcher active (mic follows the default communications device)");
    }

    private void Raise(Action? handler, string kind)
    {
        if (_disposed) return;
        Logger.Log($"[Audio] default {kind} device changed");
        try { handler?.Invoke(); }
        catch (Exception ex) { Logger.Error($"[Audio] device-change handler failed: {ex.Message}"); }
    }

    private void Kick(System.Threading.Timer t)
    {
        if (_disposed) return;
        try { t.Change(Debounce, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _enumerator.UnregisterEndpointNotificationCallback(_client); } catch { }
        _captureDebounce.Dispose();
        _renderDebounce.Dispose();
        _enumerator.Dispose();
    }

    /// <summary>The COM notification sink. Only default-device changes matter; everything else is ignored.</summary>
    private sealed class NotificationClient : IMMNotificationClient
    {
        private readonly AudioDeviceWatcher _owner;
        public NotificationClient(AudioDeviceWatcher owner) => _owner = owner;

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            // Communications is the role we capture with; Console covers the fallback path. Multimedia-only
            // changes still usually accompany the others, and the debounce collapses the burst either way.
            if (flow == DataFlow.Capture)
                _owner.Kick(_owner._captureDebounce);
            else if (flow == DataFlow.Render)
                _owner.Kick(_owner._renderDebounce);
        }

        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
