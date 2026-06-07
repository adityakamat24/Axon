using Axon.Core;
using NAudio.CoreAudioApi;

namespace Axon.Perception;

/// <summary>
/// SYSTEM master-volume control (the default render device) — the most reflexive voice command there is
/// ("turn it down", "mute") and, until now, the most embarrassing gap: Axon could set Spotify's volume but
/// not the machine's. NAudio's CoreAudioApi wraps IAudioEndpointVolume; the device is resolved FRESH per call
/// so a headset/speaker swap is always respected. All methods throw on no-device (caller reports honestly).
/// </summary>
public static class AudioDeviceControl
{
    private static MMDevice DefaultRender()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }

    /// <summary>Current master volume 0-100 and mute state.</summary>
    public static (int Level, bool Muted) Get()
    {
        using MMDevice device = DefaultRender();
        return ((int)Math.Round(device.AudioEndpointVolume.MasterVolumeLevelScalar * 100f),
                device.AudioEndpointVolume.Mute);
    }

    /// <summary>Sets absolute volume 0-100 (clamped). Unmutes when setting a non-zero level.</summary>
    public static int SetLevel(int level)
    {
        int clamped = Math.Clamp(level, 0, 100);
        using MMDevice device = DefaultRender();
        device.AudioEndpointVolume.MasterVolumeLevelScalar = clamped / 100f;
        if (clamped > 0 && device.AudioEndpointVolume.Mute)
            device.AudioEndpointVolume.Mute = false;
        return clamped;
    }

    /// <summary>Adjusts volume by a signed delta (e.g. -10); returns the new level.</summary>
    public static int Adjust(int delta)
    {
        using MMDevice device = DefaultRender();
        int current = (int)Math.Round(device.AudioEndpointVolume.MasterVolumeLevelScalar * 100f);
        int next = Math.Clamp(current + delta, 0, 100);
        device.AudioEndpointVolume.MasterVolumeLevelScalar = next / 100f;
        if (next > 0 && device.AudioEndpointVolume.Mute)
            device.AudioEndpointVolume.Mute = false;
        return next;
    }

    /// <summary>Mutes/unmutes; returns the resulting state.</summary>
    public static bool SetMute(bool mute)
    {
        using MMDevice device = DefaultRender();
        device.AudioEndpointVolume.Mute = mute;
        return device.AudioEndpointVolume.Mute;
    }
}
